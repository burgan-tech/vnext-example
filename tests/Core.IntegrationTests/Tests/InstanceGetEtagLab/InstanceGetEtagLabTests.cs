using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.InstanceGetEtagLab;

/// <summary>
/// instance-get-etag-lab — single-commit hop Phase 5A: the instance data head lives on the instance row
/// (<c>DataMajor/Minor/Patch/Sequence</c>), the single-instance GET answers <c>If-None-Match</c> with 304 from a
/// one-row projection of that row (row security evaluated first), and <c>?version=</c> is resolved in SQL.
/// <list type="bullet">
/// <item>(a) conditional GET: 304 with the held ETag; 200 with a new ETag after a transition and after an updateData.</item>
/// <item>(b) a caller the row rule excludes gets 404 — never 304 — while holding a valid ETag.</item>
/// <item>(c) <c>?version=</c> on the GET and the data function: full, partial (major.minor) and older versions.</item>
/// <item>(d) an updateData whose merge changes nothing writes no data row and leaves the ETag where it was.</item>
/// <item>(e) a GET an extension applies to is always 200, never 304: when only the extension's answer changes (no
/// instance write) the held ETag gets 200 with the fresh answer and a new ETag; while the answer stays, the new ETag
/// still gets 200 with the data and the extension output.</item>
/// </list>
/// </summary>
public class InstanceGetEtagLabTests : WorkflowTestBase
{
    private const string Plain = "ige-plain";
    private const string Secured = "ige-secured";
    private const string Extended = "ige-extended";

    private readonly HttpClient _http;

    public InstanceGetEtagLabTests(VNextTestEnvironment environment) : base(environment)
    {
        _http = new HttpClient { BaseAddress = new Uri(environment.OrchestratorBaseUrl.TrimEnd('/') + "/") };
    }

    // ── (a) ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_ConditionalGet_Is304WithTheHeldETag_And200WithANewETagAfterATransitionAndAfterAnUpdateData()
    {
        var id = await StartAsync(Plain, new { n = 1 });

        var g0 = await GetETagAsync(Plain, id);
        await AssertNotModifiedAsync(Plain, id, g0, "right after the first GET");

        await PatchSyncAsync(Plain, id, "patch-step", new { p = 1 });
        var g1 = await AssertModifiedAsync(Plain, id, g0, "after the patch-step transition");
        await AssertNotModifiedAsync(Plain, id, g1, "with the ETag taken after the transition");

        await PatchSyncAsync(Plain, id, "touch", new { touched = 1 });
        var g2 = await AssertModifiedAsync(Plain, id, g1, "after an updateData that changed the data");
        Assert.NotEqual(g0, g2);
        await AssertNotModifiedAsync(Plain, id, g2, "with the ETag taken after the updateData");
    }

    // ── (b) ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B_ACallerTheRowRuleExcludes_HoldingAValidETag_Gets404_Never304()
    {
        var owner = $"ige-{Guid.NewGuid():N}"[..20];
        var allowed = Reader(owner);
        var (startStatus, startBody, _) = await SendAsync(HttpMethod.Post,
            $"api/v1/{TestDomain.Name}/workflows/{Secured}/instances/start?sync=true",
            new { key = $"ige-{Guid.NewGuid():N}", attributes = new { owner } }, allowed);
        Assert.True((int)startStatus < 300, $"start {Secured} answered {(int)startStatus}: {startBody}");
        var id = JsonDocument.Parse(startBody).RootElement.GetProperty("id").GetString()!;
        var url = $"api/v1/{TestDomain.Name}/workflows/{Secured}/instances/{id}";

        var (status, body, etag) = await SendAsync(HttpMethod.Get, url, null, allowed);
        Assert.True(status == HttpStatusCode.OK && etag is not null, $"owner GET {Secured}/{id} answered {(int)status}, ETag {etag}: {body}");
        (status, body, _) = await SendAsync(HttpMethod.Get, url, null, With(allowed, etag!));
        Assert.True(status == HttpStatusCode.NotModified, $"owner conditional GET answered {(int)status}: {body}");

        // Same role, other owner: the rule filters the instance out → 404 before any 304.
        (status, body, _) = await SendAsync(HttpMethod.Get, url, null, With(Reader("someone-else"), etag!));
        Assert.True(status == HttpStatusCode.NotFound,
            $"excluded reader holding the owner's ETag got {(int)status} for {Secured}/{id} (must be 404, never 304): {body}");

        // No role the rule names: no rule matches → 404 as well.
        var noRole = new Dictionary<string, string> { ["sub"] = owner, ["act_sub"] = owner, ["x-ige-owner"] = owner };
        (status, body, _) = await SendAsync(HttpMethod.Get, url, null, With(noRole, etag!));
        Assert.True(status == HttpStatusCode.NotFound,
            $"caller without the rule's role holding the owner's ETag got {(int)status} for {Secured}/{id}: {body}");
    }

