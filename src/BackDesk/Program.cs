using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BackDesk.Interop;
using BackDesk.Mcp;
using BackDesk.Runtime;
using BackDesk.UI;

namespace BackDesk;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.FirstOrDefault() == "worker") return WorkerLauncher.Run(args);
            if (args.FirstOrDefault() is "input-method-prepare" or "input-method-read") return ChildInputPreparation.Run(args);
            var options = Options.Parse(args);
            Paths.SetChannel(options.Channel);
            if (Paths.ParentSessionId == 0) throw new InvalidOperationException("Run BackDesk in your signed-in Windows session.");
            if (options.Command is "host" or "view") return RunHost(options.Command == "view");
            if (options.Command == "interop-check") return CheckInterop();
            return RunCommandAsync(options).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Log.Error("application", error);
            using var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
            stderr.WriteLine($"BackDesk: {error.Message}");
            return 1;
        }
    }

    private static int CheckInterop()
    {
        // ActiveX creation and disposal must stay on the same STA thread.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        uint? before = Native.ChildId();
        using var form = new Form { ShowInTaskbar = false };
        _ = form.Handle;
        using var control = new RdpControl();
        form.Controls.Add(control);
        control.InitializeHandle();
        control.ConfigureChild(new DesktopSettings());
        using (var supplied = LoginCredentials.FromText(new LoginAccount("test", "interop"), "interop-test-value"))
            control.ConfigureChild(new DesktopSettings(), supplied);
        control.ConfigureChild(new DesktopSettings());
        if (!PointerGuard.Installed || control.ConnectionState != 0 || before != Native.ChildId())
            throw new InvalidOperationException("RDP interop verification failed.");
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        stdout.WriteLine(new JsonObject { ["connected"] = false, ["childUnchanged"] = true, ["pointerGuard"] = PointerGuard.Status() }.ToJsonString());
        return 0;
    }

    private static int RunHost(bool show)
    {
        if (show && ControlClient.RequestAsync("show").GetAwaiter().GetResult() is not null) return 0;
        using var gate = new Mutex(false, Paths.HostMutex);
        bool owned;
        try { owned = gate.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            if (show) ControlClient.RequestAsync("show", 1000).GetAwaiter().GetResult();
            return 0;
        }
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var host = new DesktopHost(show);
            host.FormClosed += (_, _) => Application.ExitThread();
            if (show) host.Show(); else host.CreateHiddenHost();
            Application.Run();
            return 0;
        }
        finally { gate.ReleaseMutex(); }
    }

    private static async Task<int> RunCommandAsync(Options options)
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var desktop = new ControlClient();
        if (options.Command == "mcp")
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            await using var duo = DuoAgentClient.TryCreate();
            await using var mcp = new McpServer(desktop, duo);
            await mcp.RunAsync(input, stdout);
            return 0;
        }
        if (options.Command == "config") { await stdout.WriteLineAsync(Configuration(!options.Json)); return 0; }
        if (options.Command == "version") { await stdout.WriteLineAsync("BackDesk " + BuildInfo.Version); return 0; }
        if (options.Command == "help")
        {
            await stdout.WriteLineAsync("BackDesk [view|mcp|start|signin|status|stop|quit|doctor|enable|config|prepare-input] [--channel NAME] [--json]\nview: open the monitor without starting a desktop\nsignin: open the account-password form inside the monitor\nmcp: serve tools over stdio; desktop starts on actual use\nstop: sign out the owned desktop; quit: stop and exit the host\nprepare-input: prefer an available system input method in the existing owned desktop\nenable: one-time Windows setup, may require elevation\nconfig: print Codex TOML, or generic JSON with --json\nBACKDESK_DUO_ENDPOINT: opt into the loopback DuoCore per-Agent session backend; use BACKDESK_DUO_TOKEN or BACKDESK_DUO_TOKEN_FILE for its local bearer token");
            return 0;
        }
        if (options.Command == "enable")
        {
            bool changed = Native.EnableChildSessions();
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new { enabled = true, signOutRequired = changed, message = changed ? "已启用。请保存工作，注销 Windows 后重新登录。" : "子桌面功能已启用。" }, Paths.Json));
            return 0;
        }
        if (options.Command == "doctor")
        {
            string? componentError = null;
            try { await DriverDeployment.VerifyAsync(); } catch (Exception error) { componentError = error is DesktopException known ? known.Code : error.GetType().Name; }
            var status = await desktop.StatusAsync(default);
            var duoBackend = await DuoBackendDiagnostics.InspectAsync(default);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new
            {
                backdeskVersion = BuildInfo.Version,
                windows = Environment.OSVersion.VersionString,
                parentSessionId = Paths.ParentSessionId,
                childSessionsEnabled = Native.ChildSessionsEnabled(),
                childSessionId = Native.ChildId(),
                driverVersion = DriverDeployment.Lock.Version,
                driverVerified = componentError is null,
                componentError,
                duoBackend,
                logFile = Log.FilePath,
                logWriteError = Log.LastWriteError,
                lastStartupFailure = Paths.Read<StartupFailure>(Paths.FailureFile),
                desktop = status
            }, Paths.Json));
            var backendReady = !duoBackend.EndpointConfigured ? Native.ChildSessionsEnabled() :
                duoBackend.EndpointError is null && duoBackend.TokenError is null && duoBackend.ControlAuthenticated == true &&
                duoBackend.ControlError is null;
            return componentError is null && backendReady ? 0 : 1;
        }
        if (options.Command == "prepare-input")
        {
            var current = await desktop.StatusAsync(default);
            if (!current.Ready || current.ChildSessionId is not uint child)
                throw new DesktopException("desktop_not_ready", "请先启动子桌面。");
            if (!current.ViewOnly) throw new DesktopException("user_control", "请先交还子桌面控制权。");
            var owned = Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile);
            if (owned is null || owned.ChildSessionId != child)
                throw new DesktopException("desktop_not_owned", "无法确认子桌面归属。");
            await using var held = await desktop.HoldOperationAsync(default);
            var result = await ChildInputPreparation.PrepareAsync(child, default);
            if (Paths.Read<EnvironmentRecord>(Paths.EnvironmentFile) is { } latest
                && latest.ChildSessionId == child && latest.Generation == owned.Generation)
                Paths.Save(Paths.EnvironmentFile, latest with { InputMethod = result });
            await stdout.WriteLineAsync(JsonSerializer.Serialize(result, Paths.Json));
            return 0;
        }
        DesktopState state;
        if (options.Command == "start") state = await desktop.StartAsync(default);
        else if (options.Command == "stop") state = await desktop.StopAsync(default);
        else if (options.Command == "status") state = await desktop.StatusAsync(default);
        else if (options.Command == "signin")
        {
            await ControlClient.EnsureHostAsync(default);
            state = (await ControlClient.RequestAsync("signin", 1000))!["state"]!.Deserialize<DesktopState>(Paths.Json)!;
        }
        else if (options.Command == "quit")
        {
            var response = await ControlClient.RequestAsync("quit");
            state = response is null ? await desktop.StopAsync(default) : response["state"]!.Deserialize<DesktopState>(Paths.Json)!;
        }
        else throw new ArgumentException("Unknown command.");
        await stdout.WriteLineAsync(JsonSerializer.Serialize(state, Paths.Json));
        return state.Phase is "error" or "needs_setup" or "needs_sign_in" ? 1 : 0;
    }

    internal static string Configuration(bool toml)
    {
        string[] arguments = Paths.Channel == "main" ? ["mcp"] : ["mcp", "--channel", Paths.Channel];
        if (toml) return $"[mcp_servers.backdesk]\ncommand = {JsonSerializer.Serialize(Paths.Executable)}\nargs = {JsonSerializer.Serialize(arguments)}\nstartup_timeout_sec = 15\ntool_timeout_sec = 180\n";
        var node = new JsonObject { ["mcpServers"] = new JsonObject { ["backdesk"] = new JsonObject { ["command"] = Paths.Executable, ["args"] = new JsonArray(arguments.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) } } };
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

internal sealed record Options(string Command, string Channel, bool Json)
{
    internal static Options Parse(string[] args)
    {
        string command = "view", channel = "main";
        bool json = false;
        foreach (string value in args.Where(x => x.IndexOf('\0') >= 0)) throw new ArgumentException("Invalid argument.");
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--channel": channel = args[++i]; break;
                case "--json": json = true; break;
                case "--version": command = "version"; break;
                case "--help" or "-h": command = "help"; break;
                case "view" or "host" or "mcp" or "start" or "signin" or "status" or "stop" or "quit" or "doctor" or "enable" or "config" or "interop-check" or "prepare-input": command = args[i]; break;
                default: throw new ArgumentException("Unknown argument: " + args[i]);
            }
        }
        return new(command, channel, json);
    }
}
