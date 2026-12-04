using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.SubProcessHopLab;

/// <summary>
/// subprocess-hop-lab — single-commit hop Phase 4 / 5B: the SubProcess correlation is written by the hop's flush
/// (no mid-hop save). A same-process child that ends inside its own start has its terminal stored on the parent's
/// running hop, and the flush writes the correlation already closed (Phase 5B). A terminal event that finds no
/// correlation (a discarded hop) is redelivered while a short-TTL pending record lives.
/// <para>
/// Everything is asserted through the public API: the parent's state function lists the FULL correlation set
/// (<c>correlations</c>: active and completed, with <c>subFlowInstanceId</c>, <c>subFlowType</c>,
/// <c>isCompleted</c>, <c>terminalOutcome</c>), the children are found by the <c>parentId</c> attribute they carry,
/// and incidents / retry use their own endpoints. The pending record (Redis) and the redelivery log lines
/// (40142 <c>SubItemCorrelationPending</c>, <c>SubFlowCorrelationNotFound</c>) have no API surface; S1 reads the
/// running-hop span tag and the 40142 / 40144 lines from OpenObserve, the README says where to look for the rest.
/// </para>
/// <para>
/// S4 is slow by design (see the README): it holds the faulted parent through the first redelivery window.
/// </para>
/// </summary>
public class SubProcessHopLabTests : WorkflowTestBase
{
    private const string EarlyParent = "sp-early-parent";
    private const string EarlyChild = "sp-early-child";
    private const string DiscardParent = "sp-discard";
    private const string DiscardChild = "sp-discard-child";

    /// <summary>
    /// S1: how long the trace and log signals may take to land in OpenObserve (the collector batches). The Inbox
    /// backup that finds the correlation settled runs milliseconds after the parent's commit.
    /// </summary>
    private static readonly TimeSpan SignalWait = TimeSpan.FromSeconds(45);

    /// <summary>
    /// S4: how long the faulted parent is watched after its child completed — long enough to cover the child's
    /// first redelivery (≈60 s). <c>SP_HOP_HOLD_SECONDS</c> overrides it.
    /// </summary>
    private static readonly TimeSpan FaultedHold = TimeSpan.FromSeconds(
        int.TryParse(System.Environment.GetEnvironmentVariable("SP_HOP_HOLD_SECONDS"), out var s) && s >= 0 ? s : 75);

    public SubProcessHopLabTests(VNextTestEnvironment environment) : base(environment) { }

