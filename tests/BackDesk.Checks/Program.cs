using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Reflection;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using BackDesk;
using BackDesk.Interop;
using BackDesk.Mcp;
using BackDesk.Runtime;
using BackDesk.Runtime.SessionCore;
using BackDesk.UI;
using System.Windows.Forms;

Paths.SetChannel("checks-" + Guid.NewGuid().ToString("N"));
if (args.Length == 2 && args[0] == "--executable")
{
    await ExternalColdMcp(Path.GetFullPath(args[1]));
    Console.WriteLine("PASS packaged MCP cold start across three independent connections; no host or desktop created.");
    return;
}
var checks = new (string Name, Func<Task> Run)[]
{
    ("cold MCP initialization and tool discovery never start a desktop", ColdDiscovery),
    ("invalid tool arguments are rejected before startup", InvalidArguments),
    ("status, stop and monitor calls have separate lifecycle semantics", Controls),
    ("manual stop prevents implicit desktop restart", ManualStop),
    ("malformed protocol messages do not end the MCP connection", MalformedProtocol),
    ("a failed start is reported as a tool error", FailedStart),
    ("a busy desktop rejects work immediately while stop remains available", BusyAndStop),
    ("Windows command-line quoting round-trips literal arguments", Quoting),
    ("session guards reject parent and unverified targets", SessionGuards),
    ("Unicode session identity lookup verifies the current Windows account", SessionAccountLookup),
    ("child discovery distinguishes reserved IDs from live sessions and denied queries", ChildDiscovery),
    ("startup suppression excludes parent, console, unverified and existing sessions", StartupSuppressionChecks.SessionBoundaries),
    ("startup markers affect only the owned child and leave no keys after cleanup", StartupSuppressionChecks.ScopedCreationAndCleanup),
    ("startup cleanup preserves existing and externally modified Explorer state", StartupSuppressionChecks.ExistingAndModifiedState),
    ("startup cleanup cannot follow a replaced session registry path", StartupSuppressionChecks.ReplacedSessionPath),
    ("startup suppression waits for account verification and degrades gracefully", StartupSuppressionChecks.FailureAndRetry),
    ("host disposal releases its startup flags without changing the live child", () => OnSta(StartupSuppressionChecks.HostDisposal)),
    ("input preparation refuses parent, console and mismatched worker sessions", InputMethodChecks.Sessions),
    ("system input selection supports multiple languages and preserves native keyboard variants", InputMethodChecks.Languages),
    ("missing, disabled and unreadable input profiles retain the user's selection", InputMethodChecks.Fallbacks),
    ("unconfirmed and partial input switches restore the original selection", InputMethodChecks.Rollback),
    ("input preparation is bounded, restores on cancellation and persists its MCP result", InputMethodChecks.LimitsAndState),
    ("cold capture waits for the first usable image on the same connection", DelayedCapture),
    ("capture readiness has a deadline and respects stop cancellation", CaptureDeadline),
    ("capture transport faults fail without reconnecting or replaying", CaptureTransportFailure),
    ("default and entered logins do not read saved passwords unnecessarily", DirectLoginSources),
    ("missing default credentials fall back once and release the saved secret", SavedLoginFallback),
    ("saved authentication failure stops without cycling login sources", SavedLoginFailure),
    ("transport failures and cancellation do not trigger password fallback", LoginFailureBoundaries),
    ("only incomplete authentication stages request an in-app sign-in", SignInStageBoundaries),
    ("Credential Manager round-trips an isolated synthetic credential and forgets it", CredentialRoundTrip),
    ("observer resize preserves session settings and follows actual desktop dimensions", ObserverResize),
    ("the upscaling button preserves session state and remembers the local preference", () => OnSta(CheckObserverUpscaling)),
    ("Duo token configuration fails before any network request", DuoClientChecks.TokenConfiguration),
    ("Duo token file produces the exact bearer header", DuoClientChecks.TokenFileBearerHeader),
    ("backend selection persists child and Duo switching with environment overrides", DuoClientChecks.BackendSelectionPersistence),
    ("backend manager exposes core and mediation operations without probing", () => OnSta(CheckBackendManagerDialog)),
    ("core backend mode hides child-only controls and keeps lifecycle visible", () => OnSta(CheckCoreBackendHostUi)),
    ("SessionCore token generation and hashing reject malformed secrets", CoreCommandChecks.TokenFormatAndHash),
    ("legacy bundle and upgrade arguments are rejected before host mutation", CoreCommandChecks.LegacyBundleAndUpgradeArgumentsAreRejectedBeforeHostMutation),
    ("core mediation malformed arguments are rejected before elevation", CoreCommandChecks.MediationArgumentsAreRejectedBeforeElevation),
    ("SessionCore local credentials are host-qualified for workgroup CredSSP", CoreCommandChecks.SessionCoreCredentialDomainNormalization),
    ("core mediation precheck preserves hard prerequisite invariants", CoreCommandChecks.MediationPrecheckInvariants),
    ("repeated core repair rollback preserves the restored payload", CoreCommandChecks.RepairPayloadRestoreIsIdempotent),
    ("core rotate-token uses the control plane without token output", CoreCommandChecks.RotateTokenUsesControlPlaneWithoutTokenOutput),
    ("Duo diagnostics distinguish disabled, invalid, missing and unreachable configuration", DuoClientChecks.DiagnosticsConfiguration),
    ("Duo diagnostics probe reports an authenticated control plane", DuoClientChecks.DiagnosticsProbe),
    ("shared main core agent reattaches without implicit stop", DuoClientChecks.SharedMainAgentReattachesWithoutImplicitStop),
    ("core input lease is exclusive and reusable after release", CoreInputLeaseExclusive),
    ("core viewer key is not serialized into desktop state", CoreViewerKeyIsNotSerialized),
    ("core viewer reuses same-sized frame storage", () => OnSta(CheckCoreViewerFrameReuse)),
    ("core startup task command parser handles quoted and spaced executables", CoreStartupTaskCommandParser),
    ("core startup configuration normalizes allowed target ids", CoreStartupConfigurationNormalization)
};
foreach (var (name, run) in checks) { await run(); Console.WriteLine("PASS " + name); }
Console.WriteLine($"{checks.Length} checks passed. No desktop was created and no input was injected. Credential tests use an isolated synthetic entry.");

