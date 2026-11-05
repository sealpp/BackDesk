using System.Text.Json.Nodes;

namespace BackDesk.Runtime;

internal static class CaptureReadiness
{
    internal static async Task WaitAsync(Func<CancellationToken, Task<JsonObject>> observe,
        TimeSpan timeout, TimeSpan interval, CancellationToken cancel, Action<int, string?>? report = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        int attempt = 0;
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var response = await observe(deadline.Token).WaitAsync(deadline.Token);
                attempt++;
                if (response["error"] is not null)
                    throw new DesktopException("capture_protocol_error", "画面检查未能完成，可查看诊断。");
                var result = response["result"] as JsonObject;
                bool failed = result?["isError"] is JsonValue error && error.TryGetValue<bool>(out bool yes) && yes;
                var content = result?["content"] as JsonArray;
                bool image = content?.Any(c => c?["type"]?.GetValue<string>() == "image"
                    && c?["data"] is JsonValue data && data.TryGetValue<string>(out var encoded) && !string.IsNullOrEmpty(encoded)) == true;
                if (!failed && image) { report?.Invoke(attempt, null); return; }
                string detail = string.Join(" ", content?.OfType<JsonObject>()
                    .Where(c => c["type"]?.GetValue<string>() == "text")
                    .Select(c => c["text"]?.GetValue<string>() ?? "") ?? []);
                detail = detail.Replace('\r', ' ').Replace('\n', ' ');
                if (detail.Length > 1000) detail = detail[..1000];
                report?.Invoke(attempt, detail.Length == 0 ? "Cua has not returned a desktop image yet." : detail);
                await Task.Delay(interval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new DesktopException("capture_timeout", "桌面已登录，画面准备超时，可重试。");
        }
    }
}
