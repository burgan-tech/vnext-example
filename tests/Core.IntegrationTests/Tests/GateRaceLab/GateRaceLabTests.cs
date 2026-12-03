using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.GateRaceLab;

/// <summary>
/// gate-race-lab — the stranded parked-gate race (vnext single-commit hop, PR #1395, fix 32c67b43).
/// <para>
/// State <c>b</c>'s only exit is the automatic <c>go</c> with the rule <c>flag == true</c>; while it is false the
/// instance rests Busy at <c>b</c> ("parked gate") and the next <c>set-flag</c> updateData is what moves it. The race:
/// the flag is committed by a concurrent updateData while the chain is between "load" and "rest at b". Whoever
/// commits LAST must re-evaluate the gate; before the fix neither side did, and the instance stayed Busy at <c>b</c>
/// forever with <c>flag: true</c> in its data and no job left to move it.
/// </para>
/// <list type="bullet">
/// <item><b>Data side</b> (<c>gate-race-data</c>, fix D): <c>to-b</c>'s task answers after 800 ms; <c>set-flag</c> (no
/// task) commits while that hop is in flight. The chain's gate is evaluated on its in-memory data without the flag.</item>
/// <item><b>State side</b> (<c>gate-race-state</c>, fix A — the ContractSigning order): <c>to-b</c>'s task answers after
/// 300 ms; <c>set-flag</c> loads <c>a</c> and runs its own 800 ms task, so it writes the flag after the chain committed
/// <c>b</c> and parked, then evaluates the autos of the state it LOADED.</item>
/// </list>
/// <para>
/// <b>Timing.</b> The order is forced by MockLab delays, not by luck. One offset is deliberate: <c>set-flag</c> is sent
/// a fixed time after the instance is observed Busy at <c>a</c>, because "the hop's task is in flight" has no
/// observable signal — MockLab logs a request only after it has answered (measured 2026-12-03). Each run then checks
/// the order after the fact from MockLab's request log (the <c>to-b</c> call answered after <c>set-flag</c> was sent);
/// a run that missed the window fails as inconclusive instead of passing.
/// </para>
/// </summary>
public class GateRaceLabTests : WorkflowTestBase
{
    private const string DataFlow = "gate-race-data";
    private const string StateFlow = "gate-race-state";

    /// <summary>How long a run waits for <c>done</c> before it declares the instance stranded.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(8);

    private readonly MockLab _mocklab = new();

    public GateRaceLabTests(VNextTestEnvironment environment) : base(environment) { }

    public static TheoryData<int> Runs()
    {
        var runs = new TheoryData<int>();
        var count = int.TryParse(System.Environment.GetEnvironmentVariable("GATE_RACE_RUNS"), out var n) && n > 0 ? n : 10;
        for (var run = 1; run <= count; run++) runs.Add(run);
        return runs;
    }

    /// <summary>
    /// Data side: <c>set-flag</c> (no task) commits while <c>to-b</c>'s 800 ms task is in flight. Expected <c>done</c>;
    /// before the fix the chain parks at <c>b</c> on data without the flag and nobody re-evaluates.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Runs))]
    public async Task DataSide_UpdateDataCommitsWhileTheGateHopIsInFlight_TheGateStillOpens(int run)
    {
        await _mocklab.EnsureSeededAsync();

        var id = await StartWithoutWaitingAsync(DataFlow);
        await WaitBusyAtAAsync(DataFlow, id);
        await Task.Delay(TimeSpan.FromMilliseconds(200)); // deliberate: inside to-b's 800 ms task

        var sentAt = DateTime.UtcNow;
        var (status, body) = await SendRawAsync(HttpMethod.Patch,
            $"api/v1/{TestDomain.Name}/workflows/{DataFlow}/instances/{id}/transitions/set-flag?sync=true",
            new { flag = true }, Headers());
        Assert.True((int)status < 400, $"run {run}: set-flag on {DataFlow}/{id} refused {(int)status}: {body}");

        var outcome = await WaitForDoneAsync(DataFlow, id);
        await AssertRaceWindowHitAsync("/api/gate-race/delay-800/slow", id, sentAt, run,
            "set-flag was sent after to-b's task had already answered — the run did not race the in-flight hop");
        await AssertDoneOrStrandedAsync(DataFlow, id, run, outcome);
    }