static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }


static Task CoreInputLeaseExclusive()
{
    string agent = "lease-check-" + Guid.NewGuid().ToString("N");
    using var first = CoreInputLease.TryAcquire(agent);
    Require(first is not null, "first Core input lease was not acquired");
    Require(CoreInputLease.TryAcquire(agent) is null, "second Core input lease was acquired while held");
    first!.Dispose();
    using var second = CoreInputLease.TryAcquire(agent);
    Require(second is not null, "Core input lease was not reusable after release");
    return Task.CompletedTask;
}


static Task CoreViewerKeyIsNotSerialized()
{
    var state = new DesktopState { Backend = "core", CoreViewerPort = 12345, CoreViewerKey = "sensitive-viewer-key" };
    var json = System.Text.Json.JsonSerializer.Serialize(state, Paths.Json);
    Require(json.Contains("coreViewerPort", StringComparison.Ordinal), "The non-secret Core viewer port was not serialized.");
    Require(!json.Contains("sensitive-viewer-key", StringComparison.Ordinal) && !json.Contains("coreViewerKey", StringComparison.Ordinal),
        "The Core viewer key leaked into serialized desktop state.");
    return Task.CompletedTask;
}


static void CheckCoreViewerFrameReuse()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var viewer = new CoreViewerControl();
    _ = viewer.Handle;
    var key = "viewer-test-key-0000000000000000";
    viewer.Connect(((IPEndPoint)listener.LocalEndpoint).Port, key);
    using var server = listener.AcceptTcpClient();
    using var network = server.GetStream();
    var greeting = new List<byte>();
    while (!greeting.Contains((byte)'\n'))
    {
        var value = network.ReadByte();
        if (value < 0) throw new EndOfStreamException();
        greeting.Add((byte)value);
    }
    Require(Encoding.ASCII.GetString(greeting.ToArray()) == "BDVIEW1 " + key + "\n", "Core viewer greeting did not use the expected key.");
    var ok = Encoding.ASCII.GetBytes("BDOK1\n");
    network.Write(ok, 0, ok.Length);

    void WriteFrame(byte fill, uint frameId)
    {
        const uint width = 4, height = 2, stride = width * 4;
        var payload = new byte[stride * height];
        Array.Fill(payload, fill);
        var header = new byte[32];
        header[0] = (byte)'B'; header[1] = (byte)'D'; header[2] = (byte)'F'; header[3] = (byte)'R';
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), stride);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24, 8), frameId);
        network.Write(header, 0, header.Length);
        network.Write(payload, 0, payload.Length);
    }

    void WriteTile(byte fill, uint frameId)
    {
        const uint desktopWidth = 4, desktopHeight = 2, x = 1, y = 0, width = 2, height = 1, stride = width * 4;
        var payload = new byte[stride * height];
        Array.Fill(payload, fill);
        var header = new byte[48];
        header[0] = (byte)'B'; header[1] = (byte)'D'; header[2] = (byte)'F'; header[3] = (byte)'R';
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), desktopWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), desktopHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), x);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), y);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32, 4), stride);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(40, 8), frameId);
        network.Write(header, 0, header.Length);
        network.Write(payload, 0, payload.Length);
    }

    void Pump(int count)
    {
        for (var index = 0; index < count; index++)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }

    WriteFrame(20, 1);
    Pump(30);
    Require(viewer.RemoteDesktopSize == new Size(4, 2), "Core viewer did not publish the first synthetic frame.");
    var hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    var first = typeof(CoreViewerControl).GetField("frame", hidden)!.GetValue(viewer);
    WriteTile(240, 2);
    Pump(30);
    var second = typeof(CoreViewerControl).GetField("frame", hidden)!.GetValue(viewer);
    Require(first is not null && ReferenceEquals(first, second), "Core viewer allocated a new bitmap for a same-sized frame tile.");
    Require(second is Bitmap bitmap && bitmap.GetPixel(1, 0).R == 240 && bitmap.GetPixel(3, 1).R == 20,
        "Core viewer did not apply a synthetic incremental tile inside the existing frame.");
    viewer.Disconnect();
    listener.Stop();
}


