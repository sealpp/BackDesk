using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreServiceControl
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerCreateService = 0x0002;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceDelete = 0x00010000;
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceErrorNormal = 0x00000001;
    private const uint ScStatusProcessInfo = 0;
    private const uint ControlStop = 1;

    internal static bool Exists(string name)
    {
        using var manager = OpenManager(ScManagerConnect);
        var service = OpenService(manager, name, ServiceQueryStatus);
        if (service.IsInvalid) return false;
        service.Dispose();
        return true;
    }

    internal static (SessionCoreServiceState State, int? ProcessId) Query(string name)
    {
        using var manager = OpenManager(ScManagerConnect);
        using var service = OpenService(manager, name, ServiceQueryStatus);
        if (service.IsInvalid) return (SessionCoreServiceState.Missing, null);
        var status = QueryProcess(service);
        return (MapState(status.CurrentState), status.ProcessId == 0 ? null : checked((int)status.ProcessId));
    }

    internal static void Create(string name, string displayName, string description, string binaryPathWithArguments)
    {
        using var manager = OpenManager(ScManagerCreateService);
        using var service = new ServiceHandle(CreateService(manager.DangerousGetHandle(), name, displayName, ServiceChangeConfig | ServiceQueryStatus | ServiceStart | ServiceStop | ServiceDelete,
            ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal, binaryPathWithArguments, null, IntPtr.Zero, null, null, null));
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create " + name);
        if (!ChangeServiceDescription(service, description))
        {
            var error = Marshal.GetLastWin32Error();
            DeleteService(service.DangerousGetHandle());
            throw new Win32Exception(error, "Could not describe " + name);
        }
    }

    internal static void Delete(string name)
    {
        using var manager = OpenManager(ScManagerConnect);
        using var service = OpenService(manager, name, ServiceDelete);
        if (service.IsInvalid) return;
        if (!DeleteService(service.DangerousGetHandle())) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not delete " + name);
    }

    internal static void Start(string name, TimeSpan timeout)
    {
        using var manager = OpenManager(ScManagerConnect);
        using var service = OpenService(manager, name, ServiceStart | ServiceQueryStatus);
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open " + name);
        if (!StartService(service.DangerousGetHandle(), 0, null))
        {
            var error = Marshal.GetLastWin32Error();
            const int ErrorServiceAlreadyRunning = 1056;
            if (error != ErrorServiceAlreadyRunning) throw new Win32Exception(error, "Could not start " + name + " (Win32 error " + error + ")");
        }
        WaitForState(service, 4, timeout, name, "start");
    }

    internal static void Stop(string name, TimeSpan timeout)
    {
        using var manager = OpenManager(ScManagerConnect);
        using var service = OpenService(manager, name, ServiceStop | ServiceQueryStatus);
        if (service.IsInvalid) return;
        var current = QueryProcess(service);
        if (current.CurrentState == 1) return;
        if (!ControlService(service.DangerousGetHandle(), ControlStop, out _))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1062) throw new Win32Exception(error, "Could not stop " + name + " (Win32 error " + error + ")");
        }
        WaitForState(service, 1, timeout, name, "stop");
    }

    private static void WaitForState(ServiceHandle service, uint desired, TimeSpan timeout, string name, string operation)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var status = QueryProcess(service);
            if (status.CurrentState == desired) return;
            Thread.Sleep(300);
        }
        throw new TimeoutException($"Timed out waiting for {name} to {operation}.");
    }

    private static ServiceStatusProcess QueryProcess(ServiceHandle service)
    {
        var required = Marshal.SizeOf<ServiceStatusProcess>();
        var buffer = Marshal.AllocHGlobal(required);
        try
        {
            if (!QueryServiceStatusEx(service.DangerousGetHandle(), ScStatusProcessInfo, buffer, required, ref required))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not query service status");
            var value = Marshal.PtrToStructure<ServiceStatusProcess>(buffer);
            return value;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static SessionCoreServiceState MapState(uint state) => state switch
    {
        1 => SessionCoreServiceState.Stopped,
        2 => SessionCoreServiceState.StartPending,
        3 => SessionCoreServiceState.StopPending,
        4 => SessionCoreServiceState.Running,
        7 => SessionCoreServiceState.Paused,
        _ => SessionCoreServiceState.Unknown
    };

    private static SafeScmHandle OpenManager(uint access)
    {
        var manager = OpenSCManager(null, null, access);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the Windows service manager");
        return new SafeScmHandle(manager);
    }

    private static ServiceHandle OpenService(SafeScmHandle manager, string name, uint access)
    {
        var handle = OpenService(manager.DangerousGetHandle(), name, access);
        return new ServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    private sealed class SafeScmHandle(IntPtr handle) : SafeHandle(handle, true)
    {
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    private sealed class ServiceHandle(IntPtr handle) : SafeHandle(handle, true)
    {
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateService(IntPtr manager, string serviceName, string displayName, uint desiredAccess,
        uint serviceType, uint startType, uint errorControl, string binaryPathName, string? loadOrderGroup, IntPtr tagId,
        string? dependencies, string? serviceStartName, string? password);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ChangeServiceConfig2W")]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref ServiceDescription description);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, uint infoLevel, IntPtr buffer, int bufferSize, ref int bytesNeeded);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartService(IntPtr service, int argumentCount, string[]? arguments);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceDescription
    {
        public string? Description;
    }

    private static bool ChangeServiceDescription(ServiceHandle service, string description)
    {
        var value = new ServiceDescription { Description = description };
        return ChangeServiceConfig2(service.DangerousGetHandle(), 1, ref value);
    }
}