    // ── (c) ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task C_VersionQuery_ReturnsTheRightBody_ForAFullAPartialAndAnOlderVersion()
    {
        // 1.0.0 (start) → 1.0.1 (patch-step, Patch) → 1.1.0 (minor-step, Minor).
        var id = await StartAsync(Plain, new { n = 1 });
        await PatchSyncAsync(Plain, id, "patch-step", new { p = 1 });
        await PatchSyncAsync(Plain, id, "minor-step", new { m = 1 });

        var history = await HistoryAsync(Plain, id);
        Assert.Equal(["1.1.0", "1.0.1", "1.0.0"], history.Select(h => h.Version));
        Assert.Equal([3, 2, 1], history.Select(h => h.Sequence));

        var v100 = """{"n":1}""";
        var v101 = """{"n":1,"p":1}""";
        var v110 = """{"m":1,"n":1,"p":1}""";
        foreach (var (query, expected) in new[]
                 {
                     ("1.0.0", v100), // older, full
                     ("1.0.1", v101), // older, full
                     ("1.0", v101),   // partial major.minor → newest 1.0.x
                     ("1.1.0", v110), // latest, full
                     ("1.1", v110),   // partial → latest
                 })
        {
            var attributes = await PinnedAsync($"api/v1/{TestDomain.Name}/workflows/{Plain}/instances/{id}?version={query}", "attributes");
            Assert.True(Canonical(attributes) == expected, $"GET {Plain}/{id}?version={query} → {attributes}, expected {expected}");
            var data = await PinnedAsync($"api/v1/{TestDomain.Name}/workflows/{Plain}/instances/{id}/functions/data?version={query}", "data");
            Assert.True(Canonical(data) == expected, $"functions/data?version={query} → {data}, expected {expected}");
        }
    }

