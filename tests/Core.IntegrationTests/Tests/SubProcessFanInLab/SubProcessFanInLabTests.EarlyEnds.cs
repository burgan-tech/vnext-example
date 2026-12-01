using System.Net;
using System.Text.Json;

namespace Core.IntegrationTests.Tests.SubProcessFanInLab;

/// <summary>
/// vnext#1259 — a SubProcess child that ends before its parent's start call answered: started synchronously it runs to
/// its end inside its own start, started async it can end before the answer arrives. The SubProcess task records the
/// child on the parent BEFORE it starts it, so that end closes the record on its first delivery (before the fix it found
/// none and was retried through the Inbox — across domains it was lost). A start that fails leaves no record. The
/// parent's own record of every child is read from its state function (<c>correlations</c>): each one closed, pinned
/// to the version the child runs, and none for a child that was never started.
/// </summary>
public partial class SubProcessFanInLabTests
{
    private const string InstantBoomChild = "spf-instant-boom-child";
    private const string MissingChild = "spf-missing-child";
    private const string ParallelParent = "spf-parallel-parent";

    [Fact]
    public async Task ChildrenThatEndInsideTheirOwnStart_OpenTheGate()
    {
        var parentId = await StartEarlyEndParentAsync(AllChildrenParent, InstantChild, count: 3, childSync: true);

        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(AllChildrenParent, parentId)).Count(t => t == "all-done"));
        await AssertEveryChildRecordedClosedAndPinnedAsync(AllChildrenParent, parentId, InstantChild, 3);
    }

    [Fact]
    public async Task ChildrenStartedAsyncThatEndAtOnce_OpenTheGate()
    {
        var parentId = await StartEarlyEndParentAsync(AllChildrenParent, InstantChild, count: 3, childSync: false);

        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(AllChildrenParent, parentId)).Count(t => t == "all-done"));
        await AssertEveryChildRecordedClosedAndPinnedAsync(AllChildrenParent, parentId, InstantChild, 3);
    }

    [Fact]
    public async Task ChildrenThatFaultInsideTheirOwnStart_CountAsEnded()
    {
        var parentId = await StartEarlyEndParentAsync(AllChildrenParent, InstantBoomChild, count: 3, childSync: true);

        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(AllChildrenParent, parentId)).Count(t => t == "all-done"));
        await AssertEveryChildRecordedClosedAndPinnedAsync(AllChildrenParent, parentId, InstantBoomChild, 3);
        foreach (var itemId in new[] { "c1", "c2", "c3" })
        {
            var child = await ResolveChildAsync(parentId, itemId, InstantBoomChild);
            Assert.Equal("F", (await GetInstanceStateAsync(InstantBoomChild, child)).Status);
        }
    }

    [Fact]
    public async Task ManyChildrenThatEndInsideTheirOwnStart_OpenTheGateOnce()
    {
        var parentId = await StartEarlyEndParentAsync(AllChildrenParent, InstantChild, count: 10, childSync: true);

        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-collected", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await TransitionIdsAsync(AllChildrenParent, parentId)).Count(t => t == "all-done"));
        await AssertEveryChildRecordedClosedAndPinnedAsync(AllChildrenParent, parentId, InstantChild, 10);
    }

    [Fact]
    public async Task ChildrenSpawnedInParallelThatEndInsideTheirOwnStart_OpenTheGateOnce()
    {
        // Four starts at a time off one parent: every record, pin and end shares the parent's write gate.
        var parentId = await StartEarlyEndParentAsync(ParallelParent, InstantChild, count: 8, childSync: true);

        await WaitForInstanceStateAsync(ParallelParent, parentId, "spf-collected", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await TransitionIdsAsync(ParallelParent, parentId)).Count(t => t == "all-done"));
        await AssertEveryChildRecordedClosedAndPinnedAsync(ParallelParent, parentId, InstantChild, 8);
    }

    [Fact]
    public async Task AParentThatWaitsOnNothing_StillRecordsItsEarlyEndsClosed()
    {
        // Every flow, not only one that opts into the wake: before the fix such an end found no record and was
        // acknowledged, leaving the record (written right after) open for good — a child that ended shown as running.
        var parentId = await StartEarlyEndParentAsync(IdleParent, InstantChild, count: 3, childSync: true);

        await WaitForInstanceStateAsync(IdleParent, parentId, "spf-idle", timeout: GateTimeout);
        await WaitUntilAsync(async () => (await ChildRecordsAsync(IdleParent, parentId)).Count(r => r.IsCompleted) == 3,
            $"{IdleParent}/{parentId} never showed its three children closed", GateTimeout);
        await AssertEveryChildRecordedClosedAndPinnedAsync(IdleParent, parentId, InstantChild, 3);
        Assert.Equal(("spf-idle", "A"), await GetInstanceStateAsync(IdleParent, parentId));
    }

    [Fact]
    public async Task AChildWhoseStartFails_LeavesNoRecord()
    {
        // c2 names a flow that was never published: its start fails, so its record is withdrawn. The fan-out joins on all
        // items, so the spawn fails and the parent faults — with a record of every child that did start, and none other.
        var items = new[]
        {
            new { id = "c1", flow = InstantChild },
            new { id = "c2", flow = MissingChild },
            new { id = "c3", flow = InstantChild }
        };
        var parentId = await StartAsync(AllChildrenParent, new { items, expected = items.Length, childSync = true });

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(AllChildrenParent, parentId)).Status == "F",
            $"{AllChildrenParent}/{parentId} never faulted on the failed spawn", GateTimeout);
        var records = await ChildRecordsAsync(AllChildrenParent, parentId);
        Assert.DoesNotContain(records, r => r.SubFlowName == MissingChild);
        Assert.NotEmpty(records);
        Assert.All(records, r => Assert.Equal(InstantChild, r.SubFlowName));
        Assert.All(records, r => Assert.True(r.IsCompleted, $"record of {r.SubFlowInstanceId} is still open"));
    }

    // ── plumbing ────────────────────────────────────────────────────────────

    private async Task<string> StartEarlyEndParentAsync(string parent, string childFlow, int count, bool childSync)
    {
        var items = Enumerable.Range(1, count).Select(i => new { id = $"c{i}", flow = childFlow }).ToList();
        return await StartAsync(parent, new { items, expected = count, childSync });
    }

    /// <summary>
    /// Every child of <paramref name="childFlow"/> the parent recorded: <paramref name="count"/> records, all closed, each
    /// pinned to the version its child runs (the record is written with the authored reference before the start).
    /// </summary>
    private async Task AssertEveryChildRecordedClosedAndPinnedAsync(string parent, string parentId, string childFlow, int count)
    {
        var records = (await ChildRecordsAsync(parent, parentId)).Where(r => r.SubFlowName == childFlow).ToList();
        Assert.Equal(count, records.Count);
        Assert.All(records, r => Assert.True(r.IsCompleted, $"record of {r.SubFlowInstanceId} is still open"));
        foreach (var record in records)
            Assert.Equal(await FlowVersionOfAsync(childFlow, record.SubFlowInstanceId), record.SubFlowVersion);
    }

    internal sealed record ChildRecord(string SubFlowInstanceId, string SubFlowName, string? SubFlowVersion, bool IsCompleted);

    /// <summary>The parent's full child record set (active and closed), from its state function.</summary>
    private async Task<List<ChildRecord>> ChildRecordsAsync(string parent, string parentId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{parent}/instances/{parentId}/functions/state", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"state function answered {(int)status}: {body}");
        return ReadChildRecords(body);
    }

    internal static List<ChildRecord> ReadChildRecords(string stateBody) =>
        JsonDocument.Parse(stateBody).RootElement.GetProperty("correlations").EnumerateArray()
            .Select(c => new ChildRecord(
                c.GetProperty("subFlowInstanceId").GetString()!,
                c.GetProperty("subFlowName").GetString()!,
                c.TryGetProperty("subFlowVersion", out var version) ? version.GetString() : null,
                c.GetProperty("isCompleted").GetBoolean()))
            .ToList();

    /// <summary>The version a core instance runs, from its own GET.</summary>
    private async Task<string?> FlowVersionOfAsync(string workflow, string instanceId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"GET {workflow}/{instanceId} answered {(int)status}: {body}");
        return ReadFlowVersion(body);
    }

    internal static string? ReadFlowVersion(string instanceBody)
    {
        var root = JsonDocument.Parse(instanceBody).RootElement;
        foreach (var name in new[] { "flowVersion", "version" })
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }

        return null;
    }
}
