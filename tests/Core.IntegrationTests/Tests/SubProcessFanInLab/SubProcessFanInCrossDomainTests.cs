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
/// core children. Skipped when the lab's partner domain is not running (labs/cross-domain/lab.sh up).
/// </summary>
[Collection("VNextIntegration")]
public class SubProcessFanInCrossDomainTests : CrossDomainLabTestBase, IClassFixture<CrossDomainLabFixture>
{
    private const string XdParent = "spf-xd-parent";
    private const string XdChild = "spf-xd-child";
    private const string PartnerParent = "spf-xd-partner-parent";
    private const string CoreChild = "spf-child";
    private const string CoreChildVersion = "1.0.5";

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

    // ── partner parent, core children ───────────────────────────────────────

    [SkippableFact]
    public Task APartnerParent_TheLastCoreChildToEnd_OpensTheGate() => RunPartnerParentAsync(syncEnds: false);

    [SkippableFact]
    public Task APartnerParent_CoreChildrenEndedSynchronously_OpenTheGate() => RunPartnerParentAsync(syncEnds: true);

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

    private async Task<string> StartPartnerParentAsync(int count, object attributes)
    {
        var (status, body) = await PartnerSendAsync(HttpMethod.Post,
            $"api/v1/partner/workflows/{PartnerParent}/instances/start?sync=true",
            new { key = NewTestId("spf-xdp"), attributes });
        Assert.True((int)status < 300, $"partner start of {count} children answered {(int)status}: {body}");
        return Parse(body).GetProperty("id").GetString()!;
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