    /// <summary>
    /// State side: <c>set-flag</c> loads <c>a</c>; its 800 ms task writes the flag after the chain committed <c>b</c> and
    /// parked (300 ms). Expected <c>done</c>; before the fix the updateData evaluates <c>a</c>'s autos, loses the claim
    /// on <c>a</c> and drops (Instance:100031) — the ContractSigning incident.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Runs))]
    public async Task StateSide_UpdateDataLoadedTheOldState_TheGateOfTheNewStateStillOpens(int run)
    {
        await _mocklab.EnsureSeededAsync();

        var id = await StartWithoutWaitingAsync(StateFlow);
        await WaitBusyAtAAsync(StateFlow, id);
        await Task.Delay(TimeSpan.FromMilliseconds(50)); // deliberate: before to-b's 300 ms task answers

        var sentAt = DateTime.UtcNow;
        var (status, body) = await SendRawAsync(HttpMethod.Patch,
            $"api/v1/{TestDomain.Name}/workflows/{StateFlow}/instances/{id}/transitions/set-flag?sync=true",
            new { }, Headers());
        Assert.True((int)status < 400, $"run {run}: set-flag on {StateFlow}/{id} refused {(int)status}: {body}");

        var outcome = await WaitForDoneAsync(StateFlow, id);
        await AssertRaceWindowHitAsync("/api/gate-race/delay-300/slow", id, sentAt, run,
            "set-flag was sent after to-b's task had already answered — the updateData may have loaded b, not a");
        await AssertDoneOrStrandedAsync(StateFlow, id, run, outcome);
    }

    // ── steps ────────────────────────────────────────────────────────────────