    /// <summary>
    /// S1 — the child finishes inside its own start, while the parent's hop that started it is still running.
    /// Since vnext Phase 5B (<c>3aa98f34</c>) the child's terminal is stored on that running hop, and the parent's
    /// commit writes the P correlation already closed with the child's outcome. So the correlation is closed on the
    /// first read after <c>PATCH go?sync=true</c> returns: no poll, no Inbox redelivery (≈60 s). OpenObserve must
    /// show one <c>SubFlow.Completion</c> span tagged <c>vnext.subflow.result = stored_in_running_hop</c> for the
    /// child, one 40144 line (<c>… closed in the running hop</c>), no 40142 line (<c>… is not committed yet</c>),
    /// and the Inbox backup of the same terminal finding it settled (<c>correlation_already_settled_prelock</c>).
    /// <para>
    /// Phase 4 closed it through the 40142 path: pending record, then redelivery. That usually also closed it within
    /// the request's second, so the API part alone does not tell the two runtimes apart; the trace and log part does.
    /// The API part is asserted first; the trace and log part skips the test when OpenObserve is not reachable.
    /// </para>
    /// </summary>
    [SkippableFact]
    public async Task S1_ChildFinishesInsideTheParentsHop_ThePCorrelationIsWrittenClosedByTheParentsCommit()
    {
        var parentId = await StartAsync(EarlyParent, new { });
        var window = DateTimeOffset.UtcNow.AddSeconds(-2);
        await PatchSyncAsync(EarlyParent, parentId, "go");

        // Closed on the first read after the request returned: no waiting for the Inbox backup.
        var correlation = Assert.Single(await CorrelationsAsync(EarlyParent, parentId));

        var (state, status) = await GetInstanceStateAsync(EarlyParent, parentId);
        Assert.True(state == "sp-b" && status == "A",
            $"{EarlyParent}/{parentId} did not rest Active at sp-b after go: {state}/{status} — " +
            await DescribeAsync(EarlyParent, parentId));

        var attributes = await GetAttributesAsync(EarlyParent, parentId);
        Assert.True(attributes.TryGetProperty("childId", out var childElement) && childElement.ValueKind == JsonValueKind.String,
            $"{EarlyParent}/{parentId} recorded no childId: {attributes.GetRawText()}");
        var childId = childElement.GetString()!;

        // The child really did finish inside its own start (that is what makes it "early").
        var (childState, childStatus) = await GetInstanceStateAsync(EarlyChild, childId);
        Assert.True(childState == "c-done" && childStatus == "C",
            $"child {EarlyChild}/{childId} is {childState}/{childStatus}, expected c-done/C");

        Assert.Equal(childId, correlation.GetProperty("subFlowInstanceId").GetString());
        Assert.Equal("P", correlation.GetProperty("subFlowType").GetString());
        Assert.True(correlation.GetProperty("isCompleted").GetBoolean(),
            $"OPEN CORRELATION AFTER THE HOP: parent {EarlyParent}/{parentId}, child {EarlyChild}/{childId} (Completed) — " +
            $"the parent's commit did not write the P correlation closed: {correlation.GetRawText()}");
        Assert.True(correlation.TryGetProperty("terminalOutcome", out var outcome) &&
                    string.Equals(outcome.GetString(), "completed", StringComparison.OrdinalIgnoreCase),
            $"parent {EarlyParent}/{parentId}: correlation closed without terminalOutcome completed: {correlation.GetRawText()}");

        // Closing the correlation does not move the parent: sp-b has only a manual exit.
        (state, status) = await GetInstanceStateAsync(EarlyParent, parentId);
        Assert.True(state == "sp-b" && status == "A", $"{EarlyParent}/{parentId} moved to {state}/{status}");

        await AssertStoredInTheRunningHopAsync(parentId, childId, window);
    }