    // ── (d) ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task D_AnUpdateDataWhoseMergeChangesNothing_WritesNoDataRow_AndKeepsTheETag()
    {
        var id = await StartAsync(Plain, new { n = 1 });
        await PatchSyncAsync(Plain, id, "touch", new { touched = 1 });

        var rows = await HistoryAsync(Plain, id);
        var etag = await GetETagAsync(Plain, id);

        await PatchSyncAsync(Plain, id, "touch", new { touched = 1 }); // same body: the merge changes nothing

        var after = await HistoryAsync(Plain, id);
        Assert.True(after.Count == rows.Count,
            $"a no-op updateData on {Plain}/{id} wrote a data row: {rows.Count} → {after.Count} " +
            $"({string.Join(", ", after.Select(h => $"{h.Version}#{h.Sequence}"))})");
        await AssertNotModifiedAsync(Plain, id, etag, "after a no-op updateData");
    }

    // ── (e) ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// A GET that an extension applies to is never a 304, whatever <c>If-None-Match</c> says: it takes the full path
    /// and runs the extension every time (vnext <c>974ecc0b</c>). MockLab answers <c>ige-extended</c>'s extension a
    /// stable stamp per instance; the test moves it with a MockLab rule, so nothing writes the instance. The held ETag
    /// gets 200 with the fresh stamp and a new ETag. The new ETag, while the stamp stays put, still gets 200 with the
    /// data and the extension output.
    /// </summary>
    [SkippableFact]
    public async Task E_ExtensionRead_IsAlways200_FreshAnswerAndNewETagWhenTheAnswerMoves_StillFull200WhenItDoesNot()
    {
        await IgeStampMock.EnsureSeededAsync();
        var id = await StartAsync(Extended, new { });
        var url = $"api/v1/{TestDomain.Name}/workflows/{Extended}/instances/{id}";
        try
        {
            await IgeStampMock.SetStampAsync(id, "e-1");
            var (s1, b1, g1) = await SendAsync(HttpMethod.Get, url, null, null);
            Assert.True(s1 == HttpStatusCode.OK && g1 is not null, $"GET {Extended}/{id} answered {(int)s1}, ETag {g1}: {b1}");
            Assert.Equal("e-1", Stamp(b1));
            var rows = (await HistoryAsync(Extended, id)).Count;

            await IgeStampMock.SetStampAsync(id, "e-2");
            var (s2, b2, g2) = await SendAsync(HttpMethod.Get, url, null, With(null, g1!));
            Assert.True(s2 == HttpStatusCode.OK,
                $"conditional GET of {Extended}/{id} with {g1} answered {(int)s2} although the extension's answer changed " +
                $"(e-1 → e-2) — the extension output is not in the ETag: {b2}");
            Assert.Equal("e-2", Stamp(b2));
            Assert.True(g2 is not null && g2 != g1, $"the ETag did not move with the extension's answer ({g1} → {g2})");

            var (s3, b3, _) = await SendAsync(HttpMethod.Get, url, null, With(null, g2!));
            Assert.True(s3 == HttpStatusCode.OK,
                $"conditional GET of {Extended}/{id} with the current ETag {g2} answered {(int)s3} — a read an extension " +
                $"applies to must never be a 304: {b3}");
            Assert.Equal("e-2", Stamp(b3));
            using (var document = JsonDocument.Parse(b3))
                Assert.True(document.RootElement.TryGetProperty("attributes", out var attributes) &&
                            attributes.ValueKind == JsonValueKind.Object,
                    $"the 200 with the current ETag carried no instance data (attributes): {b3}");

            Assert.Equal(rows, (await HistoryAsync(Extended, id)).Count); // nothing wrote the instance's data
        }
        finally
        {
            await IgeStampMock.ClearAsync(id);
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static Dictionary<string, string> Reader(string owner) => new()
    {
        ["sub"] = owner, ["act_sub"] = owner, ["role"] = "ige-reader", ["x-ige-owner"] = owner,
    };

    private static Dictionary<string, string> With(IReadOnlyDictionary<string, string>? headers, string etag) =>
        new(headers ?? new Dictionary<string, string>()) { ["If-None-Match"] = etag };

    private async Task PatchSyncAsync(string flow, string id, string transition, object body)
    {
        var (status, text) = await SendRawAsync(HttpMethod.Patch,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/transitions/{transition}?sync=true", body, Headers());
        Assert.True((int)status < 400, $"{transition} on {flow}/{id} refused {(int)status}: {text}");
    }

    private async Task<string> GetETagAsync(string flow, string id)
    {
        var (status, body, etag) = await SendAsync(HttpMethod.Get, $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}", null, null);
        Assert.True(status == HttpStatusCode.OK && etag is not null, $"GET {flow}/{id} answered {(int)status}, ETag {etag}: {body}");
        return etag!;
    }

    private async Task AssertNotModifiedAsync(string flow, string id, string etag, string when)
    {
        var (status, body, _) = await SendAsync(HttpMethod.Get, $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}", null, With(null, etag));
        Assert.True(status == HttpStatusCode.NotModified, $"GET {flow}/{id} with If-None-Match {etag} {when} answered {(int)status}: {body}");
    }

    private async Task<string> AssertModifiedAsync(string flow, string id, string held, string when)
    {
        var (status, body, etag) = await SendAsync(HttpMethod.Get, $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}", null, With(null, held));
        Assert.True(status == HttpStatusCode.OK, $"GET {flow}/{id} with the old ETag {held} {when} answered {(int)status}: {body}");
        Assert.True(etag is not null && etag != held, $"GET {flow}/{id} {when} kept the ETag {held} (got {etag})");
        return etag!;
    }

    private sealed record HistoryItem(string Version, int Sequence);

    /// <summary>data/history items, newest first; fails when an item still carries the removed <c>versionNo</c>.</summary>
    private async Task<List<HistoryItem>> HistoryAsync(string flow, string id)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/data/history?pageSize=100&includeData=false", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"data/history of {flow}/{id} answered {(int)status}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("items").EnumerateArray().Select(item =>
        {
            Assert.False(item.TryGetProperty("versionNo", out _), $"data/history item still serves versionNo: {item.GetRawText()}");
            return new HistoryItem(item.GetProperty("version").GetString()!, item.GetProperty("sequence").GetInt32());
        }).ToList();
    }

    private async Task<string> PinnedAsync(string url, string property)
    {
        var (status, body, _) = await SendAsync(HttpMethod.Get, url, null, null);
        Assert.True(status == HttpStatusCode.OK, $"GET {url} answered {(int)status}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty(property, out var value) ? value.GetRawText() : "<absent>";
    }

    /// <summary>Compact JSON with object keys sorted, so bodies compare independently of key order.</summary>
    private static string Canonical(string json)
    {
        if (json == "<absent>") return json;
        using var document = JsonDocument.Parse(json);
        return Write(document.RootElement);

        static string Write(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => JsonSerializer.Serialize(p.Name) + ":" + Write(p.Value))) + "}",
            JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Write)) + "]",
            _ => e.GetRawText(),
        };
    }

    private static string? Stamp(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("extensions", out var extensions) &&
               extensions.TryGetProperty("igeStampExtension", out var stamp) &&
               stamp.TryGetProperty("stamp", out var value)
            ? value.GetString()
            : null;
    }

    /// <summary>
    /// Raw request with the default caller headers plus <paramref name="headers"/> (which replace same-named ones);
    /// returns the status, the body and the <c>ETag</c> response header.
    /// </summary>
    private async Task<(HttpStatusCode Status, string Body, string? ETag)> SendAsync(
        HttpMethod method, string url, object? body, IReadOnlyDictionary<string, string>? headers)
    {
        var all = Headers();
        if (headers is not null)
            foreach (var (key, value) in headers) all[key] = value;
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        foreach (var (key, value) in all) request.Headers.TryAddWithoutValidation(key, value);

        using var response = await _http.SendAsync(request);
        var etag = response.Headers.ETag?.ToString()
                   ?? (response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), etag);
    }
}
