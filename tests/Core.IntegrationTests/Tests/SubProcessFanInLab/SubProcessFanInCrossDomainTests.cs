using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;
using Core.IntegrationTests.Tests.CrossDomainLab;

namespace Core.IntegrationTests.Tests.SubProcessFanInLab;

/// <summary>
/// vnext#1259 across a domain boundary (cross-domain lab): a parent's SubProcess children run in another domain, so a
/// child's end reaches the parent only through the immediate relay (the child domain's Inbox drops an end whose parent
/// is hosted elsewhere — there is no backup) — and the parent's wake must still open its gate, once, whether the end
/// came from an async or a sync call. Both directions: a core parent with partner children, and a partner parent with
/// core children — including children that end before the parent's start call answered (inside their own start, or
/// async but at once), a child that faults there, a start that fails and a start that times out with the child still
/// running. Skipped when the lab's partner domain is not running (labs/cross-domain/lab.sh up).
/// </summary>
[Collection("VNextIntegration")]
public class SubProcessFanInCrossDomainTests : CrossDomainLabTestBase, IClassFixture<CrossDomainLabFixture>
{
    private const string XdParent = "spf-xd-parent";
    private const string XdChild = "spf-xd-child";
    private const string XdInstantChild = "spf-xd-instant-child";
    private const string XdInstantBoomChild = "spf-xd-instant-boom-child";
    private const string XdSlowChild = "spf-xd-slow-child";
    private const string XdMissingChild = "spf-xd-missing-child";
    private const string XdImpatientParent = "spf-xd-impatient-parent";
    private const string XdSubFlowParent = "spf-xd-subflow-parent";
    private const string PartnerParent = "spf-xd-partner-parent";
    private const string CoreChild = "spf-child";
    private const string CoreInstantChild = "spf-instant-child";
    private const string CoreChildVersion = "1.0.7";

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient? _partner;

    public SubProcessFanInCrossDomainTests(VNextTestEnvironment environment, CrossDomainLabFixture lab)
        : base(environment, lab)
    {
        if (lab.PartnerBaseUrl is not null)
            _partner = new HttpClient { BaseAddress = new Uri(lab.PartnerBaseUrl.TrimEnd('/') + "/") };
    }

    // ── core parent, partner children ───────────────────────────────────────

