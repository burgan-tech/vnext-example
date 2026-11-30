using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.RoleMatrixLab;

/// <summary>
/// <c>x-masking</c> declared on properties INSIDE an array's <c>items</c> (vnext#1261). Flow <c>role-matrix-items-mask</c>,
/// master schema <c>role-matrix-items-mask-master</c> 1.0.0:
/// <code>
/// caseRef                         unguarded control
/// cards[]                         unguarded array of objects
///   holder                        unguarded
///   pan                           mask keepLast 4, allow-only exemption: auditor
///   history[].ref                 replace "***", no exemption          (depth 2)
/// phones[]                        scalar items, mask keepFirst 2, no exemption (rule key = the array's own path)
/// mirroredCards[]                 unguarded — what the mirror transition's Get* task was served
/// </code>
/// Every element is masked on every read surface; the stored values never change (the auditor reads <c>pan</c> in clear).
/// A runtime without the fix refuses this schema at publish (x-masking under <c>items</c> failed closed there), so on it
/// the whole class is red.
/// <para>
/// The arrays are seeded by a start TASK (<c>ItemsMaskSeedMapping</c>) by design, not the start body; the write guard does
/// not run on a start (no stored data), so the choice does not depend on it.
/// </para>
/// </summary>
public class SchemaFieldArrayItemsMaskingTests : SchemaFieldArrayItemsTestBase
{
    private const string Flow = "role-matrix-items-mask";
    private const string Replaced = "***";

    private static readonly string[] Holders = ["Ayşe Yılmaz", "Mehmet Kaya"];
    private static readonly string[] Pans = ["4111111111111111", "5500000000000004"];
    private static readonly string[][] Refs = [["hist-ref-1a", "hist-ref-1b"], ["hist-ref-2a"]];
    private static readonly string[] Phones = ["05321234567", "+905559876543"];

    /// <summary><c>mask keepLast 4</c>: every other character becomes <c>*</c>, the length is kept.</summary>
    private static string KeepLast(string value, int keep) => new string('*', value.Length - keep) + value[^keep..];

    /// <summary><c>mask keepFirst 2</c>.</summary>
    private static string KeepFirst(string value, int keep) => value[..keep] + new string('*', value.Length - keep);

    public SchemaFieldArrayItemsMaskingTests(VNextTestEnvironment environment) : base(environment) { }

    // ── 1. data function ─────────────────────────────────────────────────────

    /// <summary>
    /// Every <c>cards[i].pan</c> is masked (same length, last 4 kept) except for the auditor; every
    /// <c>history[j].ref</c> is <c>***</c> and every <c>phones[k]</c> keeps its first 2 characters — for the auditor too
    /// (no exemption on either). Unguarded <c>holder</c> is raw, counts and order are unchanged.
    /// </summary>
    [Theory]
    [InlineData(Viewer, false)]
    [InlineData(Approver, false)]
    [InlineData(NoRole, false)]
    [InlineData("morph-idm.audtor", false)]
    [InlineData(Auditor, true)]
    public async Task TheDataFunction_MasksItemFieldsOnEveryElement_PerCaller(string? roles, bool panInClear)
    {
        var (id, _) = await StartMaskAsync("rmim-data");

        AssertCards(await DataAsync(Flow, id, roles), panInClear, Who(roles));
    }

    /// <summary>No raw masked value appears anywhere in a viewer's body; the auditor's body carries the PANs only.</summary>
    [Fact]
    public async Task TheDataFunction_ServesNoRawMaskedItemValue()
    {
        var (id, _) = await StartMaskAsync("rmim-leak");

        var viewer = await DataRawAsync(Flow, id, Viewer);
        foreach (var value in Pans.Concat(Refs.SelectMany(r => r)).Concat(Phones))
            Assert.DoesNotContain(value, viewer);

        var auditor = await DataRawAsync(Flow, id, Auditor);
        foreach (var pan in Pans)
            Assert.Contains(pan, auditor);
        foreach (var value in Refs.SelectMany(r => r).Concat(Phones))
            Assert.DoesNotContain(value, auditor);
    }

    // ── 2. instance GET and list ─────────────────────────────────────────────

