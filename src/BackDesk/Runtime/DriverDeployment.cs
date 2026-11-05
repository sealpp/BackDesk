using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace BackDesk.Runtime;

internal sealed record DriverLock(string Version, string Asset, string Url, string Sha256, string ExecutableSha256);

internal static class DriverDeployment
{
    internal static readonly DriverLock Lock = LoadLock();
    private static DriverLock LoadLock()
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("BackDesk.DriverLock")!;
        return JsonSerializer.Deserialize<DriverLock>(resource, Paths.Json)!;
    }

    internal static string DirectoryPath => Path.GetFullPath(Environment.GetEnvironmentVariable("BACKDESK_DRIVER_DIR") ?? Path.Combine(AppContext.BaseDirectory, "driver"));
    internal static string Executable => Path.Combine(DirectoryPath, "cua-driver.exe");

    internal static async Task VerifyAsync(CancellationToken cancel = default)
    {
        if (!File.Exists(Executable)) throw new DesktopException("driver_missing", "运行组件缺失，请使用完整便携包。");
        foreach (string companion in new[] { "cua_driver_sdk.dll", "cua-driver-uia.exe", "cua_driver_node_runtime.node", "cua-cursor-theme.exe" })
            if (!File.Exists(Path.Combine(DirectoryPath, companion))) throw new DesktopException("driver_incomplete", "运行组件不完整，请重新解压便携包。");
        await using var stream = File.OpenRead(Executable);
        byte[] digest = await SHA256.HashDataAsync(stream, cancel);
        if (!Convert.ToHexString(digest).Equals(Lock.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            throw new DesktopException("driver_mismatch", "运行组件版本不匹配，请重新解压便携包。");
    }
}