static Task CoreStartupTaskCommandParser()
{
    var root = Path.Combine(Path.GetTempPath(), "BackDeskStartupParser" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var spaced = Path.Combine(root, "tool with spaces.exe");
        File.WriteAllText(spaced, "");
        Require(SessionCoreManagedUserHardening.ExecutableFromCommand("\"" + spaced + "\" /flag") == spaced, "quoted task executable was not parsed");
        Require(SessionCoreManagedUserHardening.ExecutableFromCommand(spaced + " /flag") == spaced, "unquoted spaced task executable was not parsed");
        Require(SessionCoreManagedUserHardening.ExecutableFromCommand("missing-" + Guid.NewGuid().ToString("N") + ".exe /flag") is null, "missing task executable was accepted");
        return Task.CompletedTask;
    }
    finally { Directory.Delete(root, recursive: true); }
}


static Task CoreStartupConfigurationNormalization()
{
    var value = new SessionCoreStartupConfiguration
    {
        AllowedStartupItems = [" target-a ", "target-a", "", "target-b"]
    }.Normalize();
    Require(value.SuppressRunStartupEntries && value.SuppressRunOnceStartupEntries, "startup suppression defaults changed");
    Require(value.AllowedStartupItems.SequenceEqual(new[] { "target-a", "target-b" }), "allowed startup items were not normalized");
    return Task.CompletedTask;
}

static Task ObserverResize() => OnSta(CheckObserverResize);

static Task OnSta(Action check)
{
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        try { check(); completion.SetResult(); }
        catch (Exception error) { completion.SetException(error); }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task;
}

static void CheckObserverResize()
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Application.EnableVisualStyles();
    uint? childBefore = Native.ChildId();
    using var host = new DesktopHost(false);
    const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    T Field<T>(string name) => (T)typeof(DesktopHost).GetField(name, hidden)!.GetValue(host)!;
    typeof(DesktopHost).GetMethod("EnsureRdp", hidden)!.Invoke(host, null);
    var rdp = Field<RdpControl>("_rdp");
    var viewport = Field<Panel>("_viewport");
    var settings = new DesktopSettings { Width = 1600, Height = 900 };
    rdp.ConfigureChild(settings);
    host.ClientSize = new Size(1500, 1000);
    IntPtr handleBefore = rdp.Handle;
    var stateBefore = Field<DesktopState>("_state");
    object ocx = typeof(RdpControl).GetProperty("Ocx", hidden)!.GetValue(rdp)!;
    object advanced = Dispatch.Get(ocx, "AdvancedSettings9")!;
    Require(Dispatch.Get(advanced, "SmartSizing") is true, "The viewer did not enable SmartSizing.");

    // A saved preset is not the resolution of the current connection.
    typeof(DesktopHost).GetField("_settings", hidden)!.SetValue(host,
        new DesktopSettings { Width = 1280, Height = 720 });
    foreach (var size in new[] { new Size(1480, 980), new Size(900, 650), new Size(1700, 1100) })
    {
        host.ClientSize = size;
        Require(rdp.Bounds == DesktopHost.FitDesktop(viewport.ClientSize, new Size(1600, 900)),
            "Observer resize used the next connection's preset instead of the current desktop.");
    }

    var sink = new RdpControl.Sink(rdp);
    sink.OnRemoteDesktopSizeChange(1024, 768);
    Require(rdp.Bounds == DesktopHost.FitDesktop(viewport.ClientSize, new Size(1024, 768)),
        "A remote desktop size event did not refresh the viewer's aspect ratio.");
    var validBounds = rdp.Bounds;
    foreach (var size in new[] { Size.Empty, new Size(-1, 768), new Size(1024, 0) })
        sink.OnRemoteDesktopSizeChange(size.Width, size.Height);
    Require(rdp.Bounds == validBounds, "An invalid desktop size replaced a valid layout.");

    int boundsChanges = 0;
    rdp.SizeChanged += (_, _) => boundsChanges++;
    sink.OnRemoteDesktopSizeChange(1024, 768);
    typeof(DesktopHost).GetMethod("LayoutRdp", hidden)!.Invoke(host, null);
    Require(boundsChanges == 0, "An unchanged layout resized the RDP surface again.");
    viewport.Dock = DockStyle.None;
    var boundsBeforeEmpty = rdp.Bounds;
    viewport.Size = Size.Empty;
    Require(rdp.Bounds == boundsBeforeEmpty,
        $"A temporarily empty viewport changed the RDP surface: {boundsBeforeEmpty} -> {rdp.Bounds}; viewport={viewport.ClientSize}.");
    viewport.Size = new Size(700, 500);
    Require(rdp.Bounds == DesktopHost.FitDesktop(viewport.ClientSize, new Size(1024, 768)),
        "The viewer did not resume local scaling after its viewport recovered.");

    Require(rdp.Handle == handleBefore && rdp.ConnectionState == 0 && Native.ChildId() == childBefore,
        "Observer layout recreated the control, connected, or changed the Windows child session.");
    Require(Convert.ToInt32(Dispatch.Get(ocx, "DesktopWidth")) == 1600
        && Convert.ToInt32(Dispatch.Get(ocx, "DesktopHeight")) == 900
        && Dispatch.Get(advanced, "SmartSizing") is true,
        "Observer layout wrote the session resolution or disabled SmartSizing.");
    Require(Field<DesktopState>("_state") == stateBefore,
        "Observer layout changed desktop lifecycle or input ownership.");
}

static void CheckObserverUpscaling()
{
    try { CheckObserverUpscalingCore(); }
    finally { File.Delete(ViewerSettings.FilePath); }
}