    /// <summary>
    /// S1's trace and log signals. Waits (bounded) until the running-hop span, the 40144 line and the Inbox
    /// backup's settled span have all landed, then checks the counts once more.
    /// </summary>
    private static async Task AssertStoredInTheRunningHopAsync(string parentId, string childId, DateTimeOffset start)
    {
        using var probe = new OpenObserveProbe();
        var child = OpenObserveProbe.Quote(childId);
        var completionSql =
            $"SELECT vnext_subflow_result AS r, count(*) AS c FROM \"{probe.Stream}\" " +
            $"WHERE vnext_subflow_instance_id = {child} AND operation_name LIKE 'SubFlow.Completion%' GROUP BY vnext_subflow_result";
        string LogSql(string text) =>
            $"SELECT count(*) AS c FROM \"{probe.Stream}\" WHERE subinstanceid = {child} AND str_match(body, '{text}')";

        var clock = Stopwatch.StartNew();
        Dictionary<string, long> results;
        long closedInHop, notCommitted;
        while (true)
        {
            var end = DateTimeOffset.UtcNow.AddSeconds(5);
            results = (await probe.QueryAsync("traces", completionSql, start, end))
                .ToDictionary(h => h.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "",
                              h => h.GetProperty("c").GetInt64());
            closedInHop = Count(await probe.QueryAsync("logs", LogSql("closed in the running hop"), start, end));
            notCommitted = Count(await probe.QueryAsync("logs", LogSql("is not committed yet"), start, end));

            if (results.ContainsKey("stored_in_running_hop") && results.ContainsKey("correlation_already_settled_prelock") &&
                closedInHop > 0)
                break;
            if (clock.Elapsed > SignalWait)
            {
                if (results.Count == 0 && closedInHop == 0 && notCommitted == 0)
                    throw new SkipException(
                        $"OpenObserve has no span or log for child {childId} after {SignalWait.TotalSeconds:0}s — the runtime " +
                        "is not exporting to it; the API part of S1 passed, the trace/log part was not checked");
                break;
            }
            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        var seen = $"parent {EarlyParent}/{parentId}, child {EarlyChild}/{childId}: SubFlow.Completion results " +
                   $"[{string.Join(", ", results.Select(kv => $"{kv.Key}={kv.Value}"))}], 40144 lines {closedInHop}, 40142 lines {notCommitted}";
        Assert.True(notCommitted == 0, $"THE CHILD'S TERMINAL TOOK THE 40142 PATH (not committed yet, redelivered): {seen}");
        Assert.True(results.GetValueOrDefault("stored_in_running_hop") == 1,
            $"expected exactly one SubFlow.Completion with vnext.subflow.result = stored_in_running_hop: {seen}");
        Assert.True(closedInHop == 1, $"expected exactly one 40144 line (SubProcess correlation … closed in the running hop): {seen}");
        Assert.True(results.ContainsKey("correlation_already_settled_prelock"),
            $"the Inbox backup of the terminal did not find the correlation settled (correlation_already_settled_prelock): {seen}");
    }

    private static long Count(List<JsonElement> hits) => hits.Count > 0 ? hits[0].GetProperty("c").GetInt64() : 0;

    /// <summary>
    /// S4 — a discarded hop leaves no SubProcess correlation. <c>go</c> runs the SubProcess task (order 1, the child
    /// finishes at once) and then a task that fails unhandled (order 2). The hop is discarded: the parent faults at
    /// <c>sd-a</c> with one incident and NO correlation, while the child — started outside the parent's transaction —
    /// exists and is Completed. Its terminal event finds no correlation; it is redelivered while the pending record
    /// lives and then dropped, and none of that may touch the parent (held through the first redelivery). A retry
    /// re-runs the whole hop: a second child is started and the order-2 task faults the hop again.
    /// Before Phase 4 the correlation was saved mid-hop, so the faulted parent kept a P row (and a second one after
    /// the retry).
    /// </summary>
    [SkippableFact]
    [Trait("Speed", "slow")]
    public async Task S4_ADiscardedHop_LeavesNoSubProcessCorrelation_AndRetryStartsASecondChild()
    {
        var parentId = await StartAsync(DiscardParent, new { });
        await SendRawAsync(HttpMethod.Patch,
            $"api/v1/{TestDomain.Name}/workflows/{DiscardParent}/instances/{parentId}/transitions/go?sync=true",
            new { }, Headers());
        await WaitUntilFaultedAtSourceAsync(parentId);

        var incident = Assert.Single(await IncidentsAsync(parentId));
        Assert.Equal("go", Text(incident, "transition"));
        Assert.Equal("sp-fail", Text(incident, "task"));

        await AssertNoCorrelationAsync(parentId, "after the faulted hop");

        var child = Assert.Single(await ChildrenAsync(parentId));
        var (childState, childStatus) = await GetInstanceStateAsync(DiscardChild, child);
        Assert.True(childState == "c-done" && childStatus == "C",
            $"child {DiscardChild}/{child} of {DiscardParent}/{parentId} is {childState}/{childStatus}, expected c-done/C");

        // The child's terminal event finds no correlation and is redelivered while the pending record lives; the
        // parent must stay exactly as the discard left it. Polled, every second, through the first redelivery.
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < FaultedHold)
        {
            var (state, status) = await GetInstanceStateAsync(DiscardParent, parentId);
            Assert.True(state == "sd-a" && status == "F",
                $"{DiscardParent}/{parentId} left Faulted at sd-a after {clock.Elapsed.TotalSeconds:0}s: {state}/{status}");
            await AssertNoCorrelationAsync(parentId, $"{clock.Elapsed.TotalSeconds:0}s after the fault");
            await Task.Delay(1000);
        }
        Assert.Single(await IncidentsAsync(parentId));

        // Retry re-runs the whole hop: the SubProcess task starts a second child, the order-2 task faults it again.
        var (retryStatus, retryBody) = await SendRawAsync(HttpMethod.Post,
            $"api/v1/{TestDomain.Name}/workflows/{DiscardParent}/instances/{parentId}/retry?sync=true",
            new { }, Headers());
        // The retried hop faults again, so the call may answer with an error; the outcome is read below.

        await WaitUntilAsync(async () => (await ChildrenAsync(parentId)).Count >= 2,
            $"retry of {DiscardParent}/{parentId} started no second child (retry answered {(int)retryStatus}: {retryBody})",
            TimeSpan.FromSeconds(30));
        await WaitUntilAsync(async () => (await IncidentsAsync(parentId)).Count >= 2,
            $"retry of {DiscardParent}/{parentId} recorded no second incident (retry answered {(int)retryStatus}: {retryBody})",
            TimeSpan.FromSeconds(30));
        await WaitUntilFaultedAtSourceAsync(parentId);

        var children = await ChildrenAsync(parentId);
        Assert.Equal(2, children.Count);
        foreach (var id in children)
        {
            var (s, st) = await GetInstanceStateAsync(DiscardChild, id);
            Assert.True(s == "c-done" && st == "C", $"child {DiscardChild}/{id} is {s}/{st}, expected c-done/C");
        }

        var latest = (await IncidentsAsync(parentId))[0];
        Assert.Equal("sp-fail", Text(latest, "task"));
        await AssertNoCorrelationAsync(parentId, "after the retried hop faulted again");
    }