    [Theory]
    [InlineData(Viewer, false)]
    [InlineData(Auditor, true)]
    public async Task InstanceGetAndList_MaskItemFieldsOnEveryElement(string roles, bool panInClear)
    {
        var (id, key) = await StartMaskAsync("rmim-surfaces");

        AssertCards(await InstanceAttributesAsync(Flow, id, roles), panInClear, $"GET as {roles}");
        AssertCards(await ListedAttributesAsync(Flow, id, key, roles), panInClear, $"list as {roles}");
    }

    // ── 3. Get* task ─────────────────────────────────────────────────────────

    /// <summary>
    /// The header-less GetInstanceData task reads as its caller: driven by a viewer, <c>mirroredCards</c> holds the masked
    /// values (and, being unguarded, serves them verbatim to the auditor afterwards); driven by the auditor, <c>pan</c> in
    /// clear and <c>ref</c> still <c>***</c>.
    /// </summary>
    [Theory]
    [InlineData(Viewer, false)]
    [InlineData(Auditor, true)]
    public async Task AGetInstanceDataTaskWithoutHeaders_CopiesTheItemsAsItsCallerIsServedThem(string roles, bool panInClear)
    {
        var (id, _) = await StartMaskAsync("rmim-mirror");

        await RunAcceptedAsync(Flow, id, "mirror", new { }, roles);
        await AssertNotFaultedAsync(Flow, id, Auditor);

        var attributes = await DataAsync(Flow, id, Auditor);
        var mirrored = ArrayAt(attributes, "mirroredCards");
        AssertCardElements(mirrored, panInClear, $"mirroredCards after mirror as {roles}");

        // The stored cards are untouched: the auditor still reads them as before.
        AssertCards(attributes, panInClear: true, "auditor after mirror");
    }

    // ── 4. write guard ───────────────────────────────────────────────────────

    /// <summary>
    /// <c>cards</c> carries an item path masked for the caller — <c>pan</c> for the viewer, and <c>history[].ref</c> for
    /// EVERY caller (no exemption) — so a direct merge of it is refused for the auditor as well: accepting it would store
    /// the masks or erase the history refs on every element.
    /// </summary>
    [Theory]
    [InlineData(Viewer)]
    [InlineData(Auditor)]
    public async Task TheWriteGuard_RefusesACardsArray_ForEveryCaller(string roles)
    {
        var (id, _) = await StartMaskAsync("rmim-guard-cards");

        await AssertRefusedByTheWriteGuardAsync(Flow, id, "edit-cards",
            new { cards = new[] { new { holder = "edited", pan = "4000000000000002" } } }, roles);

        AssertCards(await DataAsync(Flow, id, Auditor), panInClear: true, "auditor after the refusal");
    }

    /// <summary><c>phones</c> is a masked scalar array with no exemption: nobody may replace it through a direct merge.</summary>
    [Theory]
    [InlineData(Viewer)]
    [InlineData(Auditor)]
    public async Task TheWriteGuard_RefusesAPhonesArray_ForEveryCaller(string roles)
    {
        var (id, _) = await StartMaskAsync("rmim-guard-phones");

        await AssertRefusedByTheWriteGuardAsync(Flow, id, "edit-cards", new { phones = new[] { "05000000000" } }, roles);

        AssertCards(await DataAsync(Flow, id, Auditor), panInClear: true, "auditor after the refusal");
    }

    [Fact]
    public async Task TheWriteGuard_AcceptsABodyWithNeitherArray()
    {
        var (id, _) = await StartMaskAsync("rmim-noarray");
        var edited = $"edited-{Guid.NewGuid():N}"[..20];

        await PatchSyncAcceptedAsync(Flow, id, "edit-cards", new { caseRef = edited }, Viewer);

        var attributes = await DataAsync(Flow, id, Auditor);
        Assert.Equal(edited, Str(attributes, "caseRef"));
        AssertCards(attributes, panInClear: true, "auditor after the viewer's caseRef edit");
    }

    // ── 5. list grouping / aggregation ───────────────────────────────────────
    // Syntax as in RowSecurityLab CallerFilterAndGroupingTests (G-2, string route): `groupBy` is its own query parameter,
    // {"fields":[…],"aggregations":{…}}, next to a plain filter; aggregations nest inside groupBy (vnext
    // docs/runtime/instance-filtering-and-queries.md § "List queries"). The filter scopes the list to this case's key.

