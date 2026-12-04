using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Core.IntegrationTests.Tests.SubProcessHopLab;

/// <summary>
/// Minimal OpenObserve SQL search over REST, for the signals S1 pins that have no API surface: the
/// <c>SubFlow.Completion</c> span's <c>vnext.subflow.result</c> tag (trace stream) and the 40142 / 40144 lines
/// (log stream). Same environment variables and local-dev defaults as DbCostLab's
/// <c>OpenObserveDbSpanCounter</c>. An unreachable OpenObserve or rejected credentials raise
/// <see cref="SkipException"/>.
/// </summary>
internal sealed class OpenObserveProbe : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public OpenObserveProbe()
    {
        _baseUrl = $"{Env("OPENOBSERVE_URL", "http://localhost:5080").TrimEnd('/')}/api/{Env("OPENOBSERVE_ORG", "default")}";
        Stream = Env("OPENOBSERVE_STREAM", "vnext");
        // Defaults are the root login of vnext's etc/docker/docker-compose.yml (local dev stack only).
        var user = Env("OPENOBSERVE_USER", "root@example.com");
        var password = Env("OPENOBSERVE_PASSWORD", "Complexpass#@123");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
    }

    public string Stream { get; }

    /// <summary>Runs <paramref name="sql"/> on the <paramref name="type"/> (<c>traces</c> or <c>logs</c>) search.</summary>
    public async Task<List<JsonElement>> QueryAsync(string type, string sql, DateTimeOffset start, DateTimeOffset end)
    {
        var payload = JsonSerializer.Serialize(new
        {
            query = new { sql, start_time = Micros(start), end_time = Micros(end), from = 0, size = 200 }
        });
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync($"{_baseUrl}/_search?type={type}",
                new StringContent(payload, Encoding.UTF8, "application/json"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SkipException($"OpenObserve unreachable at {_baseUrl} ({ex.GetType().Name}: {ex.Message})");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new SkipException($"OpenObserve rejected the credentials ({(int)response.StatusCode}) — set OPENOBSERVE_USER / OPENOBSERVE_PASSWORD");
            if (!response.IsSuccessStatusCode)
                throw new SkipException($"OpenObserve {type} search failed {(int)response.StatusCode}: {body}\nSQL: {sql}");

            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("hits", out var hits)
                ? hits.EnumerateArray().Select(h => h.Clone()).ToList()
                : [];
        }
    }

    public static string Quote(string value) => $"'{value.Replace("'", "''")}'";

    private static long Micros(DateTimeOffset at) => at.ToUnixTimeMilliseconds() * 1000;

    private static string Env(string name, string fallback) =>
        System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public void Dispose() => _http.Dispose();
}
