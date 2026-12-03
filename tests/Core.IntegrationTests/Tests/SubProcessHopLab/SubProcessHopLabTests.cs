using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.SubProcessHopLab;

/// <summary>
/// subprocess-hop-lab — single-commit hop Phase 4: the SubProcess correlation is written by the hop's flush (no
/// mid-hop save), and a child's terminal event that arrives before that flush is redelivered while a short-TTL
/// pending record lives.
/// <para>
/// Everything is asserted through the public API: the parent's state function lists the FULL correlation set
/// (<c>correlations</c>: active and completed, with <c>subFlowInstanceId</c>, <c>subFlowType</c>,
/// <c>isCompleted</c>, <c>terminalOutcome</c>), the children are found by the <c>parentId</c> attribute they carry,
/// and incidents / retry use their own endpoints. The pending record (Redis) and the redelivery log lines
/// (40142 <c>SubItemCorrelationPending</c>, <c>SubFlowCorrelationNotFound</c>) have no API surface; the README says
/// where to look.
/// </para>
/// <para>
/// Both tests are slow by design (see the README): S1 may wait for an inbox redelivery (≈60 s, then ≈180 s with
/// the default retry delay), S4 holds the faulted parent through the first redelivery window.
/// </para>
/// </summary>
public class SubProcessHopLabTests : WorkflowTestBase
{
    private const string EarlyParent = "sp-early-parent";
    private const string EarlyChild = "sp-early-child";
    private const string DiscardParent = "sp-discard";
    private const string DiscardChild = "sp-discard-child";

    /// <summary>
    /// S1 budget for the P correlation to close: the inbox redelivers at ≈60 s and ≈180 s with the default retry
    /// delay; the pending record lives 120 s on 46b2e3fe (redeliveries at ≈0/60 s) and 210 s from a8833255 on
    /// (≈0/60/180 s).
    /// </summary>
    private static readonly TimeSpan CorrelationCloseBudget = TimeSpan.FromSeconds(200);

    /// <summary>
    /// S4: how long the faulted parent is watched after its child completed — long enough to cover the child's
    /// first redelivery (≈60 s). <c>SP_HOP_HOLD_SECONDS</c> overrides it.
    /// </summary>
    private static readonly TimeSpan FaultedHold = TimeSpan.FromSeconds(
        int.TryParse(System.Environment.GetEnvironmentVariable("SP_HOP_HOLD_SECONDS"), out var s) && s >= 0 ? s : 75);

    public SubProcessHopLabTests(VNextTestEnvironment environment) : base(environment) { }

    /// <summary>
    /// S1 — the child finishes inside its own start, before the parent's hop commits the P correlation. The parent
    /// must rest at <c>sp-b</c> with the correlation in place, and the correlation must close as Completed — via the
    /// redelivery while the pending record lives. Before Phase 4 the child's terminal event found no correlation
    /// (<c>SubFlowCorrelationNotFound</c>) and the correlation stayed open forever.
    /// </summary>
    [SkippableFact]
    [Trait("Speed", "slow")]
    public async Task S1_ChildFinishesBeforeTheParentCommits_ThePCorrelationStillCloses()
    {
        var parentId = await StartAsync(EarlyParent, new { });
        await PatchSyncAsync(EarlyParent, parentId, "go");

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

        // The hop's flush wrote the P correlation: it is there (open or already closed) right after the hop.
        var first = Assert.Single(await CorrelationsAsync(EarlyParent, parentId));
        Assert.Equal(childId, first.GetProperty("subFlowInstanceId").GetString());
        Assert.Equal("P", first.GetProperty("subFlowType").GetString());

        // Poll until it closes as Completed.
        var clock = Stopwatch.StartNew();
        JsonElement last = first;
        while (true)
        {
            last = Assert.Single(await CorrelationsAsync(EarlyParent, parentId));
            if (last.GetProperty("isCompleted").GetBoolean()) break;
            if (clock.Elapsed > CorrelationCloseBudget)
                Assert.Fail($"OPEN CORRELATION: parent {EarlyParent}/{parentId}, child {EarlyChild}/{childId} " +
                            $"(Completed) — the P correlation is still open after {clock.Elapsed.TotalSeconds:0}s: " +
                            last.GetRawText());
            await Task.Delay(1000);
        }

        Assert.True(last.TryGetProperty("terminalOutcome", out var outcome) &&
                    string.Equals(outcome.GetString(), "completed", StringComparison.OrdinalIgnoreCase),
            $"parent {EarlyParent}/{parentId}: correlation closed without terminalOutcome completed: {last.GetRawText()}");

        // Closing the correlation does not move the parent: sp-b has only a manual exit.
        (state, status) = await GetInstanceStateAsync(EarlyParent, parentId);
        Assert.True(state == "sp-b" && status == "A", $"{EarlyParent}/{parentId} moved to {state}/{status}");
    }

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
