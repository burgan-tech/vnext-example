using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Core.IntegrationTests.Tests.SubProcessFanInLab;

/// <summary>
/// vnext#1259 — the corner cases of the SubProcess fan-in wake: the delivery paths a child's end takes (a sync relay
/// that wakes the parent inline, an end that arrives before its correlation), the gate shapes (a
/// Busy-subtype gate, a gate with a timer, a gate behind an S SubFlow, a gate inside an S SubFlow, a broken gate),
/// the operations that race a wake (cancel, updateData, many parents at once) and the authoring the publish refuses.
/// </summary>
public partial class SubProcessFanInLabTests
{
    private const string OtherChild = "spf-other-child";
    private const string InstantChild = "spf-instant-child";
    private const string BusyParent = "spf-busy-parent";
    private const string TimedParent = "spf-timed-parent";
    private const string DetourParent = "spf-detour-parent";
    private const string ThrowingParent = "spf-throwing-parent";
    private const string AllChildrenParent = "spf-all-children-parent";
    private const string Grandparent = "spf-grandparent";

    /// <summary>An end retried because its correlation was not written yet waits out the Inbox backoff.</summary>
    private static readonly TimeSpan RetriedEndTimeout = TimeSpan.FromSeconds(150);

    // ── delivery paths ──────────────────────────────────────────────────────

