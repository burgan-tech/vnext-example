using System.Net;
using System.Text;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.JsonPatchLab;

/// <summary>
/// The json-patch-lab harness (vnext#1233): seeded instances, a verbatim PATCH with any media type, the "refused and
/// nothing changed" assertion and the transition-history reads every class of the lab shares.
/// </summary>
public abstract class JsonPatchLabTestBase : WorkflowTestBase
{
    protected const string Plain = "jpl-plain";
    protected const string Scoped = "jpl-scoped";
    protected const string Merge = "jpl-merge";
    protected const string Secure = "jpl-secure";
    protected const string Validated = "jpl-validated";
    protected const string Protected = "jpl-protected";
    protected const string ScopedValidated = "jpl-scoped-validated";
    protected const string SecureValidated = "jpl-secure-validated";
    protected const string Update = "jpl-update";
    protected const string Auditor = "morph-idm.auditor";

    protected const string Malformed = "Instance:100059";
    protected const string Conflict = "Instance:100060";
    protected const string NotAddressable = "Instance:100061";
    protected const string MediaNotSupported = "Instance:100062";
    protected const string PatchDisabled = "Instance:100063";
    protected const string BodyRequired = "Instance:100064";
    protected const string NotAnObject = "Instance:100058";
    protected const string ReservedValue = "Instance:100041";

    protected const string PatchMedia = "application/json-patch+json";

    private static readonly HttpClient Http = new();
    private readonly Uri _baseAddress;

    protected JsonPatchLabTestBase(VNextTestEnvironment environment) : base(environment)
    {
        _baseAddress = new Uri(environment.OrchestratorBaseUrl.TrimEnd('/') + "/");
    }

    // ── seeds ─────────────────────────────────────────────────────────────────

    private static object Seed(string tag) => new
    {
        caseRef = $"JPL-{tag}-{Guid.NewGuid():N}",
        documents = new[] { new { title = "a" }, new { title = "b" }, new { title = "c" } },
        profile = new { city = "Istanbul", nickname = "x" }
    };

    private static object SecureSeed(string tag) => new
    {
        caseRef = $"JPL-{tag}-{Guid.NewGuid():N}",
        documents = new[] { new { title = "a" } },
        audit = "audit-original",
        customer = new { name = "Ayse", pan = "5500000000000004" }
    };

    private static object ProtectedSeed(string tag) => new
    {
        caseRef = $"JPL-{tag}-{Guid.NewGuid():N}",
        contact = new { email = "old@mail.test", taxId = "11111111111", city = "Istanbul" },
        customer = new { firstName = "Ada", lastName = "Lovelace" }
    };

    private static object SeedFor(string workflow, string tag) => workflow switch
    {
        Secure or SecureValidated => SecureSeed(tag),
        Protected => ProtectedSeed(tag),
        _ => Seed(tag)
    };

    /// <summary>Starts a seeded instance, waits for <c>ready</c> and returns it with its data as the caller reads it.</summary>
    protected async Task<(string Id, string Before)> StartSeededAsync(string workflow, string tag, string? roles = null)
    {
        var id = await StartAsync(workflow, SeedFor(workflow, tag), roles);
        await WaitForInstanceStateAsync(workflow, id, "ready", roles);
        return (id, (await GetAttributesAsync(workflow, id, roles)).GetRawText());
    }

    // ── requests ──────────────────────────────────────────────────────────────

    /// <summary>Sends <paramref name="json"/> verbatim to a transition with the given media type.</summary>
    protected async Task<(HttpStatusCode Status, string Body)> SendAsync(
        string workflow, string id, string transition, string json, bool sync = true, string mediaType = "application/json",
        string? roles = null, IDictionary<string, string>? extraHeaders = null)
    {
        var url = new Uri(_baseAddress,
            $"api/v1/core/workflows/{workflow}/instances/{id}/transitions/{transition}?sync={(sync ? "true" : "false")}");
        using var request = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(json, Encoding.UTF8, mediaType)
        };
        foreach (var (key, value) in Headers(roles)) request.Headers.TryAddWithoutValidation(key, value);
        if (extraHeaders is not null)
        {
            foreach (var (key, value) in extraHeaders) request.Headers.TryAddWithoutValidation(key, value);
        }

        using var response = await Http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    protected Task<(HttpStatusCode Status, string Body)> PatchAsync(
        string workflow, string id, string ops, bool sync = true, string? roles = null) =>
        SendAsync(workflow, id, Update, ops, sync, roles: roles);

    /// <summary><c>POST …/retry?sync=true</c> with <paramref name="body"/> serialized as JSON.</summary>
    protected Task<(HttpStatusCode Status, string Body)> RetryAsync(string workflow, string id, object body) =>
        SendRawAsync(HttpMethod.Post, $"api/v1/core/workflows/{workflow}/instances/{id}/retry?sync=true", body, Headers());

    /// <summary>The instance read (<c>GET …/instances/{id}</c>) as JSON.</summary>
    protected async Task<JsonElement> GetInstanceJsonAsync(string workflow, string id, string? roles = null)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{id}", headers: Headers(roles));
        Assert.True(status == HttpStatusCode.OK, $"GET instance answered {(int)status}: {Trim(body)}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    // ── assertions ────────────────────────────────────────────────────────────

    /// <summary>The request was refused with <paramref name="expected"/> / <paramref name="code"/> and changed nothing.</summary>
    protected async Task AssertRefusedUnchangedAsync(
        string workflow, string id, string before, (HttpStatusCode Status, string Body) response,
        HttpStatusCode expected, string code, string? roles = null)
    {
        var after = (await GetAttributesAsync(workflow, id, roles)).GetRawText();
        var (state, status) = await GetInstanceStateAsync(workflow, id, roles);
        var observed = $"HTTP {(int)response.Status} {Trim(response.Body)} → {state}/{status}, data {Trim(after)}";

        Assert.True(response.Status == expected, $"expected {(int)expected}. {observed}");
        Assert.Contains(code, response.Body);
        Assert.True(after == before, $"the data changed (before {Trim(before)}). {observed}");
        Assert.True(status != "F", $"the instance faulted. {observed}");
        Assert.Equal("ready", state);
    }

    protected static void AssertOk((HttpStatusCode Status, string Body) response, string what) =>
        Assert.True(response.Status == HttpStatusCode.OK, $"{what}: expected 200, got {(int)response.Status} {Trim(response.Body)}");

    protected static string[] Titles(JsonElement data) =>
        data.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("title").GetString()!).ToArray();

    protected static string Trim(string text) => text.Length > 400 ? text[..400] + "…" : text;

    // ── transition history ────────────────────────────────────────────────────

    protected async Task<List<JsonElement>> RecordsAsync(string workflow, string id, string? roles = null)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{id}/transitions", headers: Headers(roles));
        Assert.True(status == HttpStatusCode.OK, $"transition history answered {(int)status}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("transitions").EnumerateArray()
            .Select(r => r.Clone()).ToList();
    }

    protected static List<JsonElement> UpdateRecords(IEnumerable<JsonElement> records) =>
        records.Where(r => r.GetProperty("transitionId").GetString() == Update).ToList();

    protected static bool IsFinished(JsonElement record) =>
        record.TryGetProperty("finishedAt", out var finished) && finished.ValueKind != JsonValueKind.Null;

    /// <summary>A record closed without a target state: the hop did not complete (a skipped JSON Patch apply).</summary>
    protected static bool HasNoTargetState(JsonElement record) =>
        !record.TryGetProperty("toState", out var to) || to.ValueKind == JsonValueKind.Null;
}
