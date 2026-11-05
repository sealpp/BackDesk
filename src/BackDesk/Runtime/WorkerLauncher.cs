using System.Diagnostics;
using System.Globalization;

namespace BackDesk.Runtime;

internal static class WorkerLauncher
{
    internal static int Run(string[] args)
    {
        if (args.Length != 4 || !uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint child)
            || !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int parent)
            || child == 0 || child != Paths.ParentSessionId || child == parent || parent <= 0
            || !args[1].StartsWith(@"\\.\pipe\backdesk-cua-", StringComparison.Ordinal))
            throw new InvalidOperationException("The worker launcher is not in the expected child session.");
        DriverDeployment.VerifyAsync().GetAwaiter().GetResult();
        var info = TaskLauncher.ProcessInfo(DriverDeployment.Executable, "serve", "--socket", args[1], "--embedded");
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        using var process = Process.Start(info) ?? throw new IOException("Cannot start the child worker.");
        Task output = DrainAsync(process.StandardOutput), errors = DrainAsync(process.StandardError);
        process.WaitForExit();
        Task.WhenAll(output, errors).GetAwaiter().GetResult();
        return process.ExitCode;
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is not null) { }
    }
}
