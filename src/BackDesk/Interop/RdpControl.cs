using System.Runtime.InteropServices;
using BackDesk.Runtime;
using Microsoft.Win32;

namespace BackDesk.Interop;

internal sealed class RdpControl : AxHost
{
    private ConnectionPointCookie? _cookie;
    private Sink? _sink;
    private bool _input;
    internal bool LoginCompleted { get; private set; }
    internal bool SupportsUpscaling { get; private set; }
    internal Size RemoteDesktopSize { get; private set; }
    internal event Action? RemoteDesktopSizeChanged;
    internal event Action? TransportConnected;
    internal event Action? LoggedIn;
    internal event Action<int>? Disconnected;
    internal event Action<int>? LogonError;
    internal event Action<int>? FatalError;

    internal RdpControl() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D") { Dock = DockStyle.Fill; }
    private object Ocx => GetOcx() ?? throw new InvalidOperationException("RDP control is not initialized.");
    internal int ConnectionState => IsHandleCreated ? Convert.ToInt32(Dispatch.Get(Ocx, "Connected") ?? 0) : 0;
    internal void InitializeHandle() => CreateHandle();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        EnableWindow(Handle, _input);
        PointerGuard.Track(Handle, _input);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (IsHandleCreated) PointerGuard.Untrack(Handle);
        base.OnHandleDestroyed(e);
    }

    protected override void CreateSink()
    {
        base.CreateSink();
        _sink = new Sink(this);
        _cookie = new ConnectionPointCookie(Ocx, _sink, typeof(IMsTscAxEvents));
    }

    protected override void DetachSink()
    {
        try { _cookie?.Disconnect(); }
        finally { _cookie = null; _sink = null; base.DetachSink(); }
    }

    internal void ConnectChild(DesktopSettings settings, LoginCredentials? supplied = null)
    {
        ConfigureChild(settings, supplied);
        Log.Info($"RDP connect credentials={(supplied is null ? "default" : "provided")} prompt=false");
        Dispatch.Call(Ocx, "Connect");
    }

    internal void ConfigureChild(DesktopSettings settings, LoginCredentials? supplied = null)
    {
        ConfigureBase(settings, settings.Width, settings.Height);
        var extended = (IMsRdpExtendedSettings)Ocx;
        object yes = true;
        extended.SetProperty("ConnectToChildSession", ref yes);
        if (extended.GetProperty("ConnectToChildSession") is not true)
            throw new DesktopException("child_mode_unavailable", "系统未能启用子桌面连接。");
        Dispatch.Set(Ocx, "Domain", supplied?.Account.Domain ?? "");
        Dispatch.Set(Ocx, "UserName", supplied?.Account.UserName ?? "");
        if (supplied is not null) supplied.UseBstr(((IMsTscPassword)Ocx).SetClearTextPassword);
        SetInput(false);
        SetRemoteDesktopSize(settings.Width, settings.Height);
    }

    internal void ConnectCore(DesktopSettings settings, CoreAgentClient.CoreConnectionInfo info)
    {
        ConfigureCore(settings, info);
        Log.Info("RDP core connect user=" + info.UserName);
        Dispatch.Call(Ocx, "Connect");
    }

    internal void ConfigureCore(DesktopSettings settings, CoreAgentClient.CoreConnectionInfo info)
    {
        ConfigureBase(settings, info.Width, info.Height);
        Dispatch.Set(Ocx, "Domain", info.Domain);
        Dispatch.Set(Ocx, "UserName", info.UserName);
        nint password = Marshal.StringToBSTR(info.Password);
        try { ((IMsTscPassword)Ocx).SetClearTextPassword(password); }
        finally { Marshal.ZeroFreeBSTR(password); }
        SetInput(false);
        SetRemoteDesktopSize(info.Width, info.Height);
    }

    private void ConfigureBase(DesktopSettings settings, int width, int height)
    {
        if (!PointerGuard.Install()) throw new DesktopException("pointer_guard_unavailable", "无法保护主桌面鼠标，连接已取消。");
        LoginCompleted = false;
        Dispatch.Set(Ocx, "Server", "127.0.0.2");
        Dispatch.Set(Ocx, "DesktopWidth", width);
        Dispatch.Set(Ocx, "DesktopHeight", height);
        Dispatch.TrySet(Ocx, "ColorDepth", 32);
        object advanced = Dispatch.Get(Ocx, "AdvancedSettings9")!;
        Dispatch.Set(advanced, "EnableCredSspSupport", true);
        using var listener = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
        Dispatch.Set(advanced, "RDPPort", Convert.ToInt32(listener?.GetValue("PortNumber", 3389) ?? 3389));
        Dispatch.Set(advanced, "SmartSizing", true);
        Dispatch.TrySet(advanced, "GrabFocusOnConnect", false);
        Dispatch.TrySet(advanced, "EnableAutoReconnect", false);
        Dispatch.TrySet(advanced, "DisplayConnectionBar", false);
        Dispatch.TrySet(advanced, "RedirectClipboard", settings.ShareClipboard);
        Dispatch.TrySet(advanced, "RedirectDrives", false);
        Dispatch.TrySet(advanced, "RedirectPrinters", false);
        Dispatch.TrySet(advanced, "RedirectPorts", false);
        Dispatch.TrySet(advanced, "RedirectSmartCards", false);
        Dispatch.TrySet(advanced, "AudioCaptureRedirectionMode", false);
        object secured = Dispatch.Get(Ocx, "SecuredSettings2")!;
        Dispatch.Set(secured, "KeyboardHookMode", 2);
        Dispatch.Set(secured, "AudioRedirectionMode", settings.Audio ? 0 : 2);
        var extended = (IMsRdpExtendedSettings)Ocx;
        object yes = true;
        try
        {
            // EnableZoom must be set before connecting. The viewer controls whether
            // its bounds exceed the native desktop size, including during a live session.
            extended.SetProperty("EnableZoom", ref yes);
            SupportsUpscaling = true;
        }
        catch (COMException error)
        {
            SupportsUpscaling = false;
            Log.Error("RDP local upscaling unavailable", error);
        }
        var credentials = (IMsRdpCredentialPrompt)Ocx;
        credentials.SetAllowCredentialSaving(false);
        credentials.SetAllowPromptingForCredentials(false);
        credentials.SetPromptForCredsOnClient(false);
        credentials.SetPromptForCredentials(false);
        if (credentials.GetAllowCredentialSaving() || credentials.GetAllowPromptingForCredentials()
            || credentials.GetPromptForCredsOnClient() || credentials.GetPromptForCredentials())
            throw new DesktopException("credential_settings_unavailable", "无法确认 Windows 登录提示设置，连接已取消。");
        ClearPassword();
    }

    private void SetRemoteDesktopSize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        var size = new Size(width, height);
        if (RemoteDesktopSize == size) return;
        RemoteDesktopSize = size;
        RemoteDesktopSizeChanged?.Invoke();
    }

    private void RefreshRemoteDesktopSize()
    {
        try
        {
            SetRemoteDesktopSize(Convert.ToInt32(Dispatch.Get(Ocx, "DesktopWidth")),
                Convert.ToInt32(Dispatch.Get(Ocx, "DesktopHeight")));
        }
        catch (COMException error) { Log.Error("RDP desktop size readback", error); }
    }

    internal void ClearPassword()
    {
        // ResetPassword is supported after disconnect. Clearing UI/managed input
        // does not require changing the credential state of a live connection.
        if (ConnectionState == 0) ((IMsTscPassword)Ocx).ResetPassword();
    }

    internal void Disconnect()
    {
        SetInput(false);
        if (ConnectionState != 0) Dispatch.Call(Ocx, "Disconnect");
    }

    internal void SetInput(bool enabled)
    {
        _input = enabled;
        if (!IsHandleCreated) return;
        EnableWindow(Handle, enabled);
        PointerGuard.Track(Handle, enabled);
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnableWindow(IntPtr window, bool enabled);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class Sink(RdpControl owner) : IMsTscAxEvents
    {
        public void OnConnecting() { owner.LoginCompleted = false; }
        public void OnConnected() => owner.TransportConnected?.Invoke();
        public void OnLoginComplete() { owner.LoginCompleted = true; owner.RefreshRemoteDesktopSize(); owner.LoggedIn?.Invoke(); }
        public void OnDisconnected(int reason) { owner.LoginCompleted = false; owner.Disconnected?.Invoke(reason); }
        public void OnFatalError(int code) => owner.FatalError?.Invoke(code);
        public void OnLogonError(int code) => owner.LogonError?.Invoke(code);
        public void OnEnterFullScreenMode() { }
        public void OnLeaveFullScreenMode() { }
        public void OnChannelReceivedData(string name, string data) { }
        public void OnRequestGoFullScreen() { }
        public void OnRequestLeaveFullScreen() { }
        public void OnWarning(int code) => Log.Warn($"RDP warning {code}");
        public void OnRemoteDesktopSizeChange(int width, int height) => owner.SetRemoteDesktopSize(width, height);
        public void OnIdleTimeoutNotification() { }
        public void OnRequestContainerMinimize() { }
        public bool OnConfirmClose() => true;
        public bool OnReceivedTSPublicKey(string key) => true;
        public int OnAutoReconnecting(int reason, int attempts) => 0;
        public void OnAuthenticationWarningDisplayed() { }
        public void OnAuthenticationWarningDismissed() { }
        public void OnRemoteProgramResult(string name, int result, bool dialog) { }
        public void OnRemoteProgramDisplayed(bool displayed, uint style) { }
        public void OnFocusReleased(int direction) { }
        public void OnUserNameAcquired(string name) { }
        public void OnMouseInputModeChanged(bool absolute) { }
        public void OnServiceMessageReceived(string message) { }
        public void OnRemoteWindowDisplayed(bool displayed, IntPtr hwnd, int state) { }
        public void OnConnectionBarPullDown() { }
        public void OnNetworkStatusChanged(uint quality, int bandwidth, int rtt) { }
        public void OnAutoReconnected() { if (owner.LoginCompleted) owner.LoggedIn?.Invoke(); }
        public void OnAutoReconnecting2(int reason, bool network, int attempts, int max) { }
        public void OnDevicesButtonPressed() { }
    }
}
