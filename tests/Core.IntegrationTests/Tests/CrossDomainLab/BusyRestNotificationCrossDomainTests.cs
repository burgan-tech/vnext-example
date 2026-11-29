using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.CrossDomainLab;

/// <summary>
/// N1 of the subflow-transition-cost council (2026-11-29): does a parent learn the state its SubFlow
/// child rests in when the child is born resting in Busy?
/// <para>
/// The child's start transition targets its initial state <c>held</c>, a Busy-subtype state. The start
/// hop therefore has no Busy → Active flip and its settlement publishes nothing, so the creation-time
/// <c>sub:state-changed</c> (outbox, Inbox-delivered) is the parent's only notification of <c>held</c>.
/// The parent's own projection (<c>metadata.effectiveState</c> of its instance GET; the state function
/// descends and would hide it) must move to <c>held</c>.
/// </para>
/// <para>
/// The same-domain twin (core → core) is the control: there the notification is delivered by the
/// parent's own Inbox. The cross-domain case (core → partner) is the suspected gap: the event is
/// published on the partner's topic and carries the parent's domain.
/// </para>
/// </summary>
[Collection("VNextIntegration")]
public class BusyRestNotificationCrossDomainTests : CrossDomainLabTestBase, IClassFixture<CrossDomainLabFixture>
{
    private const string HeldState = "held";

    public BusyRestNotificationCrossDomainTests(VNextTestEnvironment environment, CrossDomainLabFixture lab)
        : base(environment, lab) { }

    /// <summary>N1-01 (control): core parent → core child resting in Busy.</summary>
    [SkippableFact]
    public Task SameDomainChildBornInBusy_ParentProjectsItsState() =>
        AssertParentProjectsHeldAsync("de-busy-parent", "de-busy-child", crossDomain: false);

    /// <summary>N1-02: core parent → partner child resting in Busy.</summary>
    [SkippableFact]
    public Task CrossDomainChildBornInBusy_ParentProjectsItsState()
    {
        RequirePartner();
        return AssertParentProjectsHeldAsync("de-xd-busy-parent", "de-xd-busy-child", crossDomain: true);
    }

    private async Task AssertParentProjectsHeldAsync(string parent, string child, bool crossDomain)
    {
        var parentId = await StartAsync(parent, new { testId = NewTestId("n1-busy") });

        string? childId = null;
        await WaitUntilAsync(async () => (await GetActiveSubflowsAsync(parent, parentId)).TryGetValue(child, out childId),
            $"{parent}/{parentId} never opened its {child} SubFlow", TimeSpan.FromSeconds(60));

        // The child itself must be resting in `held` (Busy) — otherwise the probe proves nothing.
        await WaitUntilAsync(async () =>
        {
            var (state, status) = crossDomain
                ? await PartnerStateAsync(child, childId!)
                : await GetInstanceStateAsync(child, childId!);
            return state == HeldState && status == "B";
        }, $"{child}/{childId} never rested in '{HeldState}' (Busy)", TimeSpan.FromSeconds(60));

        string? effective = null;
        try
        {
            await WaitUntilAsync(async () => (effective = await ParentEffectiveStateAsync(parent, parentId)) == HeldState,
                "parent never projected the child's state", TimeSpan.FromSeconds(30));
        }
        catch (Exception) when (effective is not null)
        {
            Assert.Fail($"{parent}/{parentId} projects effectiveState '{effective}', not the {(crossDomain ? "partner" : "core")} " +
                        $"child's '{HeldState}' 30 s after the child rested in it: the creation-time sub:state-changed never reached it.");
        }
    }

    private async Task<string?> ParentEffectiveStateAsync(string parent, string parentId)
    {
        var response = await Api.GetInstanceAsync(parent, parentId, Headers());
        return response.Body.TryGetProperty("metadata", out var metadata)
               && metadata.TryGetProperty("effectiveState", out var effective)
               && effective.ValueKind == JsonValueKind.String
            ? effective.GetString()
            : null;
    }

    private async Task<(string State, string Status)> PartnerStateAsync(string child, string childId)
    {
        var (http, state, status, _) = await GetPartnerInstanceAsync(child, childId);
        return (int)http >= 400 ? ("", "") : (state, status);
    }
}