static void CheckObserverUpscalingCore()
{
    Require(DesktopHost.FitDesktop(new Size(1600, 1000), new Size(800, 600)) == new Rectangle(400, 200, 800, 600),
        "Upscaling was enabled by default.");
    Require(DesktopHost.FitDesktop(new Size(1600, 1000), new Size(800, 600), true) == new Rectangle(133, 0, 1333, 1000),
        "Upscaling stretched or cropped the desktop instead of preserving its aspect ratio.");
    Require(DesktopHost.FitDesktop(new Size(400, 400), new Size(800, 600), true) == new Rectangle(0, 50, 400, 300),
        "Allowing upscaling stopped the viewer from shrinking large desktops.");

    const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    T Field<T>(DesktopHost owner, string name) => (T)typeof(DesktopHost).GetField(name, hidden)!.GetValue(owner)!;
    uint? childBefore = Native.ChildId();
    using (var host = new DesktopHost(false))
    {
        Field<System.Windows.Forms.Timer>(host, "_watch").Stop();
        Require(!Field<ViewerSettings>(host, "_viewerSettings").AllowUpscaling, "A fresh viewer defaulted to upscaling.");
        typeof(DesktopHost).GetMethod("EnsureRdp", hidden)!.Invoke(host, null);
        var rdp = Field<RdpControl>(host, "_rdp");
        var viewport = Field<Panel>(host, "_viewport");
        var button = Field<ActionButton>(host, "_upscale");
        rdp.ConfigureChild(new DesktopSettings());
        var ready = Field<DesktopState>(host, "_state") with { Phase = "ready" };
        typeof(DesktopHost).GetField("_state", hidden)!.SetValue(host, ready);
        typeof(DesktopHost).GetMethod("SyncUi", hidden)!.Invoke(host, null);
        if (!rdp.SupportsUpscaling)
        {
            Require(!button.Enabled && !button.Selected, "An unsupported upscaling control was offered as active.");
            Console.WriteLine("INFO native upscaling is unavailable; disabled-button fallback verified.");
            return;
        }
        host.ClientSize = new Size(2000, 1400);
        IntPtr handleBefore = rdp.Handle;
        void Click()
        {
            typeof(Button).GetMethod("OnClick", hidden)!.Invoke(button, [EventArgs.Empty]);
            Application.DoEvents();
        }
        Require(button.Enabled && !button.Selected && rdp.Bounds.Size == new Size(1600, 900),
            "The initial upscaling button or native-size layout was incorrect.");
        Click();
        Require(button.Selected && ViewerSettings.Load().AllowUpscaling
            && rdp.Width > 1600 && rdp.Height > 900
            && rdp.Bounds == DesktopHost.FitDesktop(viewport.ClientSize, new Size(1600, 900), true),
            "The button failed to enlarge the desktop locally or persist its preference.");
        host.ClientSize = new Size(900, 650);
        Require(rdp.Bounds == DesktopHost.FitDesktop(viewport.ClientSize, new Size(1600, 900)),
            "An enlarged viewer stopped shrinking after the window became smaller than the desktop.");
        host.ClientSize = new Size(2000, 1400);
        Click();
        Require(!button.Selected && !ViewerSettings.Load().AllowUpscaling && rdp.Bounds.Size == new Size(1600, 900),
            "Turning off upscaling failed to restore and remember the original scale limit.");
        Click();
        object ocx = typeof(RdpControl).GetProperty("Ocx", hidden)!.GetValue(rdp)!;
        Require(rdp.Handle == handleBefore && rdp.ConnectionState == 0 && Native.ChildId() == childBefore
            && Convert.ToInt32(Dispatch.Get(ocx, "DesktopWidth")) == 1600
            && Convert.ToInt32(Dispatch.Get(ocx, "DesktopHeight")) == 900
            && Dispatch.Get(Dispatch.Get(ocx, "AdvancedSettings9")!, "SmartSizing") is true
            && Field<DesktopState>(host, "_state") == ready,
            "The local upscaling button altered session settings, input ownership, or lifecycle state.");
    }
    using var reopened = new DesktopHost(false);
    Require(Field<ViewerSettings>(reopened, "_viewerSettings").AllowUpscaling
        && Field<RdpControl?>(reopened, "_rdp") is null && Native.ChildId() == childBefore,
        "Reopening failed to restore the viewer preference without creating a display connection.");
}

static Task SessionAccountLookup()
{
    Require(Native.SessionAccountMatchesCurrent(checked((uint)Paths.ParentSessionId)), "The current Windows session account could not be verified through the Unicode WTS API.");
    return Task.CompletedTask;
}

static async Task DirectLoginSources()
{
    int calls = 0;
    var source = await LoginCoordinator.ConnectAsync((credentials, _) =>
    {
        Require(credentials is null, "Default login received a supplied password."); calls++; return Task.CompletedTask;
    }, () => throw new InvalidOperationException("Saved password was read after successful default login."), null, default);
    Require(source == LoginSource.Default && calls == 1, "Default authentication was repeated.");
    using var entered = LoginCredentials.FromText(new LoginAccount("test", "user"), "synthetic-entered-value");
    source = await LoginCoordinator.ConnectAsync((credentials, _) =>
    {
        Require(ReferenceEquals(credentials, entered), "Entered credentials were replaced."); calls++; return Task.CompletedTask;
    }, () => throw new InvalidOperationException("Entered login fell back to a stored password."), entered, default);
    Require(source == LoginSource.Entered && calls == 2, "Entered login was not attempted once.");
}