    /// <summary><c>POST …/start?sync=false</c>: the chain runs in a job (a live owner), the call returns at once.</summary>
    private async Task<string> StartWithoutWaitingAsync(string flow)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Post,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/start?sync=false",
            new { key = $"gr-{Guid.NewGuid():N}", attributes = new { } }, Headers());
        Assert.True((int)status < 400, $"start {flow} refused {(int)status}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
    }

    /// <summary>
    /// The start committed and the chain owns the instance: persisted state <c>a</c>, status Busy. Polled every 20 ms
    /// (not the base class's 250 ms): the state-side window is <c>to-b</c>'s 300 ms task, and a coarse poll alone
    /// overshot it in every run (measured 2026-12-03: set-flag sent 7–68 ms after the task answered).
    /// </summary>
    private async Task WaitBusyAtAAsync(string flow, string id)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            var (state, status) = await GetInstanceStateAsync(flow, id);
            Assert.True(state is "a" or "$start" or "", $"{flow}/{id} moved past a before set-flag was sent ({state}/{status})");
            if (state == "a" && status == "B") return;
            await Task.Delay(20);
        }

        Assert.Fail($"{flow}/{id} never showed Busy at a within 5 s");
    }

    /// <summary>Polls the persisted state for Completed, up to <see cref="Settle"/>; returns what it last saw.</summary>
    private async Task<(string State, string Status)> WaitForDoneAsync(string flow, string id)
    {
        var clock = Stopwatch.StartNew();
        (string State, string Status) current = ("", "");
        while (clock.Elapsed < Settle)
        {
            current = await GetInstanceStateAsync(flow, id);
            if (current.Status == "C") break;
            await Task.Delay(200);
        }

        return current;
    }

    /// <summary>
    /// <c>done</c> with the flag and exactly one <c>go</c> / one <c>to-b</c> record. Otherwise fails naming the stranded
    /// instance: state, status, whether the gate's data is there, and that nothing is scheduled or correlated that could
    /// still move it.
    /// </summary>
    private async Task AssertDoneOrStrandedAsync(string flow, string id, int run, (string State, string Status) current)
    {
        var attributes = await GetAttributesAsync(flow, id);
        var flag = attributes.TryGetProperty("flag", out var f) && f.ValueKind == JsonValueKind.True;

        if (current.Status != "C")
        {
            var (_, stateBody) = await SendRawAsync(HttpMethod.Get,
                $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/functions/state", headers: Headers());
            using var stateDoc = JsonDocument.Parse(stateBody);
            var scheduled = stateDoc.RootElement.TryGetProperty("transitions", out var t) ? t.GetArrayLength() : -1;
            var correlations = stateDoc.RootElement.TryGetProperty("activeCorrelations", out var c) ? c.GetArrayLength() : -1;
            Assert.Fail(
                $"run {run}: STRANDED {flow}/{id} — after {Settle.TotalSeconds:0}s the instance is {current.Status} at " +
                $"'{current.State}' with flag={(flag ? "true" : "absent")} (the gate 'go' would be true), " +
                $"{scheduled} scheduled/available transition(s) and {correlations} active correlation(s) on the state " +
                "function: nothing is left to re-evaluate the parked gate. Data: " + attributes.GetRawText());
        }

        Assert.Equal("done", current.State);
        Assert.True(flag, $"run {run}: {flow}/{id} completed without flag=true: {attributes.GetRawText()}");

        var history = await HistoryAsync(flow, id);
        Assert.Equal(1, history.Count(h => h == "go"));
        Assert.Equal(1, history.Count(h => h == "to-b"));
    }

    /// <summary>
    /// The race happened: MockLab answered <paramref name="route"/> for this instance once, AFTER <c>set-flag</c> was sent
    /// (its log timestamp is the answer time). Otherwise the run is inconclusive, not a pass.
    /// </summary>
    private async Task AssertRaceWindowHitAsync(string route, string id, DateTime sentAt, int run, string because)
    {
        var answered = await _mocklab.AnsweredAtForInstanceAsync(route, id);
        Skip.If(answered is null, $"MockLab request log is not readable at {_mocklab.BaseUrl}/_admin/logs");
        Assert.True(answered!.Count == 1, $"run {run}: expected one {route} call for {id}, MockLab logged {answered.Count}");
        Assert.True(answered[0] > sentAt,
            $"run {run}: INCONCLUSIVE for {id} — {because} (answered {answered[0]:HH:mm:ss.fff}, set-flag sent {sentAt:HH:mm:ss.fff} UTC)");
    }

    private async Task<List<string>> HistoryAsync(string flow, string id)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/transitions", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"transition history answered {(int)status}: {raw}");
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.GetProperty("transitions").EnumerateArray()
            .Select(t => t.GetProperty("transitionId").GetString() ?? "").ToList();
    }

    /// <summary>MockLab admin: seeds the gate-race collection into a running MockLab and reads its request log.</summary>
    private sealed class MockLab
    {
        private static readonly string[] Routes =
            ["api/gate-race/delay-800/slow", "api/gate-race/delay-300/slow", "api/gate-race/flag-800/flag"];

        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static bool _seeded;

        private readonly HttpClient _http;

        public MockLab()
        {
            BaseUrl = System.Environment.GetEnvironmentVariable("MOCKLAB_BASE_URL")?.Trim().TrimEnd('/') is { Length: > 0 } url
                ? url
                : "http://localhost:3001";
            _http = new HttpClient { BaseAddress = new Uri(BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
        }

        public string BaseUrl { get; }

        /// <summary>
        /// A running MockLab never re-imports a collection, so the three routes are imported through the admin API
        /// (<c>_admin/collections/import</c>, the committed seed file) when any is missing. Skips when MockLab is down.
        /// </summary>
        public async Task EnsureSeededAsync()
        {
            await Gate.WaitAsync();
            try
            {
                if (_seeded) return;
                JsonElement mocks;
                try
                {
                    mocks = await _http.GetFromJsonAsync<JsonElement>("_admin/mocks");
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    throw new SkipException($"MockLab is not reachable at {BaseUrl} — start it with `docker compose up -d`");
                }

                var present = mocks.EnumerateArray().Select(m => m.GetProperty("route").GetString()).ToHashSet();
                if (!Routes.All(present.Contains))
                {
                    var seed = Path.Combine(RepoRoot(), "etc", "docker", "config", "seed", "gate-race-collection.json");
                    using var response = await _http.PostAsync("_admin/collections/import",
                        new StringContent(await File.ReadAllTextAsync(seed), System.Text.Encoding.UTF8, "application/json"));
                    Assert.True(response.IsSuccessStatusCode,
                        $"MockLab refused the gate-race collection import {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
                }

                _seeded = true;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>
        /// Answer times (UTC) of the calls MockLab logged on <paramref name="route"/> for one instance, identified by the
        /// <c>baggage: workflow.instance.id = {id}</c> header the runtime puts on every task call. Null when unreadable.
        /// </summary>
        public async Task<List<DateTime>?> AnsweredAtForInstanceAsync(string route, string instanceId)
        {
            using var response = await _http.GetAsync($"_admin/logs?route={Uri.EscapeDataString(route)}&pageSize=200");
            if (!response.IsSuccessStatusCode) return null;
            var page = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (!page.TryGetProperty("data", out var rows)) return null;

            var marker = $"workflow.instance.id = {instanceId}";
            return rows.EnumerateArray()
                .Where(row => row.GetProperty("requestHeaders").GetString()?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true)
                .Select(row => DateTime.SpecifyKind(
                    DateTime.Parse(row.GetProperty("timestamp").GetString()!, CultureInfo.InvariantCulture), DateTimeKind.Utc))
                .ToList();
        }

        private static string RepoRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "vnext.config.json")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("vnext.config.json not found");
        }
    }
}
