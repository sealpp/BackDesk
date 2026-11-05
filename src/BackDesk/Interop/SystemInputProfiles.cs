using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BackDesk.Runtime;
using Microsoft.Win32;

namespace BackDesk.Interop;

internal sealed class SystemInputProfiles : IInputProfiles
{
    internal const uint SessionActivation = 0x20000000; // TF_IPPMF_FORSESSION only; no registry enable/disable flags.
    private static readonly Guid KeyboardCategory = new("34745c63-b2f0-4784-8b67-5e12c8701a31");
    private readonly object _instance = Activator.CreateInstance(Type.GetTypeFromCLSID(
        new Guid("33c53a50-f456-4884-b049-85fd643ecfed"))!)!;
    private IProfileManager Manager => (IProfileManager)_instance;
    private readonly Dictionary<ushort, bool> _configuredTextServices = [];

    // Documented Windows profile identities cover system IMEs that can operate
    // without a conventional InprocServer32 registration.
    private static readonly (Guid Class, Guid Profile)[] WindowsProfiles =
    [
        (new("81d4e9c9-1d3b-41bc-9e6c-4b40bf79e35e"), new("fa550b04-5ad7-411f-a5ac-ca038ec515d7")),
        (new("03b5835f-f03c-411b-9ce2-aa23e1171e36"), new("a76c93d9-5523-4e90-aafa-4db112f9ac76")),
        (new("a028ae76-01b1-46c2-99c4-acd9858ae02f"), new("b5fe1f02-d5f2-4445-9c03-c568f23c99a1")),
        (new("b115690a-ea02-48d5-a231-e3578d2fdf80"), new("b2f9c502-1742-11d4-9790-0080c882687e")),
        (new("531fdebf-9b4c-4a43-a2aa-960e8fcdc732"), new("6024b45f-5c54-11d4-b921-0080c882687e")),
        (new("531fdebf-9b4c-4a43-a2aa-960e8fcdc732"), new("4bdf9f03-c7d3-11d4-b2ab-0080c882687e")),
        (new("6a498709-e00b-4c45-a018-8f9e4081ae40"), new("82590c13-f4dd-44f4-ba1d-8667246fdf8e"))
    ];

    public InputProfileIdentity? Active()
    {
        int result = Manager.GetActiveProfile(in KeyboardCategory, out var profile);
        Marshal.ThrowExceptionForHR(result);
        return result == 0 ? Identity(profile) : null;
    }

    public IReadOnlyList<InputProfile> Enumerate()
    {
        Marshal.ThrowExceptionForHR(Manager.EnumProfiles(0, out var iterator));
        try
        {
            var profiles = new List<InputProfile>();
            for (int count = 0; count < 1024; count++)
            {
                int result = iterator.Next(1, out var profile, out uint fetched);
                Marshal.ThrowExceptionForHR(result);
                if (result == 1 && fetched == 0) return profiles;
                if (result != 0 || fetched != 1) throw new IOException("Invalid input profile enumeration.");
                if (profile.Type is not (1 or 2) || profile.Type == 1 && profile.CategoryId != KeyboardCategory) continue;
                var id = Identity(profile);
                bool enabled = (profile.Flags & 2) != 0 && (profile.Flags & 4) == 0;
                int known = Array.FindIndex(WindowsProfiles, p => p.Class == id.ClassId && p.Profile == id.ProfileId);
                bool system = known >= 0 || IsSystemComponent(profile);
                profiles.Add(new(id, enabled, system, known >= 0 ? known : WindowsProfiles.Length));
            }
            throw new IOException("Too many input profiles.");
        }
        finally { Marshal.ReleaseComObject(iterator); }
    }

    public bool IsInitialized(InputProfileIdentity? active, IReadOnlyList<InputProfile> available)
    {
        if (active is null) return false;
        bool expectsTextService = false;
        if (active.Type == 2)
        {
            if (!_configuredTextServices.TryGetValue(active.LanguageId, out expectsTextService))
                _configuredTextServices[active.LanguageId] = expectsTextService = HasConfiguredTextService(active.LanguageId);
        }
        return IsRuntimeInitialized(active, available, expectsTextService);
    }

    internal static bool IsRuntimeInitialized(InputProfileIdentity? active, IReadOnlyList<InputProfile> available, bool expectsTextService) =>
        active is not null && available.Any(p => p.Enabled && p.Identity == active)
        // Before the user's TSF configuration loads, Windows exposes an enabled
        // bare layout while every configured text service still appears disabled.
        && (active.Type != 2 || !expectsTextService
            || available.Any(p => p.Enabled && p.Identity.Type == 1 && p.Identity.LanguageId == active.LanguageId));

    private static bool HasConfiguredTextService(ushort language)
    {
        // This is only a read-only initialization hint. Candidate availability and
        // the actual selection still come from TSF, never from account defaults.
        using var settings = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile");
        if (settings is null) return true; // An unknown store cannot establish that a bare layout is final.
        foreach (string name in settings.GetSubKeyNames())
        {
            using var entry = settings.OpenSubKey(name);
            if (entry is not null && entry.GetValueNames().Any(value => IsTextServiceSetting(value, language))) return true;
        }
        return false;
    }

    internal static bool IsTextServiceSetting(string value, ushort language) => value.Length == 81 && value[4] == ':'
        && ushort.TryParse(value.AsSpan(0, 4), System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out ushort configuredLanguage) && configuredLanguage == language
        && Guid.TryParseExact(value.AsSpan(5, 38), "B", out Guid clsid) && clsid != Guid.Empty
        && Guid.TryParseExact(value.AsSpan(43, 38), "B", out Guid profile) && profile != Guid.Empty;