static async Task SavedLoginFallback()
{
    int calls = 0, reads = 0;
    var saved = LoginCredentials.FromText(new LoginAccount("test", "user"), "synthetic-saved-value");
    var source = await LoginCoordinator.ConnectAsync((credentials, _) =>
    {
        calls++;
        if (credentials is null) throw new DesktopException("sign_in_required", "Credentials required.");
        Require(ReferenceEquals(credentials, saved), "Fallback used different credentials.");
        return Task.CompletedTask;
    }, () => { reads++; return saved; }, null, default);
    Require(source == LoginSource.Saved && calls == 2 && reads == 1, "Fallback was skipped or repeated.");
    try { _ = saved.Length; throw new InvalidOperationException("Saved secret remained in the coordinator."); }
    catch (ObjectDisposedException) { }
}

static async Task SavedLoginFailure()
{
    int calls = 0, reads = 0;
    try
    {
        await LoginCoordinator.ConnectAsync((_, _) =>
        {
            calls++; throw new DesktopException("sign_in_required", "Authentication did not complete.");
        }, () => { reads++; return LoginCredentials.FromText(new LoginAccount("test", "user"), "synthetic-rejected-value"); }, null, default);
        throw new InvalidOperationException("An unsuccessful saved login was accepted.");
    }
    catch (DesktopException error) { Require(error.Code == "sign_in_required" && calls == 2 && reads == 1, "Login cycled sources after authentication failure."); }
}

static async Task LoginFailureBoundaries()
{
    foreach (Exception failure in new Exception[] { new IOException("transport"), new TimeoutException(), new DesktopException("child_sessions_disabled", "Setup required.") })
    {
        try
        {
            await LoginCoordinator.ConnectAsync((_, _) => throw failure,
                () => throw new InvalidOperationException("An unrelated failure read saved credentials."), null, default);
            throw new InvalidOperationException("A failed connection was accepted.");
        }
        catch (Exception actual) when (ReferenceEquals(actual, failure)) { }
    }
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    try
    {
        await LoginCoordinator.ConnectAsync((_, _) => throw new InvalidOperationException("Cancelled login connected."),
            () => throw new InvalidOperationException("Cancelled login read a password."), null, cancel.Token);
        throw new InvalidOperationException("Cancellation was ignored.");
    }
    catch (OperationCanceledException) { }
}

static Task SignInStageBoundaries()
{
    Require(LoginCoordinator.NeedsSignIn("sign_in_required", "rdp_login", false), "A missing credential did not request the form.");
    Require(LoginCoordinator.NeedsSignIn("startup_timeout", "rdp_login", false), "An incomplete login timeout had no recovery entry.");
    Require(!LoginCoordinator.NeedsSignIn("startup_timeout", "capture", false), "Capture timeout was treated as a password failure.");
    Require(!LoginCoordinator.NeedsSignIn("sign_in_required", "worker", true), "An already accepted Windows login asked for another password.");
    Require(!LoginCoordinator.NeedsSignIn("rdp_disconnected", "rdp_login", false), "An unknown disconnect was asserted to be a password failure.");
    return Task.CompletedTask;
}

static Task CredentialRoundTrip()
{
    string channel = Paths.Channel + "-synthetic-password";
    var account = new LoginAccount("test", "synthetic-account");
    const string synthetic = "test-only_中文_\"_$()_end";
    using var input = LoginCredentials.FromText(account, synthetic, true);
    Require(!System.Text.Json.JsonSerializer.Serialize(input).Contains(synthetic) && !input.ToString().Contains(synthetic), "Credential text leaked into serialization.");
    try
    {
        Require(!CredentialStore.Contains(channel), "The isolated test entry already exists.");
        CredentialStore.Save(input, channel);
        Require(CredentialStore.Contains(channel), "Saved synthetic entry was missing.");
        using (var loaded = CredentialStore.Read(account, channel))
        {
            Require(loaded is not null && loaded.Length == synthetic.Length, "Credential length did not round-trip.");
            loaded!.UseUnicode((buffer, bytes) => Require(bytes == synthetic.Length * 2 && Marshal.PtrToStringUni(buffer, synthetic.Length) == synthetic, "Unicode credential was altered."));
        }
        try
        {
            using var wrongAccount = CredentialStore.Read(new LoginAccount("test", "different-account"), channel);
            throw new InvalidOperationException("A stored password was accepted for another account.");
        }
        catch (DesktopException error) { Require(error.Code == "saved_credentials_unavailable", "Account mismatch was not distinguished."); }
        Require(CredentialStore.Contains(channel), "A read or unrelated mismatch deleted the credential.");
        CredentialStore.Forget(channel);
        Require(!CredentialStore.Contains(channel) && CredentialStore.Read(account, channel) is null, "Forgotten entry remained available.");
    }
    finally { CredentialStore.Forget(channel); }
    return Task.CompletedTask;
}