    /// <summary>
    /// A group key is served to the caller unfiltered: grouping by the whole <c>cards</c> array would return the stored
    /// array JSON — raw PANs included — as the key. An ancestor of a masked item path cannot be grouped on (400), and no
    /// raw PAN may be in the answer. Without the fix this is 200 with the raw array as the group name: red on both counts.
    /// </summary>
    [Fact]
    public async Task GroupingTheListByAnArrayWithMaskedItems_IsRefused()
    {
        var (_, key) = await StartMaskAsync("rmim-groupby");

        var (status, raw) = await GroupedListAsync(Flow, key, """{"fields":["attributes.cards"],"aggregations":{"count":true}}""", Viewer);

        var leaked = Pans.Where(pan => raw.Contains(pan, StringComparison.Ordinal)).ToArray();
        Assert.True(status == HttpStatusCode.BadRequest && leaked.Length == 0,
            $"grouping by attributes.cards answered {(int)status} (expected 400); raw PANs in the body: [{string.Join(", ", leaked)}]: {raw}");
    }

    /// <summary>An aggregate over a masked item field would compute over the stored raw values: refused (400).</summary>
    [Theory]
    [InlineData("max")]
    [InlineData("min")]
    public async Task AggregatingAMaskedItemField_IsRefused(string aggregate)
    {
        var (_, key) = await StartMaskAsync("rmim-aggregate");

        var (status, raw) = await GroupedListAsync(Flow, key,
            $$$"""{"fields":["attributes.caseRef"],"aggregations":{"count":true,"{{{aggregate}}}":"attributes.cards.pan"}}""", Viewer);

        Assert.True(status == HttpStatusCode.BadRequest, $"{aggregate}(attributes.cards.pan) answered {(int)status} (expected 400): {raw}");
        foreach (var pan in Pans)
            Assert.DoesNotContain(pan, raw);
    }

    /// <summary>Control: grouping by the unprotected top-level <c>caseRef</c> of the same flow still answers 200 with one group.</summary>
    [Fact]
    public async Task GroupingByASiblingTopLevelField_StillWorks()
    {
        var caseRef = $"rmim-group-ok-{Guid.NewGuid():N}"[..24];
        var (_, key) = await StartKeyedAsync(Flow, "rmim-group-ok", new { caseRef }, Auditor);

        var (status, raw) = await GroupedListAsync(Flow, key, """{"fields":["attributes.caseRef"],"aggregations":{"count":true}}""", Viewer);

        Assert.True(status == HttpStatusCode.OK, $"grouping by attributes.caseRef answered {(int)status}: {raw}");
        using var doc = JsonDocument.Parse(raw);
        var group = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(caseRef, group.GetProperty("name").GetString());
        Assert.Equal(1L, group.GetProperty("count").GetInt64());
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>Starts a case; the start task seeds <c>cards</c> and <c>phones</c> in clear.</summary>
    private Task<(string Id, string Key)> StartMaskAsync(string tag) =>
        StartKeyedAsync(Flow, tag, new { caseRef = $"{tag}-{Guid.NewGuid():N}"[..24] }, Auditor);

    private static void AssertCards(JsonElement attributes, bool panInClear, string who)
    {
        AssertCardElements(ArrayAt(attributes, "cards"), panInClear, who);

        var phones = Strings(ArrayAt(attributes, "phones"));
        Assert.Equal(Phones.Select(p => KeepFirst(p, 2)).ToArray(), phones);
    }

    private static void AssertCardElements(JsonElement cards, bool panInClear, string who)
    {
        Assert.True(cards.GetArrayLength() == Pans.Length, $"{who}: {cards.GetArrayLength()} cards: {cards}");
        for (var i = 0; i < Pans.Length; i++)
        {
            var card = cards[i];
            Assert.Equal(Holders[i], Str(card, "holder"));
            Assert.True((panInClear ? Pans[i] : KeepLast(Pans[i], 4)) == Str(card, "pan"),
                $"{who}: cards[{i}].pan expected {(panInClear ? "in clear" : "masked keepLast 4")}: {card}");

            var history = ArrayAt(card, "history");
            Assert.True(history.GetArrayLength() == Refs[i].Length, $"{who}: cards[{i}].history has {history.GetArrayLength()} elements: {history}");
            for (var j = 0; j < Refs[i].Length; j++)
                Assert.True(Str(history[j], "ref") == Replaced, $"{who}: cards[{i}].history[{j}].ref is not '{Replaced}': {history[j]}");
        }
    }
}