    public bool Activate(InputProfileIdentity profile)
    {
        Guid clsid = profile.ClassId, id = profile.ProfileId;
        int result = Manager.ActivateProfile(profile.Type, profile.LanguageId, in clsid, in id,
            profile.Type == 2 ? new IntPtr(profile.KeyboardLayout) : IntPtr.Zero, SessionActivation);
        Marshal.ThrowExceptionForHR(result);
        return result == 0;
    }

    public async Task<bool> ConfirmAsync(InputProfileIdentity profile, CancellationToken cancel)
    {
        // Read back from another GUI process after releasing pending TSF messages.
        // A caller-local GetActiveProfile success alone is insufficient.
        await Task.Delay(150, cancel);
        var info = TaskLauncher.ProcessInfo(Paths.Executable, "input-method-read",
            Paths.ParentSessionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ChildInputPreparation.ParentSessionForHelper.ToString(System.Globalization.CultureInfo.InvariantCulture));
        info.RedirectStandardOutput = true;
        info.StandardOutputEncoding = new UTF8Encoding(false);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start input profile confirmation.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            string json = await process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return process.ExitCode == 0 && JsonSerializer.Deserialize<InputProfileIdentity>(json, Paths.Json) == profile;
        }
        finally
        {
            if (!process.HasExited) process.Kill(); // This exact Process instance was created above in the child session.
        }
    }

    private static InputProfileIdentity Identity(NativeProfile p) => new(p.Type, p.Language, p.ClassId, p.ProfileId, p.Layout.ToInt64());

    private static bool IsSystemComponent(NativeProfile profile)
    {
        try
        {
            if (profile.Type == 1)
            {
                using var server = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{profile.ClassId}}}\InprocServer32");
                string? path = server?.GetValue(null) as string;
                return !string.Equals(Path.GetFileName(path), "msctf.dll", StringComparison.OrdinalIgnoreCase) && ProtectedFile(path);
            }
            if ((profile.Flags & 4) != 0 || profile.Layout == IntPtr.Zero) return false;
            uint layout = unchecked((uint)profile.Layout.ToInt64());
            uint device = layout >> 16;
            using var layouts = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts");
            if (layouts is null || device is >= 0xe000 and < 0xf000) return false;
            string? keyName = device < 0xe000 ? device.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) : null;
            if (device >= 0xf000)
            {
                string variant = (device & 0xfff).ToString("x4", System.Globalization.CultureInfo.InvariantCulture);
                var matches = new List<string>();
                foreach (string name in layouts.GetSubKeyNames())
                {
                    if (!uint.TryParse(name, System.Globalization.NumberStyles.HexNumber, null, out uint value)
                        || (value & 0xffff) != (layout & 0xffff)) continue;
                    using var entry = layouts.OpenSubKey(name);
                    if (string.Equals(entry?.GetValue("Layout Id") as string, variant, StringComparison.OrdinalIgnoreCase)) matches.Add(name);
                }
                if (matches.Count == 1) keyName = matches[0];
            }
            if (keyName is null) return false;
            using var keyboard = layouts.OpenSubKey(keyName);
            string? file = keyboard?.GetValue("Layout File") as string;
            return !string.IsNullOrEmpty(file) && Path.GetFileName(file) == file
                && ProtectedFile(Path.Combine(Environment.SystemDirectory, file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }

    private static bool ProtectedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim('"')));
        string root = Path.TrimEndingDirectorySeparator(Environment.SystemDirectory) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) && SfcIsFileProtected(IntPtr.Zero, full);
    }

    public void Dispose() => Marshal.ReleaseComObject(_instance);
    [DllImport("sfc.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SfcIsFileProtected(IntPtr handle, string file);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeProfile
    {
        public uint Type;
        public ushort Language;
        public Guid ClassId, ProfileId, CategoryId;
        public IntPtr Substitute;
        public uint Caps;
        public IntPtr Layout;
        public uint Flags;
    }

    [ComImport, Guid("71c6e74c-0f28-11d8-a82a-00065b84435c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProfileManager
    {
        [PreserveSig] int ActivateProfile(uint type, ushort language, in Guid clsid, in Guid profile, IntPtr layout, uint flags);
        [PreserveSig] int DeactivateProfile(uint type, ushort language, in Guid clsid, in Guid profile, IntPtr layout, uint flags);
        [PreserveSig] int GetProfile(uint type, ushort language, in Guid clsid, in Guid profile, IntPtr layout, out NativeProfile value);
        [PreserveSig] int EnumProfiles(ushort language, out IProfileEnumerator profiles);
        [PreserveSig] int ReleaseInputProcessor(in Guid clsid, uint flags);
        [PreserveSig] int RegisterProfile(in Guid clsid, ushort language, in Guid profile, IntPtr description, uint descriptionLength,
            IntPtr file, uint fileLength, uint icon, IntPtr substitute, uint preferredLayout, [MarshalAs(UnmanagedType.Bool)] bool enabled, uint flags);
        [PreserveSig] int UnregisterProfile(in Guid clsid, ushort language, in Guid profile, uint flags);
        [PreserveSig] int GetActiveProfile(in Guid category, out NativeProfile profile);
    }

    [ComImport, Guid("71c6e74d-0f28-11d8-a82a-00065b84435c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProfileEnumerator
    {
        [PreserveSig] int Clone(out IProfileEnumerator result);
        [PreserveSig] int Next(uint count, out NativeProfile profile, out uint fetched);
        [PreserveSig] int Reset();
        [PreserveSig] int Skip(uint count);
    }
}
