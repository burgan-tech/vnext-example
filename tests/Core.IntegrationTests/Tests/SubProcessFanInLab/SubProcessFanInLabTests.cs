using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.SubProcessFanInLab;

/// <summary>
/// vnext#1259 — a SubProcess child's end re-evaluates its parent's automatic transitions, so a fan-in gate
/// (an automatic transition whose rule counts the parent's ended children through <c>context.Related</c>)
/// opens when the last child ends. Before #1259 a SubProcess end only closed its correlation: the gate
/// stayed shut, and a child that reported through a parent transition got 409 from the parked parent.
/// </summary>
public partial class SubProcessFanInLabTests : WorkflowTestBase
{
    private const string Parent = "spf-parent";
    private const string MixedParent = "spf-mixed-parent";
    private const string IdleParent = "spf-idle-parent";
    private const string UnwatchedParent = "spf-unwatched-parent";
    private const string Child = "spf-child";

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(60);

    public SubProcessFanInLabTests(VNextTestEnvironment environment) : base(environment) { }

    [Fact]
    public async Task TheLastChildToFinish_OpensTheParkedGate()
    {
        var (parentId, children) = await StartAndSpawnAsync(Parent, 3);
        Assert.Equal("B", (await GetInstanceStateAsync(Parent, parentId)).Status);

        foreach (var child in children)
            await EndChildAsync(child, "finish");

        await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal("C", (await GetInstanceStateAsync(Parent, parentId)).Status);
        Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task ChildrenEndingConcurrently_OpenTheGateExactlyOnce()
    {
        const int count = 12;
        var (parentId, children) = await StartAndSpawnAsync(Parent, count);

        var statuses = await Task.WhenAll(children.Select(child => RunAsync(Child, child, "finish")));
        Assert.All(statuses, status => Assert.True((int)status < 400, $"a finish was refused with {(int)status}"));

        await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
        foreach (var child in children)
            await WaitForInstanceStateAsync(Child, child, "spf-finished", timeout: GateTimeout);
    }

    [Fact]
    public async Task ChildrenEndingWhileTheParentStillSpawns_DoNotStallTheGate()
    {
        // The children are ended the moment each one exists — while the parent's start chain is still
        // spawning the rest and moving into the gate. A child that ends after the gate read the
        // correlations but before the parent came to rest must still open it.
        const int count = 8;
        var items = Items(count);
        var parentId = await StartAsync(Parent, new { items, expected = count });

        var ends = items.Select(async item =>
        {
            // A child is started async: until its own start rests in spf-working it is Busy and refuses a transition
            // (409, by design). End it the moment it rests there — the parent is still spawning the rest.
            var child = await ResolveChildAsync(parentId, item.id);
            await WaitForInstanceStateAsync(Child, child, "spf-working", timeout: GateTimeout);
            await WaitUntilAsync(async () => (await GetInstanceStateAsync(Child, child)).Status == "A",
                $"child {child} never rested Active", GateTimeout);
            var status = await RunAsync(Child, child, "finish");
            Assert.True((int)status < 400, $"finish on {child} was refused with {(int)status}");
        });
        await Task.WhenAll(ends);

        await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task FaultedAndCancelledChildren_CountAsEnded()
    {
        var (parentId, children) = await StartAndSpawnAsync(Parent, 3);

        await EndChildAsync(children[0], "finish");
        await EndChildAsync(children[1], "boom");
        await EndChildAsync(children[2], "cancel");

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Child, children[1])).Status == "F",
            $"the boom child never faulted — {await DescribeAsync(Child, children[1])}", GateTimeout);
        await WaitForInstanceStateAsync(Child, children[2], "spf-cancelled", timeout: GateTimeout);