static Task ChildDiscovery()
{
    Require(Native.ResolveChildId(uint.MaxValue, _ => throw new InvalidOperationException("Queried the no-child sentinel.")) is null, "No-child sentinel was exposed.");
    Require(Native.ResolveChildId(8, id => (id == 8, 0)) == 8, "A live child was hidden.");
    Require(Native.ResolveChildId(8, _ => (false, 2)) is null, "A reserved ID was treated as an occupied desktop.");
    Require(Native.ResolveChildId(8, _ => (false, 7022)) is null, "A missing session was treated as an occupied desktop.");
    foreach (int code in new[] { 5, 87 })
    {
        try { Native.ResolveChildId(8, _ => (false, code)); throw new InvalidOperationException("An unverified session was treated as absent."); }
        catch (System.ComponentModel.Win32Exception error) { Require(error.NativeErrorCode == code, "Session query error was lost."); }
    }
    return Task.CompletedTask;
}

static JsonObject CaptureResult(bool ready) => new()
{
    ["result"] = new JsonObject
    {
        ["isError"] = !ready,
        ["content"] = ready
            ? new JsonArray(new JsonObject { ["type"] = "image", ["data"] = "test-frame" })
            : new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "The desktop is still initializing." })
    }
};

static async Task DelayedCapture()
{
    int reads = 0;
    await CaptureReadiness.WaitAsync(_ => Task.FromResult(CaptureResult(++reads == 3)), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1), default);
    Require(reads == 3, "A transient first-frame failure ended startup or repeated after success.");
}

static async Task CaptureDeadline()
{
    try
    {
        await CaptureReadiness.WaitAsync(async token => { await Task.Delay(Timeout.Infinite, token); return CaptureResult(true); }, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(1), default);
        throw new InvalidOperationException("Capture readiness had no deadline.");
    }
    catch (DesktopException error) { Require(error.Code == "capture_timeout", "The capture deadline was reported as a sign-in failure."); }
    using var cancel = new CancellationTokenSource();
    int reads = 0;
    var waiting = CaptureReadiness.WaitAsync(async token => { reads++; await Task.Delay(Timeout.Infinite, token); return CaptureResult(true); }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1), cancel.Token);
    cancel.Cancel();
    try { await waiting; throw new InvalidOperationException("Capture readiness ignored stop cancellation."); }
    catch (OperationCanceledException) { Require(reads == 1, "Capture continued after cancellation."); }
}

static async Task CaptureTransportFailure()
{
    int reads = 0;
    try
    {
        await CaptureReadiness.WaitAsync(_ => { reads++; throw new IOException("transport closed"); }, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1), default);
        throw new InvalidOperationException("A broken transport was accepted.");
    }
    catch (IOException) { Require(reads == 1, "A broken transport was retried."); }
}

static async Task ColdDiscovery()
{
    using var catalogSource = typeof(McpServer).Assembly.GetManifestResourceStream("BackDesk.CuaTools")!;
    Require(JsonNode.Parse(catalogSource)!["version"]!.GetValue<string>() == DriverDeployment.Lock.Version,
        "Pinned Cua executable and catalog versions differ.");
    var fake = new FakeDesktop();
    await using var server = new McpServer(fake);
    string lines = string.Join('\n',
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}",
        "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
        "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"ping\"}",
        "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"backdesk_status\"}}");
    var output = new StringWriter();
    await server.RunAsync(new StringReader(lines), output);
    var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => JsonNode.Parse(x)!).ToDictionary(x => x["id"]!.GetValue<int>());
    Require(replies.Count == 4, "Missing MCP responses.");
    var tools = replies[2]["result"]!["tools"]!.AsArray();
    Require(tools.Count == 67 && tools.Any(x => x!["name"]!.GetValue<string>() == "get_desktop_state"), "Pinned Cua catalog was not available offline.");
    Require(fake.Starts == 0 && fake.Stops == 0 && fake.Shows == 0 && fake.Statuses == 1, "Discovery started or changed the desktop.");
}

static async Task InvalidArguments()
{
    var fake = new FakeDesktop(); await using var server = new McpServer(fake);
    foreach (var (name, args) in new[]
    {
        ("click", new JsonObject { ["x"] = "wrong", ["y"] = 3 }),
        ("get_screen_size", new JsonObject { ["unknown"] = true }),
        ("backdesk_start", new JsonObject { ["extra"] = true }),
        ("missing", new JsonObject())
    }) Require((await server.CallAsync(name, args, default))["isError"]!.GetValue<bool>(), "Invalid arguments were accepted.");
    Require(fake.Starts == 0 && fake.Statuses == 0, "Validation reached the desktop.");
}

static async Task Controls()
{
    var fake = new FakeDesktop(); await using var server = new McpServer(fake);
    await server.CallAsync("backdesk_status", new(), default);
    await server.CallAsync("backdesk_stop", new(), default);
    Require(fake.Starts == 0 && fake.Stops == 1, "Stop created a desktop.");
    await server.CallAsync("backdesk_show", new(), default);
    Require(fake.Starts == 0 && fake.Shows == 1, "Showing the monitor started a session.");
    await server.CallAsync("backdesk_start", new(), default);
    Require(fake.Starts == 1, "Explicit start did not reach the desktop controller.");
}

static async Task ManualStop()
{
    var fake = new FakeDesktop { State = new DesktopState { RequiresExplicitStart = true } };
    await using var server = new McpServer(fake);
    var response = await server.CallAsync("get_screen_size", new(), default);
    Require(response["isError"]!.GetValue<bool>() && fake.Starts == 0, "A stale computer call restarted a manually stopped desktop.");
}

