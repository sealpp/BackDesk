using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BackDesk.Runtime;

internal sealed record CoreBackendDiagnostic
{
    public string Backend { get; init; } = "child";
    public string BackendSource { get; init; } = "default";
    public string? BackendConfigurationError { get; init; }
    public bool EndpointConfigured { get; init; }
    public string? Endpoint { get; init; }
    public string? EndpointError { get; init; }
    public string TokenSource { get; init; } = "missing";
    public string? TokenError { get; init; }
    public bool ProbeAttempted { get; init; }
    public bool? ControlReachable { get; init; }
    public bool? ControlAuthenticated { get; init; }
    public int? ControlStatus { get; init; }
    public int? AgentCount { get; init; }
    public string? ControlError { get; init; }
}

internal static class CoreBackendDiagnostics
{
    internal static async Task<CoreBackendDiagnostic> InspectAsync(CancellationToken cancel)
    {
        var selection = BackendSelection.Load();
        var options = CoreControlOptions.Load(selection);
        var result = new CoreBackendDiagnostic
        {
            Backend = selection.Backend,
            BackendSource = selection.Source,
            BackendConfigurationError = selection.ConfigurationError,
            EndpointConfigured = options.EndpointConfigured,
            Endpoint = options.Endpoint?.ToString(),
            EndpointError = options.EndpointError,
            TokenSource = options.TokenSource,
            TokenError = selection.CoreSelected && options.EndpointConfigured ? options.TokenError : null
        };
        if (!selection.CoreSelected || options.Endpoint is null || !options.HasValidToken) return result;

        using var client = new HttpClient { BaseAddress = options.Endpoint, Timeout = TimeSpan.FromSeconds(3) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        try
        {
            using var response = await client.GetAsync("api/agents", cancel).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            int? agents = null;
            string? error = null;
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
                    if (document.RootElement.ValueKind == JsonValueKind.Array) agents = document.RootElement.GetArrayLength();
                    else error = "invalid_response";
                }
                catch (JsonException) { error = "invalid_response"; }
            }
            else if (response.StatusCode == HttpStatusCode.Unauthorized) error = "unauthorized";
            else error = "http_" + status;
            return result with
            {
                ProbeAttempted = true,
                ControlReachable = true,
                ControlAuthenticated = response.IsSuccessStatusCode,
                ControlStatus = status,
                AgentCount = agents,
                ControlError = error
            };
        }
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            return result with
            {
                ProbeAttempted = true,
                ControlReachable = false,
                ControlError = error.GetType().Name
            };
        }
    }
}