        await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal("C", (await GetInstanceStateAsync(Parent, parentId)).Status);
    }

    [Fact]
    public async Task AGateWithAManualExit_RestsActive_AndOpensWhenTheLastChildEnds()
    {
        var (parentId, children) = await StartAndSpawnAsync(MixedParent, 2);
        Assert.Equal("A", (await GetInstanceStateAsync(MixedParent, parentId)).Status);

        await EndChildAsync(children[0], "finish");
        // One child is still running: the re-evaluation runs and finds the rule false, so the parent
        // stays where it was, Active, and keeps its manual exit.
        await WaitForInstanceStateAsync(Child, children[0], "spf-finished", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(("spf-waiting", "A"), await GetInstanceStateAsync(MixedParent, parentId));

        await EndChildAsync(children[1], "finish");
        await WaitForInstanceStateAsync(MixedParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(MixedParent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task AGateThatDidNotOptIn_StaysShut()
    {
        // The wake is opt-in: the same gate without wakeOnSubProcessEnd behaves as before #1259 — its children end, the
        // parent stays parked in it.
        var (parentId, children) = await StartAndSpawnAsync(UnwatchedParent, 2);

        foreach (var child in children)
            await EndChildAsync(child, "finish");
        foreach (var child in children)
            await WaitForInstanceStateAsync(Child, child, "spf-finished", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.Equal(("spf-waiting", "B"), await GetInstanceStateAsync(UnwatchedParent, parentId));
    }

    [Fact]
    public async Task AParentWaitingOnNothing_IsUnaffected()
    {
        var parentId = await StartAsync(IdleParent, new { items = Items(1), expected = 1 });
        await WaitForInstanceStateAsync(IdleParent, parentId, "spf-idle", timeout: GateTimeout);
        var child = await ResolveChildAsync(parentId, "c1");
        var before = await TransitionIdsAsync(IdleParent, parentId);

        await EndChildAsync(child, "finish");
        await WaitForInstanceStateAsync(Child, child, "spf-finished", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(("spf-idle", "A"), await GetInstanceStateAsync(IdleParent, parentId));
        Assert.Equal(before, await TransitionIdsAsync(IdleParent, parentId));
    }

    [Fact]
    public async Task AReportThroughANormalParentTransition_IsRefusedWhileTheGateIsParked()
    {
        // The hand-built gate of vnext-client-sdk-core#54: a child reports through a parent transition.
        // The gate holds only an automatic transition, so the parent rests Busy there, and a Normal
        // transition — this $self shared one included — is refused with 409. This is by design and
        // stays so; the supported fan-in is the automatic transition the child's end re-evaluates.
        var (parentId, _) = await StartAndSpawnAsync(Parent, 1);

        var (status, body) = await SendRawAsync(HttpMethod.Patch,
            $"api/v1/core/workflows/{Parent}/instances/{parentId}/transitions/report?sync=true", new { }, Headers());

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("100031", body);
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    private static List<Item> Items(int count) =>
        Enumerable.Range(1, count).Select(i => new Item($"c{i}")).ToList();

    private sealed record Item(string id);

    /// <summary>Starts a parent with <paramref name="count"/> items and waits until it rests in its gate (or idle) state.</summary>
    private async Task<(string ParentId, List<string> Children)> StartAndSpawnAsync(string workflow, int count)
    {
        var items = Items(count);
        var parentId = await StartAsync(workflow, new { items, expected = count });
        await WaitForInstanceStateAsync(workflow, parentId, "spf-waiting", timeout: GateTimeout);
        await AssertNotFaultedAsync(workflow, parentId);

        var children = new List<string>();
        foreach (var item in items)
            children.Add(await ResolveChildAsync(parentId, item.id));
        return (parentId, children);
    }

    /// <summary>The child's instance id, from the key <c>SpfSpawnChildMapping</c> gives it; waits until it exists.</summary>
    private async Task<string> ResolveChildAsync(string parentId, string itemId, string childFlow = Child)
    {
        var key = $"spf-{Guid.Parse(parentId):N}-{itemId}";
        string? id = null;
        await WaitUntilAsync(async () =>
        {
            var (status, body) = await SendRawAsync(HttpMethod.Get,
                $"api/v1/core/workflows/{childFlow}/instances/{key}", headers: Headers());
            if (status != HttpStatusCode.OK) return false;
            id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString();
            return !string.IsNullOrEmpty(id);
        }, $"child {key} never appeared", GateTimeout);
        return id!;
    }

    private async Task EndChildAsync(string childId, string how, string childFlow = Child)
    {
        var status = await RunAsync(childFlow, childId, how);
        Assert.True((int)status < 400, $"{how} on {childId} was refused with {(int)status}");
    }

    private async Task<List<string>> TransitionIdsAsync(string workflow, string instanceId)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/transitions", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"transition history answered {(int)status}: {raw}");
        return JsonDocument.Parse(raw).RootElement.GetProperty("transitions").EnumerateArray()
            .Select(row => row.GetProperty("transitionId").GetString() ?? "")
            .ToList();
    }
}
