using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.RoleMatrixLab;

/// <summary>
/// <c>x-encryption</c> declared on properties INSIDE an array's <c>items</c> (vnext#1261). Flow
/// <c>role-matrix-items-encrypt</c>, master schema <c>role-matrix-items-encrypt-master</c> 1.0.0:
/// <code>
/// caseRef                         unguarded control
/// ids[]                           unguarded array of objects, 3 elements — 0 and 2 share the same ssn plaintext
///   label                         unguarded
///   ssn                           encrypt, allow-only exemption: auditor
///   ref                           hash (applied on write, no exemption)
/// codes[]                         scalar items, encrypt, exemption: auditor
/// mirroredIds[]                   what the mirror transition's Get* task was served, recorded with markers
/// </code>
/// Every element's value is stored as its OWN token (distinct even for equal plaintexts) or digest. The auditor reads every
/// element in clear; every other caller reads each element's stored token. A client may send the array back with the
/// tokens and digests it read — at shifted positions too — but not a stored value more often than it is stored under that
/// field, nor a token from another field (400 <c>Instance:100041</c>, before admission). The write guard
/// (<c>Instance:100056</c>) does not fire here: items that carry only <c>x-encryption</c> round-trip.
/// <para>
/// Seeded through the START BODY by the auditor: a start has no stored data, so neither the guard nor the echo rule has
/// anything to protect. A runtime without the fix refuses this schema at publish: there the whole class is red.
/// </para>
/// </summary>
public class SchemaFieldArrayItemsEncryptionTests : SchemaFieldArrayItemsTestBase
{
    private const string Flow = "role-matrix-items-encrypt";
    private const string TokenPrefix = "ENCRYPTED:AES256:";
    private const string DigestPrefix = "HASHED:SHA256:";
    private const string ReservedValueCode = "Instance:100041";

    private static readonly string[] Labels = ["id-0", "id-1", "id-2"];
    private static readonly string[] Ssns = ["23456789012", "34567890123", "23456789012"]; // 0 and 2 equal on purpose
    private static readonly string[] Refs = ["ref-plain-0", "ref-plain-1", "ref-plain-2"];
    private static readonly string[] Codes = ["code-alpha-1111", "code-beta-2222"];

    public SchemaFieldArrayItemsEncryptionTests(VNextTestEnvironment environment) : base(environment) { }

    // ── read surfaces ────────────────────────────────────────────────────────

    /// <summary>The exempt auditor reads every <c>ssn</c> and <c>codes</c> element in clear; every <c>ref</c> is a digest.</summary>
    [Fact]
    public async Task TheExemptRole_ReadsEveryElementInClear_AndEveryRefAsADigest()
    {
        var (id, _) = await StartEncryptAsync("rmie-auditor");

        var attributes = await DataAsync(Flow, id, Auditor);

        AssertIdsInClear(attributes, Labels, Ssns, "auditor");
        Assert.Equal(Codes, Strings(ArrayAt(attributes, "codes")));

        var raw = await DataRawAsync(Flow, id, Auditor);
        foreach (var value in Refs)
            Assert.DoesNotContain(value, raw); // hashed on write: the raw value exists nowhere
    }

    /// <summary>
    /// Every non-exempt caller reads each element's own stored token — five tokens, all distinct, although elements 0
    /// and 2 hold the same plaintext — the digests, and the plain labels; no raw value is anywhere in the body.
    /// </summary>
    [Theory]
    [InlineData(Viewer)]
    [InlineData(NoRole)]
    [InlineData("morph-idm.audtor")]
    public async Task EveryOtherCaller_ReadsEachElementsOwnToken_DistinctEvenForEqualPlaintexts(string? roles)
    {
        var (id, _) = await StartEncryptAsync("rmie-viewer");

        AssertTokens(await DataAsync(Flow, id, roles), Who(roles));

        var raw = await DataRawAsync(Flow, id, roles);
        foreach (var value in Ssns.Concat(Codes).Concat(Refs))
            Assert.DoesNotContain(value, raw);
    }

    [Fact]
    public async Task TheInstanceGet_ServesTokensToAViewer_AndPlaintextToTheAuditor()
    {
        var (id, _) = await StartEncryptAsync("rmie-get");

        AssertTokens(await InstanceAttributesAsync(Flow, id, Viewer), "GET as viewer");
        AssertIdsInClear(await InstanceAttributesAsync(Flow, id, Auditor), Labels, Ssns, "GET as auditor");
    }

    // ── writes: echo ─────────────────────────────────────────────────────────

    /// <summary>
    /// A viewer sends <c>ids</c> back exactly as it read it (tokens and digests): accepted — the write guard does not fire
    /// for items that only carry <c>x-encryption</c> — and nothing changes for the auditor.
    /// </summary>
    [Fact]
    public async Task AViewerSendingTheArrayBackAsRead_IsAccepted_AndChangesNothing()
    {
        var (id, _) = await StartEncryptAsync("rmie-echo");
        var digestsBefore = Digests(await DataAsync(Flow, id, Auditor));
        var asRead = ArrayAt(await DataAsync(Flow, id, Viewer), "ids");

        await PatchSyncAcceptedAsync(Flow, id, "edit-ids", new { ids = asRead }, Viewer);

        var after = await DataAsync(Flow, id, Auditor);
        AssertIdsInClear(after, Labels, Ssns, "auditor after the echo");
        Assert.Equal(digestsBefore, Digests(after));
    }