    [Fact]
    public async Task ChildrenEndedSynchronously_OpenTheGate()
    {
        // A sync child transition relays its end at once and wakes the parent inside the relay, as an async one does
        // (the child's caller waits for the parent's evaluation); the Inbox backup's delivery of the same end finds it
        // covered.
        var (parentId, children) = await StartAndSpawnAsync(Parent, 3);

        foreach (var child in children)
            await EndChildSyncAsync(Child, child, "finish");

        await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task ChildrenThatEndInsideTheirOwnStart_StillOpenTheGate()
    {
        // Started synchronously, spf-instant-child runs to its end inside its own start — before the parent's
        // SubProcess task wrote the correlation. That end is retried instead of acknowledged (log 10287), so the
        // correlation closes once it exists and the gate counts it.
        var items = new[] { "c1", "c2", "c3" }.Select(id => new { id, flow = InstantChild }).ToList();
        var parentId = await StartAsync(AllChildrenParent, new { items, expected = items.Count, childSync = true });

        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-collected", timeout: RetriedEndTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(AllChildrenParent, parentId)).Count(t => t == "all-done"));
        foreach (var item in items)
        {
            var child = await ResolveChildAsync(parentId, item.id, InstantChild);
            await WaitForInstanceStateAsync(InstantChild, child, "spf-finished", timeout: GateTimeout);
        }
    }

    // ── gate shapes ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ABusySubtypeGate_OpensWhenTheLastChildEnds()
    {
        var (parentId, children) = await StartAndSpawnAsync(BusyParent, 2);
        Assert.Equal("B", (await GetInstanceStateAsync(BusyParent, parentId)).Status);

        foreach (var child in children)
            await EndChildAsync(child, "finish");

        await WaitForInstanceStateAsync(BusyParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(BusyParent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task AGateThatOpensBeforeItsTimer_IsNeverTimedOut()
    {
        // The wake re-evaluates the gate without re-arming its timer; once the gate opened the timer is gone.
        var items = Items(2);
        var parentId = await StartAsync(TimedParent, new { items, expected = items.Count, giveUpSeconds = 8 });
        await WaitForInstanceStateAsync(TimedParent, parentId, "spf-waiting", timeout: GateTimeout);
        Assert.Equal("A", (await GetInstanceStateAsync(TimedParent, parentId)).Status);

        foreach (var item in items)
            await EndChildAsync(await ResolveChildAsync(parentId, item.id), "finish");

        await WaitForInstanceStateAsync(TimedParent, parentId, "spf-collected", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(10)); // past the 8 s timer
        Assert.Equal(("spf-collected", "C"), await GetInstanceStateAsync(TimedParent, parentId));
        var history = await TransitionIdsAsync(TimedParent, parentId);
        Assert.Equal(1, history.Count(t => t == "all-done"));
        Assert.DoesNotContain("give-up", history);
    }

    [Fact]
    public async Task AGateWhoseTimerFiresFirst_IsLeft_AndLaterEndsChangeNothing()
    {
        var items = Items(2);
        var parentId = await StartAsync(TimedParent, new { items, expected = items.Count, giveUpSeconds = 3 });
        await WaitForInstanceStateAsync(TimedParent, parentId, "spf-timed-out", timeout: GateTimeout);
        var before = await TransitionIdsAsync(TimedParent, parentId);

        foreach (var item in items)
            await EndChildAsync(await ResolveChildAsync(parentId, item.id), "finish");
        foreach (var item in items)
            await WaitForInstanceStateAsync(Child, await ResolveChildAsync(parentId, item.id), "spf-finished", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(("spf-timed-out", "C"), await GetInstanceStateAsync(TimedParent, parentId));
        Assert.Equal(before, await TransitionIdsAsync(TimedParent, parentId));
    }

    [Fact]
    public async Task ChildrenEndingWhileTheParentRestsElsewhere_OpenTheGateWhenItArrives()
    {
        // The parent waits in an S SubFlow (spf-holder) while every child ends: those ends are settled (the parent's
        // state does not wait on them). Released, the parent enters the gate, whose own entry counts them — it opens.
        var items = Items(3);
        var parentId = await StartAsync(DetourParent, new { items, expected = items.Count });
        await WaitForInstanceStateAsync(DetourParent, parentId, "spf-holding", timeout: GateTimeout);

        var children = new List<string>();
        foreach (var item in items)
            children.Add(await ResolveChildAsync(parentId, item.id));
        foreach (var child in children)
            await EndChildAsync(child, "finish");
        foreach (var child in children)
            await WaitForInstanceStateAsync(Child, child, "spf-finished", timeout: GateTimeout);
        Assert.Equal("spf-holding", (await GetInstanceStateAsync(DetourParent, parentId)).State);

        // `release` is the holder's transition; the parent forwards it to its active S SubFlow.
        await SubmitAsync(DetourParent, parentId, "release");

        await WaitForInstanceStateAsync(DetourParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(DetourParent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task AnEndOfAFlowTheGateDoesNotList_WakesNothing_AndUpdateDataOpensTheGate()
    {
        // The gate counts every child but is woken only by spf-child. When the last child to end is an
        // spf-other-child, nothing re-evaluates the gate: it stays shut until something else does — here the
        // documented workaround, an updateData on the parent.
        var items = new[] { new { id = "c1", flow = Child }, new { id = "c2", flow = OtherChild } }.ToList();
        var parentId = await StartAsync(AllChildrenParent, new { items, expected = items.Count });
        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-waiting", timeout: GateTimeout);
        var listed = await ResolveChildAsync(parentId, "c1");
        var unlisted = await ResolveChildAsync(parentId, "c2", OtherChild);

        await EndChildAsync(listed, "finish");
        await WaitForInstanceStateAsync(Child, listed, "spf-finished", timeout: GateTimeout);
        await EndChildAsync(unlisted, "finish", OtherChild);
        await WaitForInstanceStateAsync(OtherChild, unlisted, "spf-finished", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal("spf-waiting", (await GetInstanceStateAsync(AllChildrenParent, parentId)).State);

        await SubmitAsync(AllChildrenParent, parentId, "spf-update", new { nudge = true });

        await WaitForInstanceStateAsync(AllChildrenParent, parentId, "spf-collected", timeout: GateTimeout);
        Assert.Equal(1, (await TransitionIdsAsync(AllChildrenParent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task AGateRuleThatThrows_KeepsTheGateShut_AndNeverFaultsTheParent()
    {
        // The rule throws on the evaluation a child's end triggers. A throwing condition counts as "not satisfied"
        // (log 10270 Condition script failed), as on any automatic transition: the gate stays shut, no incident, the
        // parent is not faulted — and it can still be cancelled.
        var (parentId, children) = await StartAndSpawnAsync(ThrowingParent, 2);

        foreach (var child in children)
            await EndChildAsync(child, "finish");
        foreach (var child in children)
            await WaitForInstanceStateAsync(Child, child, "spf-finished", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.Equal(("spf-waiting", "B"), await GetInstanceStateAsync(ThrowingParent, parentId));
        Assert.DoesNotContain("all-done", await TransitionIdsAsync(ThrowingParent, parentId));

        await SubmitAsync(ThrowingParent, parentId, "cancel");
        await WaitForInstanceStateAsync(ThrowingParent, parentId, "spf-cancelled", timeout: GateTimeout);
    }

    [Fact]
    public async Task AGateInsideASubFlowChild_Opens_AndResumesItsGrandparent()
    {
        // spf-grandparent runs spf-parent as an S SubFlow: the gate and its SubProcess children belong to a SubFlow
        // child. The last child's end opens that gate; the SubFlow child finishes and its grandparent resumes.
        var items = Items(2);
        var grandparentId = await StartAsync(Grandparent, new { items, expected = items.Count });
        var parentId = await ResolveActiveSubFlowAsync(Grandparent, grandparentId);
        await WaitForInstanceStateAsync(Parent, parentId, "spf-waiting", timeout: GateTimeout);

        foreach (var item in items)
            await EndChildAsync(await ResolveChildAsync(parentId, item.id), "finish");

        await WaitForInstanceStateAsync(Grandparent, grandparentId, "spf-done", timeout: GateTimeout);
        Assert.Equal(("spf-collected", "C"), await GetInstanceStateAsync(Parent, parentId));
        Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
    }

    // ── operations that race a wake ─────────────────────────────────────────

    [Fact]
    public async Task CancellingTheParkedParent_CascadesToItsChildren_AndTheirEndsWakeNothing()
    {
        // The cancel takes the parked parent over and cascades to its SubProcess children (as before #1259). Their
        // cancelled ends reach a parent that has ended: settled, nothing evaluated, the parent stays cancelled.
        var (parentId, children) = await StartAndSpawnAsync(Parent, 2);

        await SubmitAsync(Parent, parentId, "cancel");
        await WaitForInstanceStateAsync(Parent, parentId, "spf-cancelled", timeout: GateTimeout);
        foreach (var child in children)
            await WaitForInstanceStateAsync(Child, child, "spf-cancelled", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(("spf-cancelled", "C"), await GetInstanceStateAsync(Parent, parentId));
        Assert.DoesNotContain("all-done", await TransitionIdsAsync(Parent, parentId));
    }

    [Fact]
    public async Task ACancelRacingTheLastEnd_LeavesEachParentInOneConsistentEnd()
    {
        // Per parent, the cancel and the last child's end are sent at the same moment. Whichever wins, the parent
        // ends once — collected by all-done or cancelled — never faulted, never stuck, all-done at most once.
        const int parents = 6;
        var started = await Task.WhenAll(Enumerable.Range(0, parents).Select(_ => StartAndSpawnAsync(Parent, 2)));
        foreach (var (_, children) in started)
            await EndChildAsync(children[0], "finish");
        foreach (var (_, children) in started)
            await WaitForInstanceStateAsync(Child, children[0], "spf-finished", timeout: GateTimeout);

        await Task.WhenAll(started.SelectMany(p => new[]
        {
            RunAsync(Parent, p.ParentId, "cancel"),
            RunAsync(Child, p.Children[1], "finish")
        }));

        foreach (var (parentId, _) in started)
        {
            await WaitUntilAsync(async () =>
                    (await GetInstanceStateAsync(Parent, parentId)).State is "spf-collected" or "spf-cancelled",
                $"{parentId} never ended — {await DescribeAsync(Parent, parentId)}", GateTimeout);
            var (state, status) = await GetInstanceStateAsync(Parent, parentId);
            Assert.Equal("C", status);
            var history = await TransitionIdsAsync(Parent, parentId);
            Assert.True(history.Count(t => t == "all-done") <= 1, $"{parentId}: {string.Join(",", history)}");
            if (state == "spf-collected")
                Assert.Equal(1, history.Count(t => t == "all-done"));
        }
    }

    [Fact]
    public async Task UpdateDataRacingTheEnds_OpensTheGateExactlyOnce()
    {
        // updateData re-evaluates the gate too and hands its winner off through its own claim; with the children's
        // wakes racing it, exactly one of them may open the gate.
        const int count = 6;
        var (parentId, children) = await StartAndSpawnAsync(Parent, count);

        var ends = children.Select(child => RunAsync(Child, child, "finish"));
        var updates = Enumerable.Range(0, count).Select(i => RunAsync(Parent, parentId, "spf-update", new { nudge = i }));
        var statuses = await Task.WhenAll(ends.Concat(updates));
        Assert.All(statuses, status => Assert.True((int)status < 500, $"a request failed with {(int)status}"));

        await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
    }

    [Fact]
    public async Task ManyParentsWithManyChildren_EachOpenExactlyOnce()
    {
        const int parents = 6;
        const int perParent = 8;
        var started = await Task.WhenAll(Enumerable.Range(0, parents).Select(_ => StartAndSpawnAsync(Parent, perParent)));

        var statuses = await Task.WhenAll(started.SelectMany(p => p.Children).Select(child => RunAsync(Child, child, "finish")));
        Assert.All(statuses, status => Assert.True((int)status < 400, $"a finish was refused with {(int)status}"));

        foreach (var (parentId, _) in started)
        {
            await WaitForInstanceStateAsync(Parent, parentId, "spf-collected", timeout: GateTimeout);
            Assert.Equal(1, (await TransitionIdsAsync(Parent, parentId)).Count(t => t == "all-done"));
        }
    }

    // ── authoring the publish refuses ───────────────────────────────────────

    [Theory]
    [InlineData("no-automatic-transition")]
    [InlineData("blank-key")]
    [InlineData("repeated-key")]
    public async Task APublishWithAMalformedWakeDeclaration_IsRefused(string defect)
    {
        var path = Path.Combine(RepoRoot(), "core", "Workflows", "subprocess-fan-in-lab", "spf-mixed-parent.json");
        var definition = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        definition["key"] = $"spf-invalid-{defect}";
        definition["version"] = $"1.0.{DateTime.UtcNow:HHmmssfff}";
        var gate = definition["attributes"]!["states"]!.AsArray()
            .Single(s => s!["key"]!.GetValue<string>() == "spf-waiting")!.AsObject();
        switch (defect)
        {
            case "no-automatic-transition":
                gate["transitions"] = new JsonArray(gate["transitions"]!.AsArray()
                    .Where(t => t!["triggerType"]!.GetValue<int>() != 1).Select(t => t!.DeepClone()).ToArray());
                break;
            case "blank-key":
                gate["wakeOnSubProcessEnd"] = new JsonArray("spf-child", " ");
                break;
            default:
                gate["wakeOnSubProcessEnd"] = new JsonArray("spf-child", "spf-child");
                break;
        }

        var (status, body) = await SendRawJsonAsync(
            HttpMethod.Post, "api/v1/definitions/publish", definition.ToJsonString(), Headers());

        Assert.True(status == HttpStatusCode.BadRequest, $"publish answered {(int)status}: {body}");
        Assert.Contains("wakeOnSubProcessEnd", body);
    }

    // ── plumbing ────────────────────────────────────────────────────────────

    /// <summary>Ends a child through a SYNC transition: its end is relayed at once and the parent woken inside the relay.</summary>
    private async Task EndChildSyncAsync(string childFlow, string childId, string how)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Patch,
            $"api/v1/core/workflows/{childFlow}/instances/{childId}/transitions/{how}?sync=true", new { }, Headers());
        Assert.True((int)status < 400, $"sync {how} on {childId} was refused with {(int)status}: {body}");
    }

    /// <summary>The instance id of <paramref name="workflow"/>'s active S SubFlow, from its state function; waits for it.</summary>
    private async Task<string> ResolveActiveSubFlowAsync(string workflow, string instanceId)
    {
        string? id = null;
        await WaitUntilAsync(async () =>
        {
            var (status, body) = await SendRawAsync(HttpMethod.Get,
                $"api/v1/core/workflows/{workflow}/instances/{instanceId}/functions/state", headers: Headers());
            if (status != HttpStatusCode.OK) return false;
            id = JsonDocument.Parse(body).RootElement.GetProperty("activeCorrelations").EnumerateArray()
                .Where(c => c.GetProperty("subFlowType").GetString() == "S")
                .Select(c => c.GetProperty("subFlowInstanceId").GetString())
                .FirstOrDefault();
            return !string.IsNullOrEmpty(id);
        }, $"{workflow}/{instanceId} never showed an active SubFlow", GateTimeout);
        return id!;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "vnext.config.json"))) return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("vnext.config.json not found above the test binaries");
    }
}
