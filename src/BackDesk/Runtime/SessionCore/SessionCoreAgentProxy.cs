using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace BackDesk.Runtime.SessionCore;

internal static class SessionCoreAgentProxy
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 5 || args[0] != "core-agent-proxy" ||
            !uint.TryParse(args[1], out var expectedSession))
            throw new ArgumentException("core-agent-proxy <session-id> <pipe-name> <generation> <cua-driver.exe> [args...]");
        if ((uint)Environment.ProcessId == 0) throw new InvalidOperationException("Invalid proxy process.");
        if ((uint)Process.GetCurrentProcess().SessionId != expectedSession)
            throw new InvalidOperationException("The SessionCore proxy is running in an unexpected Windows session.");
        var pipeName = args[2];
        var generation = args[3];
        var cuaExecutable = Path.GetFullPath(args[4]);
        SessionCoreIpc.ValidatePipeName(pipeName);
        if (string.IsNullOrWhiteSpace(generation) || generation.Length > 64 || generation.Any(char.IsControl))
            throw new ArgumentException("Invalid proxy generation.");
        if (!File.Exists(cuaExecutable)) throw new FileNotFoundException("The SessionCore Cua driver is missing.", cuaExecutable);

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The proxy has no user SID.");
        ConfigureManagedUserPrivacy();
        await using var driver = StdioJsonRpcProcess.Start(cuaExecutable, args.Skip(5).ToArray(), generation);
        await InitializeDriverAsync(driver).ConfigureAwait(false);
        using var pipe = SessionCoreIpc.CreateServerPipe(pipeName, user);
        await pipe.WaitForConnectionAsync().ConfigureAwait(false);
        while (pipe.IsConnected)
        {
            ReadOnlyMemory<byte> request;
            try { request = await SessionCoreIpc.ReadFrameAsync(pipe, default).ConfigureAwait(false); }
            catch (EndOfStreamException) { break; }
            var response = await driver.ForwardAsync(request, default).ConfigureAwait(false);
            await SessionCoreIpc.WriteFrameAsync(pipe, response, default).ConfigureAwait(false);
        }
        return 0;
    }


    private static async Task InitializeDriverAsync(StdioJsonRpcProcess driver)
    {
        // The Cua driver negotiates its legacy MCP era only through an explicit initialize
        // handshake; without it every request is treated as modern-era and rejected for
        // missing per-request metadata. Mirror the child-mode DriverBridge handshake.
        var initialize = "{\"jsonrpc\":\"2.0\",\"id\":\"proxy-init\",\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"BackDesk.SessionCore\",\"version\":\"\"}}}";
        var response = await driver.ForwardAsync(System.Text.Encoding.UTF8.GetBytes(initialize), default).ConfigureAwait(false);
        if (!System.Text.Encoding.UTF8.GetString(response.Span).Contains("\"result\""))
            throw new InvalidOperationException("The SessionCore Cua driver refused the MCP initialize handshake.");
        var initialized = System.Text.Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        await driver.ForwardAsync(initialized, default).ConfigureAwait(false);
    }

    private static void ConfigureManagedUserPrivacy()
    {
        try
        {
            SetDword(@"Software\Policies\Microsoft\Windows\OOBE", "DisablePrivacyExperience", 1);
            SetString(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location", "Value", "Deny");
            SetDword(@"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
            SetDword(@"Software\Microsoft\Input\TIPC", "Enabled", 0);
            SetDword(@"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1);
            SetDword(@"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0);
            SetDword(@"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy", "HasAccepted", 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Console.Error.WriteLine("SessionCore managed-user privacy configuration failed: " + error.GetType().Name);
        }
    }

    private static void SetDword(string path, string name, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void SetString(string path, string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private sealed class StdioJsonRpcProcess : IAsyncDisposable
    {
        private readonly Process process;
        private readonly SemaphoreSlim calls = new(1, 1);
        private readonly Task stderrDrain;
        private int disposed;

        private StdioJsonRpcProcess(Process process)
        {
            this.process = process;
            stderrDrain = DrainStandardErrorAsync(process);
        }

        internal static StdioJsonRpcProcess Start(string executable, IReadOnlyList<string> arguments, string generation)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var argument in arguments.Count == 0 ? ["mcp"] : arguments)
            {
                if (argument.Contains('\0')) throw new ArgumentException("Cua arguments cannot contain NUL.");
                start.ArgumentList.Add(argument);
            }
            start.Environment["BACKDESK_SESSION_CORE_PROXY_GENERATION"] = generation;
            var process = Process.Start(start) ?? throw new IOException("Could not start the SessionCore Cua driver.");
            return new StdioJsonRpcProcess(process);
        }

        internal async Task<ReadOnlyMemory<byte>> ForwardAsync(ReadOnlyMemory<byte> request, CancellationToken cancel)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var text = Encoding.UTF8.GetString(request.Span).TrimEnd('\r', '\n');
            if (text.Length == 0) throw new InvalidDataException("Empty JSON-RPC request.");
            string? expectedId = null;
            try { expectedId = JsonNode.Parse(text)?["id"]?.ToJsonString(); }
            catch (JsonException) { }
            await calls.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                await process.StandardInput.WriteLineAsync(text.AsMemory(), cancel).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancel).ConfigureAwait(false);
                if (expectedId is null) return Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"result\":{}}");
                while (await process.StandardOutput.ReadLineAsync(cancel).ConfigureAwait(false) is { } line)
                {
                    JsonNode? message;
                    try { message = JsonNode.Parse(line); }
                    catch (JsonException) { continue; }
                    if (message?["id"]?.ToJsonString() == expectedId) return Encoding.UTF8.GetBytes(line);
                }
                throw new EndOfStreamException("The SessionCore Cua driver closed its output.");
            }
            finally { calls.Release(); }
        }

        private static async Task DrainStandardErrorAsync(Process process)
        {
            try { while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { process.StandardInput.Close(); } catch { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } }
            catch (InvalidOperationException) { }
            try { await stderrDrain.ConfigureAwait(false); } catch { }
            process.Dispose();
            calls.Dispose();
        }
    }
}