    /// <summary>
    /// The same tokens at swapped positions (a client reordering the list) are accepted; the auditor reads the plaintexts
    /// — and the digests — in the new order.
    /// </summary>
    [Fact]
    public async Task AViewerSendingTheArrayBackReordered_IsAccepted_AndTheAuditorReadsTheNewOrder()
    {
        var (id, _) = await StartEncryptAsync("rmie-reorder");
        var digestsBefore = Digests(await DataAsync(Flow, id, Auditor));
        var read = ArrayAt(await DataAsync(Flow, id, Viewer), "ids");
        var reordered = new[] { read[1], read[0], read[2] };

        await PatchSyncAcceptedAsync(Flow, id, "edit-ids", new { ids = reordered }, Viewer);

        var after = await DataAsync(Flow, id, Auditor);
        AssertIdsInClear(after, [Labels[1], Labels[0], Labels[2]], [Ssns[1], Ssns[0], Ssns[2]], "auditor after the reorder");
        Assert.Equal(new[] { digestsBefore[1], digestsBefore[0], digestsBefore[2] }, Digests(after));
    }

    /// <summary>
    /// A stored token may come back at most as often as it is stored under its field: element 1's token copied into a
    /// fourth element would multiply a value the viewer cannot read. Refused before admission; nothing changes.
    /// </summary>
    [Fact]
    public async Task DuplicatingAStoredTokenIntoAnExtraElement_IsRefused()
    {
        var (id, _) = await StartEncryptAsync("rmie-dup");
        var read = ArrayAt(await DataAsync(Flow, id, Viewer), "ids");
        var token = Str(read[1], "ssn")!;
        var body = new { ids = new object[] { read[0], read[1], read[2], new { label = "dup", ssn = token } } };

        await AssertRefusedByTheWriteGuardAsync(Flow, id, "edit-ids", body, Viewer, ReservedValueCode);

        AssertIdsInClear(await DataAsync(Flow, id, Auditor), Labels, Ssns, "auditor after the refusal");
    }

    /// <summary>A token stored under another field (<c>codes</c>) planted into <c>ids[0].ssn</c> is not an echo: refused.</summary>
    [Fact]
    public async Task ATokenFromAnotherField_IsRefused()
    {
        var (id, _) = await StartEncryptAsync("rmie-foreign");
        var viewer = await DataAsync(Flow, id, Viewer);
        var read = ArrayAt(viewer, "ids");
        var codeToken = Strings(ArrayAt(viewer, "codes"))[0];
        Assert.StartsWith(TokenPrefix, codeToken);
        var body = new
        {
            ids = new object[]
            {
                new { label = Str(read[0], "label"), ssn = codeToken, @ref = Str(read[0], "ref") },
                read[1],
                read[2]
            }
        };

        await AssertRefusedByTheWriteGuardAsync(Flow, id, "edit-ids", body, Viewer, ReservedValueCode);

        AssertIdsInClear(await DataAsync(Flow, id, Auditor), Labels, Ssns, "auditor after the refusal");
    }

    /// <summary>
    /// <c>drop-first</c>'s mapping returns the STORED array minus its first element: every remaining token and digest moves
    /// one position up. The funnel accepts them from a mapping under the same field, and they still open: the auditor
    /// reads the former elements 1 and 2.
    /// </summary>
    [Fact]
    public async Task AMappingThatDropsTheFirstElement_ShiftsTheTokens_AndTheyStillOpen()
    {
        var (id, _) = await StartEncryptAsync("rmie-drop");
        var digestsBefore = Digests(await DataAsync(Flow, id, Auditor));

        await PatchSyncAcceptedAsync(Flow, id, "drop-first", new { }, Auditor);

        var after = await DataAsync(Flow, id, Auditor);
        AssertIdsInClear(after, [Labels[1], Labels[2]], [Ssns[1], Ssns[2]], "auditor after drop-first");
        Assert.Equal(new[] { digestsBefore[1], digestsBefore[2] }, Digests(after));
    }

    // ── list query ───────────────────────────────────────────────────────────

    /// <summary>
    /// A group key is served unfiltered and the column holds ciphertext: grouping by the array that carries the encrypted
    /// item field is refused (400) — for the auditor too — and no plaintext is in the answer.
    /// </summary>
    [Fact]
    public async Task GroupingTheListByTheEncryptedArray_IsRefused()
    {
        var (_, key) = await StartEncryptAsync("rmie-groupby");

        var (status, raw) = await GroupedListAsync(Flow, key, """{"fields":["attributes.ids"],"aggregations":{"count":true}}""", Auditor);

        Assert.True(status == HttpStatusCode.BadRequest, $"grouping by attributes.ids answered {(int)status} (expected 400): {raw}");
        foreach (var ssn in Ssns)
            Assert.DoesNotContain(ssn, raw);
    }