static Task Quoting()
{
    string[] cases = ["", "simple", "a b", "a\"b", @"C:\path with spaces\", "literal$()text", "中文路径"];
    foreach (string value in cases)
    {
        IntPtr argv = CommandLineToArgvW("program " + TaskLauncher.Quote(value), out int count);
        try { Require(count == 2 && Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, IntPtr.Size)) == value, "Argument quoting changed a path."); }
        finally { LocalFree(argv); }
    }
    return Task.CompletedTask;
}

static async Task MalformedProtocol()
{
    var fake = new FakeDesktop(); await using var server = new McpServer(fake);
    var output = new StringWriter();
    string[] messages = ["null", "[]", "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":42}",
        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"initialize\",\"params\":{\"protocolVersion\":42}}",
        "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":42}}",
        "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"ping\"}"];
    await server.RunAsync(new StringReader(string.Join('\n', messages)), output);
    var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => JsonNode.Parse(x)!).ToArray();
    Require(replies.Length == messages.Length && replies[^1]["result"] is JsonObject, "Malformed input terminated the protocol connection.");
    Require(replies[3]["result"]!["protocolVersion"]!.GetValue<string>() == "2025-06-18", "Protocol negotiation echoed invalid input.");
    Require(fake.Starts == 0, "Protocol errors started the desktop.");
}

static async Task FailedStart()
{
    var fake = new FakeDesktop { State = new DesktopState { Phase = "detached" } };
    await using var server = new McpServer(fake);
    Require((await server.CallAsync("backdesk_start", new(), default))["isError"]!.GetValue<bool>(), "An incomplete start was reported as success.");
}

static async Task BusyAndStop()
{
    var fake = new BlockingDesktop();
    await using var server = new McpServer(fake);
    using var cancel = new CancellationTokenSource();
    var first = server.CallAsync("get_screen_size", new(), cancel.Token);
    await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var second = await server.CallAsync("get_screen_size", new(), default).WaitAsync(TimeSpan.FromSeconds(1));
    Require(second["structuredContent"]?["errorCode"]?.GetValue<string>() == "busy", "A competing operation queued or reached the desktop.");
    await server.CallAsync("backdesk_stop", new(), default).WaitAsync(TimeSpan.FromSeconds(1));
    Require(fake.Stops == 1 && !first.IsCompleted, "Stop waited for the active operation.");
    cancel.Cancel();
    try { await first; throw new InvalidOperationException("The pending startup ignored cancellation."); }
    catch (OperationCanceledException) { }
}

static async Task ExternalColdMcp(string executable)
{
    uint? before = Native.ChildId();
    for (int attempt = 0; attempt < 3; attempt++)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { "mcp", "--channel", Paths.Channel }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start the packaged MCP process.");
        try
        {
            async Task<JsonNode> Request(string message)
            {
                await process.StandardInput.WriteLineAsync(message);
                await process.StandardInput.FlushAsync();
                string line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new IOException("MCP closed without a response.");
                return JsonNode.Parse(line)!;
            }
            var initialized = await Request("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}");
            Require(initialized["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "BackDesk", "The packaged MCP did not initialize.");
            var listed = await Request("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
            Require(listed["result"]?["tools"]?.AsArray().Count == 67, "Packaged tools are missing.");
            var status = await Request("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"backdesk_status\"}}");
            var state = status["result"]!["structuredContent"]!;
            Require(state["phase"]?.GetValue<string>() == "stopped" && state["hostPid"]?.GetValue<int>() == 0 && state["childSessionId"] is null, "Discovery created a host or desktop.");
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Require(process.ExitCode == 0, "The MCP process did not close cleanly.");
        }
        finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
    }
    Require(Native.ChildId() == before, "Cold MCP connections changed the Windows child session.");
}

static Task SessionGuards()
{
    foreach (uint target in new uint[] { 0, 1, 4, uint.MaxValue })
    {
        bool rejected = false;
        try { Native.ValidateChild(target, 3, 1); } catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "An unverified or parent session was accepted.");
    }
    Native.ValidateChild(3, 3, 1);
    bool launcherRejected = false;
    try { WorkerLauncher.Run(["worker", @"\\.\pipe\backdesk-cua-check", Paths.ParentSessionId.ToString(), Paths.ParentSessionId.ToString()]); }
    catch (InvalidOperationException) { launcherRejected = true; }
    Require(launcherRejected, "The worker launcher accepted the parent desktop.");
    return Task.CompletedTask;
}

static IEnumerable<Control> ControlsDeep(Control root)
{
    yield return root;
    foreach (Control child in root.Controls)
        foreach (var descendant in ControlsDeep(child)) yield return descendant;
}

static void CheckBackendManagerDialog()
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Application.EnableVisualStyles();
    using var dialog = new BackendManagerDialog(refresh: false);
    var controls = ControlsDeep(dialog).ToArray();
    var buttons = controls.OfType<ActionButton>().ToArray();
    foreach (var text in new[] { "启用子桌面", "启用 Core 后端", "安装 SessionCore", "卸载 SessionCore", "启用系统支持", "还原系统支持", "切换到 Core", "切换到 Child", "重置连接密钥", "Core 启动项" })
        Require(buttons.Any(button => button.Text == text), "The backend manager is missing the operation button: " + text);
    foreach (var name in new[] { "刷新", "关闭", "打开日志目录" })
        Require(buttons.Any(button => button.AccessibleName == name), "The backend manager is missing the icon button: " + name);
    Require(buttons.Single(button => button.Text == "卸载 SessionCore").Destructive, "SessionCore uninstall is not marked destructive.");
    var log = controls.OfType<TextBox>().Single();
    Require(log.Multiline && log.ReadOnly, "The backend manager operation log is editable or not multiline.");
    Require(dialog.Text.Contains("后端"), "The backend manager does not have a Chinese management title.");
}

