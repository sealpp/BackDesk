using System.Net;

namespace BackDesk.Runtime;

internal sealed record DuoControlOptions
{
    internal bool EndpointConfigured { get; private init; }
    internal Uri? Endpoint { get; private init; }
    internal string? EndpointError { get; private init; }
    internal string? Token { get; private init; }
    internal string? TokenError { get; private init; }
    internal string TokenSource { get; private init; } = "missing";
    internal bool HasValidToken => Token is not null && TokenError is null;

    internal static DuoControlOptions Load(BackendSelection? selection = null)
    {
        selection ??= BackendSelection.Load();
        var value = selection.DuoEndpoint;
        Uri? endpoint = null;
        string? endpointError = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) ||
                parsed.Scheme is not ("http" or "https") || !IsLoopback(parsed.Host))
                endpointError = "BACKDESK_DUO_ENDPOINT 必须是 loopback HTTP/HTTPS 地址。";
            else endpoint = parsed;
        }

        string? token = null;
        string? tokenError = null;
        var tokenSource = "missing";
        try
        {
            token = Environment.GetEnvironmentVariable("BACKDESK_DUO_TOKEN")?.Trim();
            if (!string.IsNullOrWhiteSpace(token)) tokenSource = "environment";
            var tokenFile = selection.DuoTokenFile;
            if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(tokenFile))
            {
                token = File.ReadAllText(tokenFile).Trim();
                tokenSource = "file";
            }
            if (string.IsNullOrWhiteSpace(token)) tokenError = "Duo 后端需要 BACKDESK_DUO_TOKEN 或 BACKDESK_DUO_TOKEN_FILE。";
            else if (!ValidToken(token)) tokenError = "Duo 控制令牌必须是 64 个十六进制字符。";
        }
        catch (Exception error) { token = null; tokenError = "无法读取 Duo 控制令牌：" + error.Message; }
        return new DuoControlOptions
        {
            EndpointConfigured = !string.IsNullOrWhiteSpace(value), Endpoint = endpoint, EndpointError = endpointError,
            Token = tokenError is null ? token : null, TokenError = tokenError, TokenSource = tokenSource
        };
    }

    internal static bool ValidToken(string token) => token.Length == 64 && token.All(Uri.IsHexDigit);

    internal static bool IsLoopback(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}