    // ── Get* task ────────────────────────────────────────────────────────────

    /// <summary>
    /// The header-less GetInstanceData task reads as its caller: driven by a viewer it is served every element's token
    /// (recorded as <c>&lt;token&gt;</c> — a token may not be written to another field), driven by the auditor the
    /// plaintexts. <c>ref</c> is a digest either way.
    /// </summary>
    [Theory]
    [InlineData(Viewer, false)]
    [InlineData(Auditor, true)]
    public async Task AGetInstanceDataTaskWithoutHeaders_IsServedTokensOrPlaintextAsItsCaller(string roles, bool inClear)
    {
        var (id, _) = await StartEncryptAsync("rmie-mirror");

        await RunAcceptedAsync(Flow, id, "mirror", new { }, roles);
        await AssertNotFaultedAsync(Flow, id, Auditor);

        var mirrored = ArrayAt(await DataAsync(Flow, id, Auditor), "mirroredIds");
        Assert.True(mirrored.GetArrayLength() == Labels.Length, $"mirror as {roles} recorded {mirrored.GetArrayLength()} ids: {mirrored}");
        for (var i = 0; i < Labels.Length; i++)
        {
            Assert.Equal(Labels[i], Str(mirrored[i], "label"));
            Assert.Equal(inClear ? Ssns[i] : "<token>", Str(mirrored[i], "ssn"));
            Assert.Equal("<digest>", Str(mirrored[i], "ref"));
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>Starts a case as the auditor with <c>ids</c> and <c>codes</c> in clear in the start body.</summary>
    private Task<(string Id, string Key)> StartEncryptAsync(string tag) =>
        StartKeyedAsync(Flow, tag, new
        {
            caseRef = $"{tag}-{Guid.NewGuid():N}"[..24],
            ids = Enumerable.Range(0, Labels.Length).Select(i => new { label = Labels[i], ssn = Ssns[i], @ref = Refs[i] }).ToArray(),
            codes = Codes
        }, Auditor);

    /// <summary><c>ids</c> as the auditor reads it: the expected labels and plaintexts in order, every <c>ref</c> a digest.</summary>
    private static void AssertIdsInClear(JsonElement attributes, string[] labels, string[] ssns, string who)
    {
        var ids = ArrayAt(attributes, "ids");
        Assert.True(ids.GetArrayLength() == labels.Length, $"{who}: ids has {ids.GetArrayLength()} elements: {ids}");
        for (var i = 0; i < labels.Length; i++)
        {
            Assert.Equal(labels[i], Str(ids[i], "label"));
            Assert.True(Str(ids[i], "ssn") == ssns[i], $"{who}: ids[{i}].ssn expected in clear: {ids[i]}");
            AssertDigest(Str(ids[i], "ref"), $"{who}: ids[{i}].ref");
        }
    }

    /// <summary>
    /// <c>ids</c> and <c>codes</c> as a non-exempt caller reads them: plain labels, every <c>ssn</c> and <c>codes</c>
    /// element a token, all five tokens distinct, every <c>ref</c> a digest.
    /// </summary>
    private static void AssertTokens(JsonElement attributes, string who)
    {
        var ids = ArrayAt(attributes, "ids");
        Assert.True(ids.GetArrayLength() == Labels.Length, $"{who}: ids has {ids.GetArrayLength()} elements: {ids}");

        var tokens = new List<string>();
        for (var i = 0; i < Labels.Length; i++)
        {
            Assert.Equal(Labels[i], Str(ids[i], "label"));
            var ssn = Str(ids[i], "ssn");
            Assert.True(ssn is not null && ssn.StartsWith(TokenPrefix, StringComparison.Ordinal), $"{who}: ids[{i}].ssn is not a token: {ids[i]}");
            tokens.Add(ssn!);
            AssertDigest(Str(ids[i], "ref"), $"{who}: ids[{i}].ref");
        }

        var codes = Strings(ArrayAt(attributes, "codes"));
        Assert.True(codes.Length == Codes.Length, $"{who}: codes has {codes.Length} elements");
        foreach (var code in codes)
        {
            Assert.True(code.StartsWith(TokenPrefix, StringComparison.Ordinal), $"{who}: a codes element is not a token: {code}");
            tokens.Add(code);
        }

        Assert.True(tokens.Distinct(StringComparer.Ordinal).Count() == tokens.Count,
            $"{who}: tokens are not distinct per element (ids[0] and ids[2] share a plaintext): [{string.Join(", ", tokens)}]");
    }

    private static string[] Digests(JsonElement attributes) =>
        ArrayAt(attributes, "ids").EnumerateArray().Select(e => Str(e, "ref") ?? "<absent>").ToArray();

    private static void AssertDigest(string? value, string what)
    {
        Assert.True(value is not null && value.StartsWith(DigestPrefix, StringComparison.Ordinal) && value.Length == DigestPrefix.Length + 64,
            $"{what} is not a {DigestPrefix} digest: {value}");
    }
}