static void CheckCoreBackendHostUi()
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Application.EnableVisualStyles();
    var previousChannel = Paths.Channel;
    Paths.SetChannel("t" + Guid.NewGuid().ToString("N"));
    try
    {
        new BackendSettings { Backend = "core" }.Save();
        using var host = new DesktopHost(false);
        host.ShowInTaskbar = false;
        host.Show();
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(DesktopHost).GetField(name, hidden)!.GetValue(host)!;
        var initialStop = host.StopDesktopAsync().GetAwaiter().GetResult();
        Require(initialStop.Phase == "stopped" && initialStop.ErrorCode is null,
            "Stopping before any Core desktop existed unexpectedly contacted the control plane or failed.");
        typeof(DesktopHost).GetMethod("SetState", hidden, null, [typeof(DesktopState)], null)!.Invoke(host,
            [new DesktopState { Backend = "core", AgentId = "backdesk-main", Phase = "ready", RemoteSessionId = 3, Message = "Core 桌面运行中", ViewOnly = true }]);
        Require(Field<ActionButton>("_take").Visible, "Core mode did not expose input takeover.");
        Require(!Field<ActionButton>("_signin").Visible, "Core mode exposed the child password sign-in button.");
        var stopButton = Field<ActionButton>("_stop");
        var reflectedState = Field<DesktopState>("_state");
        Require(stopButton.Visible, $"Core mode did not expose the lifecycle stop action. state={reflectedState.Backend}/{reflectedState.Phase}/{reflectedState.AgentId} stopParent={stopButton.Parent?.Visible} stopVisible={stopButton.Visible}");
        Require(!Field<ActionButton>("_emptyAction").Visible, "Core mode offered a duplicate start action while already ready.");
        Require(!Field<TableLayoutPanel>("_empty").Visible, "Core mode kept the startup placeholder over the embedded viewer.");
        using var coreViewer = new CoreViewerControl();
        typeof(DesktopHost).GetField("_coreViewer", hidden)!.SetValue(host, coreViewer);
        if (File.Exists(ViewerSettings.FilePath)) File.Delete(ViewerSettings.FilePath);
        var toggleUpscaling = typeof(DesktopHost).GetMethod("ToggleUpscaling", hidden)!;
        toggleUpscaling.Invoke(host, null);
        Require(ViewerSettings.Load().AllowUpscaling, "Core mode ignored the upscaling toggle because no child RDP control exists.");
        toggleUpscaling.Invoke(host, null);
        Require(!ViewerSettings.Load().AllowUpscaling, "Core mode could not turn upscaling back off.");
        typeof(DesktopHost).GetMethod("SetState", hidden, null, [typeof(DesktopState)], null)!.Invoke(host,
            [new DesktopState { Backend = "core", AgentId = "backdesk-main", Phase = "stopped", Message = "Core 桌面已结束", RequiresExplicitStart = true }]);
        Require(!stopButton.Visible, "A stopped Core desktop kept the lifecycle stop action visible.");
    }
    finally
    {
        try { if (File.Exists(BackendSettings.FilePath)) File.Delete(BackendSettings.FilePath); }
        finally { Paths.SetChannel(previousChannel); }
    }
}

[DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CommandLineToArgvW(string command, out int count);
[DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr value);

sealed class FakeDesktop : IDesktopClient
{
    internal int Starts, Stops, Shows, Statuses;
    internal DesktopState State = new();
    public Task<DesktopState> StatusAsync(CancellationToken cancel) { Statuses++; return Task.FromResult(State); }
    public Task<DesktopState> StartAsync(CancellationToken cancel) { Starts++; return Task.FromResult(State); }
    public Task<DesktopState> StopAsync(CancellationToken cancel) { Stops++; return Task.FromResult(State); }
    public Task<DesktopState> ShowAsync(CancellationToken cancel) { Shows++; return Task.FromResult(State); }
    public Task<IAsyncDisposable> HoldOperationAsync(CancellationToken cancel) => throw new InvalidOperationException("A headless check attempted live desktop input.");
}

sealed class BlockingDesktop : IDesktopClient
{
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Stops;
    public Task<DesktopState> StatusAsync(CancellationToken cancel) => Task.FromResult(new DesktopState());
    public async Task<DesktopState> StartAsync(CancellationToken cancel)
    {
        Entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancel);
        throw new InvalidOperationException("Unreachable.");
    }
    public Task<DesktopState> StopAsync(CancellationToken cancel) { Stops++; return Task.FromResult(new DesktopState { RequiresExplicitStart = true }); }
    public Task<DesktopState> ShowAsync(CancellationToken cancel) => throw new NotSupportedException();
    public Task<IAsyncDisposable> HoldOperationAsync(CancellationToken cancel) => throw new InvalidOperationException("A headless check attempted input.");
}