    [SkippableFact]
    public async Task ACoreParent_TheLastPartnerChildToEnd_OpensTheGate()
    {
        RequirePartner();
        var (parentId, children) = await StartCoreParentAsync(3);
        Assert.Equal("B", (await GetInstanceStateAsync(XdParent, parentId)).Status);

        foreach (var child in children)
            await PartnerRunAcceptedAsync(XdChild, child, "finish");

        await WaitForInstanceStateAsync(XdParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await CoreTransitionIdsAsync(XdParent, parentId)).Count(t => t == "all-done"));
    }

    [SkippableFact]
    public async Task ACoreParent_PartnerChildrenEndingConcurrently_OpenTheGateOnce()
    {
        RequirePartner();
        var (parentId, children) = await StartCoreParentAsync(8);

        await Task.WhenAll(children.Select(child => PartnerRunAcceptedAsync(XdChild, child, "finish")));

        await WaitForInstanceStateAsync(XdParent, parentId, "spf-collected", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await CoreTransitionIdsAsync(XdParent, parentId)).Count(t => t == "all-done"));
    }

    [SkippableFact]
    public async Task ACoreParent_PartnerChildrenEndedSynchronously_OpenTheGate()
    {
        // A sync end wakes the parent inside the relay, as an async one does: across the domain boundary the relay is the
        // end's only delivery (before the fix the wake was left to an Inbox backup that does not exist here: 6 owed ends).
        RequirePartner();
        var (parentId, children) = await StartCoreParentAsync(3);

        foreach (var child in children)
            await PartnerRunAcceptedAsync(XdChild, child, "finish", sync: true);

        await WaitForInstanceStateAsync(XdParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await CoreTransitionIdsAsync(XdParent, parentId)).Count(t => t == "all-done"));
    }

    // ── core parent, partner children that end before the start call answers (the SubProcess task records the child
    //    before it starts it: across the boundary the relay is that end's only delivery) ─────────────────────────

    [SkippableFact]
    public Task ACoreParent_PartnerChildrenThatEndInsideTheirOwnStart_OpenTheGate() =>
        RunCoreParentWithEarlyEndsAsync(XdInstantChild, count: 3, childSync: true);

    [SkippableFact]
    public Task ACoreParent_PartnerChildrenStartedAsyncThatEndAtOnce_OpenTheGate() =>
        RunCoreParentWithEarlyEndsAsync(XdInstantChild, count: 3, childSync: false);

    [SkippableFact]
    public Task ACoreParent_PartnerChildrenThatFaultInsideTheirOwnStart_CountAsEnded() =>
        RunCoreParentWithEarlyEndsAsync(XdInstantBoomChild, count: 3, childSync: true);

    [SkippableFact]
    public Task ACoreParent_ManyPartnerChildrenThatEndInsideTheirOwnStart_OpenTheGateOnce() =>
        RunCoreParentWithEarlyEndsAsync(XdInstantChild, count: 10, childSync: true);

    [SkippableFact]
    public async Task ACoreParent_APartnerChildWhoseStartFails_LeavesNoRecord()
    {
        // The partner has no such flow: the start fails, the record written before it is withdrawn, the spawn fails and
        // the parent faults — with no record of a child that was never started.
        RequirePartner();
        var items = Enumerable.Range(1, 2).Select(i => new { id = $"c{i}" }).ToList();
        var parentId = await StartAsync(XdParent, new
        {
            items, expected = items.Count, childFlow = XdMissingChild, childSync = true
        });

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(XdParent, parentId)).Status == "F",
            $"{XdParent}/{parentId} never faulted on the failed spawn", GateTimeout);
        Assert.Empty(await CoreChildRecordsAsync(XdParent, parentId));
    }

    [SkippableFact]
    public async Task ACoreParent_APartnerStartThatTimesOut_LeavesNoOpenRecord()
    {
        // The partner child's start waits 65 s inside itself, past the orchestration's 60 s remote-invocation timeout. The
        // call fails with the child still running — nothing tells the parent whether it exists — so the record is
        // withdrawn (still open: the child has not ended) and the spawn fails. When the child ends later its end finds a
        // faulted parent with no record of it, and changes nothing.
        RequirePartner();
        var items = new[] { new { id = "c1" } };
        var parentId = await StartAsync(XdImpatientParent, new
        {
            items, expected = items.Length, childFlow = XdSlowChild, childSync = true
        });

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(XdImpatientParent, parentId)).Status == "F",
            $"{XdImpatientParent}/{parentId} never faulted on the timed-out spawn", GateTimeout);
        Assert.Empty(await CoreChildRecordsAsync(XdImpatientParent, parentId));

        var child = await ResolvePartnerChildAsync(parentId, "c1", XdSlowChild);
        await WaitForPartnerStateAsync(XdSlowChild, child, "spf-finished", GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal("F", (await GetInstanceStateAsync(XdImpatientParent, parentId)).Status);
        Assert.Empty(await CoreChildRecordsAsync(XdImpatientParent, parentId));
    }

    [SkippableFact]
    public async Task ACoreParent_ACancelledPartnerChild_CountsAsEnded()
    {
        RequirePartner();
        var (parentId, children) = await StartCoreParentAsync(2);

        await PartnerRunAcceptedAsync(XdChild, children[0], "finish");
        await PartnerRunAcceptedAsync(XdChild, children[1], "cancel");

        await WaitForInstanceStateAsync(XdParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await CoreTransitionIdsAsync(XdParent, parentId)).Count(t => t == "all-done"));
    }

    [SkippableFact]
    public async Task ACoreParent_WhoseSubFlowChildInPartnerFaultsInsideItsStart_IsFaulted()
    {
        // An S child in partner faults inside its own start (its task throws). That fault is raised by the pipeline's own
        // fault path, outside the runner's post-commit relay: before vnext#1259 A-4 it travelled the outbox alone, the
        // partner Inbox dropped it (the parent is in core) and the parent waited in its SubFlow state forever. Now the
        // fault is relayed across the boundary and the S parent faults with it.
        RequirePartner();
        var parentId = await StartAsync(XdSubFlowParent, new { });

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(XdSubFlowParent, parentId)).Status == "F",
            $"{XdSubFlowParent}/{parentId} never faulted with its partner child", GateTimeout);
    }

    // ── partner parent, core children ───────────────────────────────────────

    [SkippableFact]
    public Task APartnerParent_TheLastCoreChildToEnd_OpensTheGate() => RunPartnerParentAsync(syncEnds: false);

    [SkippableFact]
    public Task APartnerParent_CoreChildrenEndedSynchronously_OpenTheGate() => RunPartnerParentAsync(syncEnds: true);

    [SkippableFact]
    public async Task APartnerParent_CoreChildrenThatEndInsideTheirOwnStart_OpenTheGate()
    {
        RequirePartner();
        var items = new[] { "c1", "c2", "c3" }.Select(id => new { id }).ToList();
        var parentId = await StartPartnerParentAsync(items.Count, new
        {
            items, expected = items.Count,
            childDomain = "core", childFlow = CoreInstantChild, childVersion = CoreChildVersion, childSync = true
        });

        await WaitForPartnerStateAsync(PartnerParent, parentId, "spf-collected", GateTimeout);
        Assert.Equal(1, (await PartnerTransitionIdsAsync(PartnerParent, parentId)).Count(t => t == "all-done"));
        var records = await PartnerChildRecordsAsync(PartnerParent, parentId);
        Assert.Equal(items.Count, records.Count);
        Assert.All(records, r => Assert.True(r.IsCompleted, $"record of {r.SubFlowInstanceId} is still open"));
    }

    // ── plumbing ────────────────────────────────────────────────────────────

    private async Task RunPartnerParentAsync(bool syncEnds)
    {
        RequirePartner();
        var items = new[] { "c1", "c2", "c3" }.Select(id => new { id }).ToList();
        var parentId = await StartPartnerParentAsync(items.Count, new
        {
            items, expected = items.Count,
            childDomain = "core", childFlow = CoreChild, childVersion = CoreChildVersion
        });
        await WaitForPartnerStateAsync(PartnerParent, parentId, "spf-waiting", GateTimeout);

        var children = new List<string>();
        foreach (var item in items)
            children.Add(await ResolveCoreChildAsync(parentId, item.id));
        foreach (var child in children)
        {
            var (finish, finishBody) = await SendRawAsync(HttpMethod.Patch,
                $"api/v1/core/workflows/{CoreChild}/instances/{child}/transitions/finish?sync={(syncEnds ? "true" : "false")}",
                new { }, Headers());
            Assert.True((int)finish < 400, $"finish on {child} was refused with {(int)finish}: {finishBody}");
        }

        await WaitForPartnerStateAsync(PartnerParent, parentId, "spf-collected", GateTimeout);
        Assert.Equal(1, (await PartnerTransitionIdsAsync(PartnerParent, parentId)).Count(t => t == "all-done"));
    }

    private async Task RunCoreParentWithEarlyEndsAsync(string childFlow, int count, bool childSync)
    {
        RequirePartner();
        var items = Enumerable.Range(1, count).Select(i => new { id = $"c{i}" }).ToList();
        var parentId = await StartAsync(XdParent, new { items, expected = count, childFlow, childSync });

        await WaitForInstanceStateAsync(XdParent, parentId, "spf-collected", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await CoreTransitionIdsAsync(XdParent, parentId)).Count(t => t == "all-done"));

        // The parent's own record of every partner child: closed, and pinned to the version the child runs.
        var records = await CoreChildRecordsAsync(XdParent, parentId);
        Assert.Equal(count, records.Count);
        foreach (var record in records)
        {
            Assert.True(record.IsCompleted, $"record of {record.SubFlowInstanceId} is still open");
            var (status, body) = await PartnerSendAsync(HttpMethod.Get,
                $"api/v1/partner/workflows/{childFlow}/instances/{record.SubFlowInstanceId}");
            Assert.True(status == HttpStatusCode.OK, $"partner child answered {(int)status}: {body}");
            Assert.Equal(SubProcessFanInLabTests.ReadFlowVersion(body), record.SubFlowVersion);
        }
    }

    private async Task<string> StartPartnerParentAsync(int count, object attributes)
    {
        var (status, body) = await PartnerSendAsync(HttpMethod.Post,
            $"api/v1/partner/workflows/{PartnerParent}/instances/start?sync=true",
            new { key = NewTestId("spf-xdp"), attributes });
        Assert.True((int)status < 300, $"partner start of {count} children answered {(int)status}: {body}");
        return Parse(body).GetProperty("id").GetString()!;
    }

    private async Task<List<SubProcessFanInLabTests.ChildRecord>> CoreChildRecordsAsync(string workflow, string parentId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{parentId}/functions/state", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"state function answered {(int)status}: {body}");
        return SubProcessFanInLabTests.ReadChildRecords(body);
    }

    private async Task<List<SubProcessFanInLabTests.ChildRecord>> PartnerChildRecordsAsync(string workflow, string parentId)
    {
        var (status, body) = await PartnerSendAsync(HttpMethod.Get,
            $"api/v1/partner/workflows/{workflow}/instances/{parentId}/functions/state");
        Assert.True(status == HttpStatusCode.OK, $"partner state function answered {(int)status}: {body}");
        return SubProcessFanInLabTests.ReadChildRecords(body);
    }

    private async Task<List<string>> PartnerTransitionIdsAsync(string workflow, string instanceId)
    {
        var (status, history) = await PartnerSendAsync(HttpMethod.Get,
            $"api/v1/partner/workflows/{workflow}/instances/{instanceId}/transitions");
        Assert.Equal(HttpStatusCode.OK, status);
        return Parse(history).GetProperty("transitions").EnumerateArray()
            .Select(t => t.GetProperty("transitionId").GetString() ?? "")
            .ToList();
    }

    private async Task<(string ParentId, List<string> Children)> StartCoreParentAsync(int count)
    {
        var items = Enumerable.Range(1, count).Select(i => new { id = $"c{i}" }).ToList();
        var parentId = await StartAsync(XdParent, new { items, expected = count });
        await WaitForInstanceStateAsync(XdParent, parentId, "spf-waiting", timeout: GateTimeout);
        await AssertNotFaultedAsync(XdParent, parentId);

        var children = new List<string>();
        foreach (var item in items)
            children.Add(await ResolvePartnerChildAsync(parentId, item.id));
        return (parentId, children);
    }

    private async Task<string> ResolvePartnerChildAsync(string parentId, string itemId, string childFlow = XdChild)
    {
        var key = $"spf-{Guid.Parse(parentId):N}-{itemId}";
        string? id = null;
        await WaitUntilAsync(async () =>
        {
            var (status, body) = await PartnerSendAsync(HttpMethod.Get, $"api/v1/partner/workflows/{childFlow}/instances/{key}");
            if (status != HttpStatusCode.OK) return false;
            id = Parse(body).GetProperty("id").GetString();
            return !string.IsNullOrEmpty(id);
        }, $"partner child {key} never appeared", GateTimeout);
        return id!;
    }

    private async Task<string> ResolveCoreChildAsync(string parentId, string itemId)
    {
        var key = $"spf-{Guid.Parse(parentId):N}-{itemId}";
        string? id = null;
        await WaitUntilAsync(async () =>
        {
            var (status, body) = await SendRawAsync(HttpMethod.Get, $"api/v1/core/workflows/{CoreChild}/instances/{key}",
                headers: Headers());
            if (status != HttpStatusCode.OK) return false;
            id = Parse(body).GetProperty("id").GetString();
            return !string.IsNullOrEmpty(id);
        }, $"core child {key} never appeared", GateTimeout);
        return id!;
    }

    private async Task PartnerRunAcceptedAsync(string workflow, string instanceId, string transition, bool sync = false)
    {
        var (status, body) = await PartnerSendAsync(HttpMethod.Patch,
            $"api/v1/partner/workflows/{workflow}/instances/{instanceId}/transitions/{transition}?sync={(sync ? "true" : "false")}",
            new { });
        Assert.True((int)status < 400, $"partner {transition} on {instanceId} was refused with {(int)status}: {body}");
    }

    private async Task<(HttpStatusCode Status, string Body)> PartnerSendAsync(HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        foreach (var (key, value) in Headers()) request.Headers.TryAddWithoutValidation(key, value);
        using var response = await _partner!.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<List<string>> CoreTransitionIdsAsync(string workflow, string instanceId)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/transitions", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"transition history answered {(int)status}: {raw}");
        return Parse(raw).GetProperty("transitions").EnumerateArray()
            .Select(row => row.GetProperty("transitionId").GetString() ?? "")
            .ToList();
    }
}
