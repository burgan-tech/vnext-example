using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Core.IntegrationTests.Tests.InstanceGetEtagLab;

/// <summary>
/// The MockLab route behind <c>ige-stamp-extension</c> (<c>GET api/instance-get-etag/stamp?instance={id}</c>). It
/// answers a stable stamp per instance (<c>seed-{id}</c>); <see cref="SetStampAsync"/> moves one instance's answer
/// with a <c>query.instance</c> rule written through the MockLab admin API, so an extension's output can change while
/// the instance itself is never written. Shared by <c>InstanceGetEtagLabTests</c> (E) and DbCostLab
/// (<c>get-instance-200-extended</c>).
/// </summary>
internal static class IgeStampMock
{
    private const string Route = "api/instance-get-etag/stamp";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _seeded;

    private static string BaseUrl =>
        System.Environment.GetEnvironmentVariable("MOCKLAB_BASE_URL")?.Trim().TrimEnd('/') is { Length: > 0 } url
            ? url
            : "http://localhost:3001";

    private static HttpClient Client() => new() { BaseAddress = new Uri(BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// Imports <c>instance-get-etag-collection.json</c> when the route is missing, and brings an existing mock to the
    /// committed seed's answer (an older import answered a new guid per call). Skips the test when MockLab is down.
    /// </summary>
    public static async Task EnsureSeededAsync()
    {
        using var http = Client();
        await Gate.WaitAsync();
        try
        {
            if (_seeded) return;
            var seed = JsonNode.Parse(await File.ReadAllTextAsync(SeedPath()))!;
            var seedBody = seed["mocks"]![0]!["responseBody"]!.GetValue<string>();

            var mock = await FindAsync(http);
            if (mock is null)
            {
                using var response = await http.PostAsync("_admin/collections/import",
                    new StringContent(seed.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
                Assert.True(response.IsSuccessStatusCode,
                    $"MockLab refused the instance-get-etag collection import {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
            else if (mock["responseBody"]?.GetValue<string>() != seedBody)
            {
                mock["responseBody"] = seedBody;
                mock["description"] = seed["mocks"]![0]!["description"]!.GetValue<string>();
                mock["rules"] = new JsonArray();
                await PutAsync(http, mock);
            }

            _seeded = true;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>From now on the route answers <paramref name="stamp"/> for <paramref name="instanceId"/>.</summary>
    public static Task SetStampAsync(string instanceId, string stamp) => EditRulesAsync(instanceId, stamp);

    /// <summary>Removes the instance's rule; the route answers <c>seed-{id}</c> again.</summary>
    public static Task ClearAsync(string instanceId) => EditRulesAsync(instanceId, null);

    private static async Task EditRulesAsync(string instanceId, string? stamp)
    {
        using var http = Client();
        await Gate.WaitAsync();
        try
        {
            var mock = await FindAsync(http) ?? throw new InvalidOperationException($"MockLab has no {Route} mock — EnsureSeededAsync first");
            var rules = new JsonArray();
            foreach (var rule in mock["rules"]?.AsArray() ?? new JsonArray())
                if (rule?["conditionValue"]?.GetValue<string>() != instanceId)
                    rules.Add(rule!.DeepClone());
            if (stamp is not null)
                rules.Add(new JsonObject
                {
                    ["conditionField"] = "query.instance",
                    ["conditionOperator"] = "equals",
                    ["conditionValue"] = instanceId,
                    ["statusCode"] = 200,
                    ["responseBody"] = JsonSerializer.Serialize(new { data = new { stamp } }),
                    ["contentType"] = "application/json",
                    ["priority"] = 0,
                    ["responseHeaders"] = new JsonArray(),
                });
            mock["rules"] = rules;
            await PutAsync(http, mock);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<JsonObject?> FindAsync(HttpClient http)
    {
        JsonArray mocks;
        try
        {
            mocks = (await http.GetFromJsonAsync<JsonArray>("_admin/mocks"))!;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SkipException($"MockLab is not reachable at {BaseUrl} — start it with `docker compose up -d`");
        }

        return mocks.OfType<JsonObject>().FirstOrDefault(m => m["route"]?.GetValue<string>() == Route)?.DeepClone().AsObject();
    }

    private static async Task PutAsync(HttpClient http, JsonObject mock)
    {
        using var response = await http.PutAsync($"_admin/mocks/{mock["id"]}",
            new StringContent(mock.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        Assert.True(response.IsSuccessStatusCode,
            $"MockLab refused the {Route} update {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static string SeedPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "vnext.config.json")))
            directory = directory.Parent;
        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("vnext.config.json not found"),
            "etc", "docker", "config", "seed", "instance-get-etag-collection.json");
    }
}