    // ── steps ────────────────────────────────────────────────────────────────

    private async Task PatchSyncAsync(string flow, string id, string transition)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Patch,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/transitions/{transition}?sync=true",
            new { }, Headers());
        Assert.True((int)status < 400, $"{transition} on {flow}/{id} refused {(int)status}: {body}");
    }

    private Task WaitUntilFaultedAtSourceAsync(string parentId) =>
        WaitUntilAsync(async () =>
            {
                var (state, status) = await GetInstanceStateAsync(DiscardParent, parentId);
                Assert.True(status is not ("C" or "P"), $"{DiscardParent}/{parentId} settled {state}/{status} instead of faulting");
                if (status != "F") return false;
                Assert.True(state == "sd-a", $"{DiscardParent}/{parentId} faulted at {state}, not at the source state sd-a");
                return true;
            },
            $"{DiscardParent}/{parentId} never faulted", TimeSpan.FromSeconds(30));

    // ── reads ────────────────────────────────────────────────────────────────

    /// <summary>The state function's full correlation set (active and completed).</summary>
    private async Task<List<JsonElement>> CorrelationsAsync(string flow, string id)
    {
        using var document = await StateFunctionAsync(flow, id);
        return document.RootElement.TryGetProperty("correlations", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(c => c.Clone()).ToList()
            : [];
    }

    private async Task AssertNoCorrelationAsync(string parentId, string when)
    {
        using var document = await StateFunctionAsync(DiscardParent, parentId);
        foreach (var name in new[] { "correlations", "activeCorrelations" })
        {
            Assert.True(!document.RootElement.TryGetProperty(name, out var list) ||
                        list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0,
                $"DISCARDED HOP LEFT A CORRELATION: {DiscardParent}/{parentId} {when} lists {name}: {list.GetRawText()}");
        }
    }

    private async Task<JsonDocument> StateFunctionAsync(string flow, string id)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/functions/state", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"state function of {flow}/{id} answered {(int)status}: {body}");
        return JsonDocument.Parse(body);
    }

    /// <summary>Incident items of the S4 parent, newest first.</summary>
    private async Task<List<JsonElement>> IncidentsAsync(string parentId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/{TestDomain.Name}/workflows/{DiscardParent}/instances/{parentId}/incidents?page=1&pageSize=20",
            headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"incidents of {DiscardParent}/{parentId} answered {(int)status}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
    }

    /// <summary>The S4 children, found by the <c>parentId</c> attribute the SubProcess task hands them.</summary>
    private async Task<List<string>> ChildrenAsync(string parentId)
    {
        var filter = Uri.EscapeDataString("""{"attributes":{"parentId":{"eq":""" + JsonSerializer.Serialize(parentId) + "}}}");
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/{TestDomain.Name}/workflows/{DiscardChild}/instances?filter={filter}&pageSize=10", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"listing {DiscardChild} answered {(int)status}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()!).ToList();
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
