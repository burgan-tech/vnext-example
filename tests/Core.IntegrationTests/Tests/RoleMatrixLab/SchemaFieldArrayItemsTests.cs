using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.RoleMatrixLab;

/// <summary>
/// <c>x-roles</c> declared on properties INSIDE an array's <c>items</c> (vnext#1261, from vnext-client-sdk-core#106:
/// <c>documents.items.properties.addedBy</c> was served to a role it was not granted to). Flow <c>role-matrix-items</c>,
/// master schema <c>role-matrix-items-master</c> 1.0.0:
/// <code>
/// caseRef                         unguarded control
/// rootNote                        x-roles ALLOW auditor            (root control — pruned before the fix too)
/// documents[]                     unguarded array of objects
///   title                         unguarded
///   addedBy                       x-roles ALLOW approver, auditor  (depth 1)
///   pages[]
///     text                        unguarded
///     reviewer                    x-roles ALLOW auditor            (depth 2)
/// grid[][]                        array of arrays of objects
///   cell                          unguarded
///   secret                        x-roles ALLOW auditor
/// labels[]                        unguarded array of strings
/// mirroredDocuments[]             unguarded — what the mirror transition's Get* task was served
/// </code>
/// A field inside array items is pruned on EVERY element, on every read surface (data function, instance GET, list,
/// sync response, Get* task, history); elements are never dropped and keep their order. The write guard refuses a direct
/// client merge that carries <c>documents</c> for a caller who cannot see every item field under it (arrays are replaced
/// whole on merge, so accepting it would erase the hidden fields of every element) — and only that.
/// <para>
/// Every case but one is started by the AUDITOR with the whole tree in the start body. The guard does not apply to a start
/// (no stored data yet, nothing to overwrite) — pinned by the one viewer start. On a runtime without the fix the leak tests are red and the controls (auditor rows, the guard's
/// non-firing cases) are green.
/// </para>
/// </summary>
public class SchemaFieldArrayItemsTests : SchemaFieldArrayItemsTestBase
{
    private const string Flow = "role-matrix-items";
    private const string StartTransition = "start-role-matrix-items";

    private const string RootNote = "items-root-note-auditor-only";
    private static readonly string[] Titles = ["doc-1", "doc-2"];
    private static readonly string[] AddedBy = ["items-added-by-1", "items-added-by-2"];
    private static readonly string[][] PageTexts = [["d1-p1", "d1-p2"], ["d2-p1", "d2-p2"]];
    private static readonly string[][] Reviewers = [["items-reviewer-1-1", "items-reviewer-1-2"], ["items-reviewer-2-1", "items-reviewer-2-2"]];
    private static readonly string[][] Cells = [["r0c0", "r0c1"], ["r1c0"]];
    private static readonly string[][] Secrets = [["items-secret-0-0", "items-secret-0-1"], ["items-secret-1-0"]];
    private static readonly string[] Labels = ["a", "b"];

    /// <summary>Every seeded value a caller without a grant must never see, in any form.</summary>
    private static readonly string[] HiddenFromAViewer =
        [RootNote, .. AddedBy, .. Reviewers.SelectMany(r => r), .. Secrets.SelectMany(s => s)];

    public SchemaFieldArrayItemsTests(VNextTestEnvironment environment) : base(environment) { }

    // ── 1–2. data function ───────────────────────────────────────────────────

    /// <summary>
    /// The data function prunes each item-level field on every element for a caller without its grant: approver sees
    /// <c>addedBy</c> only, the auditor sees everything, a viewer / maker / role-less caller none of the guarded fields.
    /// Element counts, order and every unguarded field are unchanged.
    /// </summary>
    [Theory]
    [InlineData(Viewer, false, false)]
    [InlineData(Maker, false, false)]
    [InlineData(NoRole, false, false)]
    [InlineData(Approver, true, false)]
    [InlineData(Auditor, true, true)]
    public async Task TheDataFunction_PrunesItemFieldsOnEveryElement_PerCaller(string? roles, bool seesAddedBy, bool seesAuditorOnly)
    {
        var (id, _) = await StartItemsAsync("rmi-data");

        AssertTree(await DataAsync(Flow, id, roles), seesAddedBy, seesAuditorOnly, Who(roles));
    }

    /// <summary>No hidden item value appears anywhere in the viewer's data-function body, in any form.</summary>
    [Fact]
    public async Task TheDataFunction_LeaksNoHiddenItemValue_AnywhereInAViewersBody()
    {
        var (id, _) = await StartItemsAsync("rmi-leak");

        var raw = await DataRawAsync(Flow, id, Viewer);

        foreach (var value in HiddenFromAViewer)
            Assert.DoesNotContain(value, raw);
        Assert.DoesNotContain("\"addedBy\"", raw);
        Assert.DoesNotContain("\"reviewer\"", raw);
        Assert.DoesNotContain("\"secret\"", raw);
    }

    // ── 3–4. instance GET and list ───────────────────────────────────────────

    [Theory]
    [InlineData(Viewer, false, false)]
    [InlineData(Approver, true, false)]
    [InlineData(Auditor, true, true)]
    public async Task TheInstanceGet_PrunesItemFieldsOnEveryElement(string roles, bool seesAddedBy, bool seesAuditorOnly)
    {
        var (id, _) = await StartItemsAsync("rmi-get");

        AssertTree(await InstanceAttributesAsync(Flow, id, roles), seesAddedBy, seesAuditorOnly, $"GET as {roles}");
    }

    [Theory]
    [InlineData(Viewer, false, false)]
    [InlineData(Approver, true, false)]
    [InlineData(Auditor, true, true)]
    public async Task TheInstanceList_FilteredByKey_PrunesItemFieldsOnEveryElement(string roles, bool seesAddedBy, bool seesAuditorOnly)
    {
        var (id, key) = await StartItemsAsync("rmi-list");

        AssertTree(await ListedAttributesAsync(Flow, id, key, roles), seesAddedBy, seesAuditorOnly, $"list as {roles}");
    }

    // ── 5. sync response ─────────────────────────────────────────────────────

    /// <summary>The sync transition response (<c>touch?sync=true</c>) serves the same pruned tree to the viewer.</summary>
    [Fact]
    public async Task ASyncTransitionResponse_PrunesItemFieldsOnEveryElement_ForAViewer()
    {
        var (id, _) = await StartItemsAsync("rmi-sync");
        var touched = $"touched-{Guid.NewGuid():N}"[..20];

        var (status, raw) = await PatchSyncAsync(Flow, id, "touch", new { caseRef = touched }, Viewer);
        Assert.True(status == HttpStatusCode.OK, $"touch answered {(int)status}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        var attributes = doc.RootElement.GetProperty("attributes");
        Assert.Equal(touched, Str(attributes, "caseRef"));
        AssertTree(attributes, seesAddedBy: false, seesAuditorOnly: false, "sync response as viewer");
        foreach (var value in HiddenFromAViewer)
            Assert.DoesNotContain(value, raw);
    }

    // ── 6. Get* task ─────────────────────────────────────────────────────────

    /// <summary>
    /// <c>mirror</c> runs a header-less GetInstanceData task, which reads AS ITS CALLER and copies the <c>documents</c> it
    /// was served into the unguarded <c>mirroredDocuments</c>. Read back as the auditor (who sees everything), the copy shows
    /// exactly what the task saw: driven by a viewer it lacks <c>addedBy</c> and <c>reviewer</c> on every element.
    /// </summary>
    [Theory]
    [InlineData(Viewer, false, false)]
    [InlineData(Approver, true, false)]
    [InlineData(Auditor, true, true)]
    public async Task AGetInstanceDataTaskWithoutHeaders_ReadsTheItemsAsItsCaller(string roles, bool seesAddedBy, bool seesReviewer)
    {
        var (id, _) = await StartItemsAsync("rmi-mirror");

        await RunAcceptedAsync(Flow, id, "mirror", new { }, roles);
        await AssertNotFaultedAsync(Flow, id, Auditor);

        var attributes = await DataAsync(Flow, id, Auditor);
        var mirrored = ArrayAt(attributes, "mirroredDocuments");
        Assert.True(mirrored.GetArrayLength() == 2, $"mirror as {roles} copied {mirrored.GetArrayLength()} documents: {mirrored}");

        for (var d = 0; d < 2; d++)
        {
            var document = mirrored[d];
            Assert.Equal(Titles[d], Str(document, "title"));
            Assert.True(seesAddedBy == Has(document, "addedBy"),
                $"mirror as {roles}: mirroredDocuments[{d}].addedBy expected {(seesAddedBy ? "present" : "absent")}: {document}");

            var pages = ArrayAt(document, "pages");
            Assert.Equal(2, pages.GetArrayLength());
            for (var p = 0; p < 2; p++)
            {
                Assert.Equal(PageTexts[d][p], Str(pages[p], "text"));
                Assert.True(seesReviewer == Has(pages[p], "reviewer"),
                    $"mirror as {roles}: mirroredDocuments[{d}].pages[{p}].reviewer expected {(seesReviewer ? "present" : "absent")}: {pages[p]}");
            }
        }

        // The task read changes nothing it read.
        AssertTree(attributes, seesAddedBy: true, seesAuditorOnly: true, "auditor after mirror");
    }

    // ── 7. history ───────────────────────────────────────────────────────────

    /// <summary>
    /// The start row's recorded body (stored plaintext) is served through the same plan: every <c>documents</c> element
    /// loses <c>addedBy</c> and <c>reviewer</c> for the viewer — and keeps them for the auditor.
    /// </summary>
    [Fact]
    public async Task TheHistory_PrunesItemFieldsOnEveryElementOfTheRecordedStartBody()
    {
        var (id, _) = await StartItemsAsync("rmi-history");

        AssertTree(await HistoryBodyAsync(Flow, id, StartTransition, Viewer),
            seesAddedBy: false, seesAuditorOnly: false, "start row as viewer");
        AssertTree(await HistoryBodyAsync(Flow, id, StartTransition, Auditor),
            seesAddedBy: true, seesAuditorOnly: true, "start row as auditor");
    }

    // ── 8. write guard fires ─────────────────────────────────────────────────

    /// <summary>
    /// A viewer cannot see <c>addedBy</c>/<c>reviewer</c>, and a direct merge replaces the array whole: accepting
    /// <c>documents</c> from it would erase those fields on every element. Refused before admission — with any content,
    /// the empty array included — and the stored elements are untouched.
    /// </summary>
    [Theory]
    [InlineData("one-partial-element")]
    [InlineData("empty-array")]
    public async Task TheWriteGuard_RefusesAViewersDocumentsArray_WhateverItHolds(string shape)
    {
        var (id, _) = await StartItemsAsync("rmi-guard");
        object body = shape == "empty-array"
            ? new { documents = Array.Empty<object>() }
            : new { documents = new[] { new { title = "x" } } };

        await AssertRefusedByTheWriteGuardAsync(Flow, id, "edit-documents", body, Viewer);

        AssertTree(await DataAsync(Flow, id, Auditor), seesAddedBy: true, seesAuditorOnly: true, "auditor after the refusal");
    }

    // ── 9–10. write guard does not over-fire ─────────────────────────────────

    /// <summary>
    /// A start has no stored data yet, so its body cannot overwrite anything: the guard does not apply, and a viewer may
    /// start a case carrying <c>documents</c>. The values it sent are stored as sent (the auditor reads them) and pruned
    /// for the viewer on the way out like any other element.
    /// </summary>
    [Fact]
    public async Task AViewerMayStartAnInstanceWithDocuments_BecauseAStartOverwritesNothing()
    {
        string[] addedBy = ["viewer-start-added-by-1", "viewer-start-added-by-2"];
        var tag = "rmi-viewer-start";
        var (id, _) = await StartKeyedAsync(Flow, tag, new
        {
            caseRef = $"{tag}-{Guid.NewGuid():N}"[..24],
            documents = new[]
            {
                new { title = "start-doc-1", addedBy = addedBy[0] },
                new { title = "start-doc-2", addedBy = addedBy[1] }
            }
        }, Viewer);

        var asAuditor = ArrayAt(await DataAsync(Flow, id, Auditor), "documents");
        Assert.Equal(2, asAuditor.GetArrayLength());
        for (var d = 0; d < 2; d++)
        {
            Assert.Equal($"start-doc-{d + 1}", Str(asAuditor[d], "title"));
            Assert.Equal(addedBy[d], Str(asAuditor[d], "addedBy"));
        }

        var asViewer = ArrayAt(await DataAsync(Flow, id, Viewer), "documents");
        Assert.Equal(2, asViewer.GetArrayLength());
        foreach (var document in asViewer.EnumerateArray())
            Assert.False(Has(document, "addedBy"), $"the viewer was served addedBy: {document}");
    }

    [Fact]
    public async Task TheWriteGuard_AcceptsAViewersBodyWithoutTheArray()
    {
        var (id, _) = await StartItemsAsync("rmi-noarray");
        var edited = $"edited-{Guid.NewGuid():N}"[..20];

        await PatchSyncAcceptedAsync(Flow, id, "edit-documents", new { caseRef = edited }, Viewer);

        var attributes = await DataAsync(Flow, id, Auditor);
        Assert.Equal(edited, Str(attributes, "caseRef"));
        AssertTree(attributes, seesAddedBy: true, seesAuditorOnly: true, "auditor after the viewer's caseRef edit");
    }

    /// <summary>The auditor sees every item field, so its direct merge of <c>documents</c> is accepted and applied whole.</summary>
    [Fact]
    public async Task TheWriteGuard_AcceptsTheAuditorsDocumentsArray_AndItIsApplied()
    {
        var (id, _) = await StartItemsAsync("rmi-auditor-edit");
        var replacement = new[]
        {
            new { title = "doc-a", addedBy = "auditor-added", pages = new[] { new { text = "a-p1", reviewer = "auditor-reviewer" } } }
        };

        await PatchSyncAcceptedAsync(Flow, id, "edit-documents", new { documents = replacement }, Auditor);

        var documents = ArrayAt(await DataAsync(Flow, id, Auditor), "documents");
        Assert.Equal(1, documents.GetArrayLength());
        Assert.Equal("doc-a", Str(documents[0], "title"));
        Assert.Equal("auditor-added", Str(documents[0], "addedBy"));
        var pages = ArrayAt(documents[0], "pages");
        Assert.Equal(1, pages.GetArrayLength());
        Assert.Equal("a-p1", Str(pages[0], "text"));
        Assert.Equal("auditor-reviewer", Str(pages[0], "reviewer"));
    }

    /// <summary>
    /// <c>append-document</c> has a transition mapping: it appends to the STORED (unfiltered) array, so a viewer adds an
    /// element without erasing anything it cannot see. Outside the guard's scope by design. A control: green before the
    /// fix too (read pruning for the viewer is pinned by the read-surface tests, not here).
    /// </summary>
    [Fact]
    public async Task AMappedAppend_ByAViewer_IsAccepted_AndKeepsTheHiddenFieldsOfTheStoredElements()
    {
        var (id, _) = await StartItemsAsync("rmi-append");
        var newDocument = new { title = "doc-3", addedBy = "viewer-appended", pages = new[] { new { text = "d3-p1" } } };

        await PatchSyncAcceptedAsync(Flow, id, "append-document", new { newDocument }, Viewer);

        var asAuditor = ArrayAt(await DataAsync(Flow, id, Auditor), "documents");
        Assert.Equal(3, asAuditor.GetArrayLength());
        for (var d = 0; d < 2; d++)
        {
            Assert.Equal(Titles[d], Str(asAuditor[d], "title"));
            Assert.Equal(AddedBy[d], Str(asAuditor[d], "addedBy"));
            var pages = ArrayAt(asAuditor[d], "pages");
            for (var p = 0; p < 2; p++)
                Assert.Equal(Reviewers[d][p], Str(pages[p], "reviewer"));
        }
        Assert.Equal("doc-3", Str(asAuditor[2], "title"));
        Assert.Equal("viewer-appended", Str(asAuditor[2], "addedBy"));
    }

    /// <summary><c>labels</c> holds no guarded item path, so a viewer may replace it through a direct merge.</summary>
    [Fact]
    public async Task TheWriteGuard_AcceptsAViewersEditOfAnUnguardedScalarArray()
    {
        var (id, _) = await StartItemsAsync("rmi-labels");
        string[] labels = ["x", "y", "z"];

        await PatchSyncAcceptedAsync(Flow, id, "edit-documents", new { labels }, Viewer);

        Assert.Equal(labels, Strings(ArrayAt(await DataAsync(Flow, id, Viewer), "labels")));
        AssertTree(await DataAsync(Flow, id, Auditor), seesAddedBy: true, seesAuditorOnly: true,
            "auditor after the viewer's labels edit", expectedLabels: labels);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>Starts a case as the auditor with the whole guarded tree in the start body.</summary>
    private Task<(string Id, string Key)> StartItemsAsync(string tag) =>
        StartKeyedAsync(Flow, tag, SeedAttributes($"{tag}-{Guid.NewGuid():N}"[..24]), Auditor);

    private static object SeedAttributes(string caseRef) => new
    {
        caseRef,
        rootNote = RootNote,
        documents = Enumerable.Range(0, Titles.Length).Select(d => new
        {
            title = Titles[d],
            addedBy = AddedBy[d],
            pages = Enumerable.Range(0, PageTexts[d].Length)
                .Select(p => new { text = PageTexts[d][p], reviewer = Reviewers[d][p] })
                .ToArray()
        }).ToArray(),
        grid = Cells.Select((row, r) => row.Select((cell, c) => new { cell, secret = Secrets[r][c] }).ToArray()).ToArray(),
        labels = Labels
    };

    /// <summary>
    /// The whole seeded tree as one caller sees it: element counts and order unchanged, every unguarded field present with
    /// its value, <c>addedBy</c> present exactly when <paramref name="seesAddedBy"/>, and the auditor-only fields
    /// (<c>reviewer</c>, <c>secret</c>, <c>rootNote</c>) present exactly when <paramref name="seesAuditorOnly"/>.
    /// </summary>
    private static void AssertTree(JsonElement attributes, bool seesAddedBy, bool seesAuditorOnly, string who,
        string[]? expectedLabels = null)
    {
        Assert.True(seesAuditorOnly == Has(attributes, "rootNote"),
            $"{who}: rootNote expected {(seesAuditorOnly ? "present" : "absent")}: {attributes}");

        var documents = ArrayAt(attributes, "documents");
        Assert.True(documents.GetArrayLength() == Titles.Length, $"{who}: documents has {documents.GetArrayLength()} elements: {documents}");
        for (var d = 0; d < Titles.Length; d++)
        {
            var document = documents[d];
            Assert.Equal(Titles[d], Str(document, "title"));
            Assert.True(seesAddedBy == Has(document, "addedBy"),
                $"{who}: documents[{d}].addedBy expected {(seesAddedBy ? "present" : "absent")}: {document}");
            if (seesAddedBy) Assert.Equal(AddedBy[d], Str(document, "addedBy"));

            var pages = ArrayAt(document, "pages");
            Assert.True(pages.GetArrayLength() == PageTexts[d].Length, $"{who}: documents[{d}].pages has {pages.GetArrayLength()} elements: {pages}");
            for (var p = 0; p < PageTexts[d].Length; p++)
            {
                Assert.Equal(PageTexts[d][p], Str(pages[p], "text"));
                Assert.True(seesAuditorOnly == Has(pages[p], "reviewer"),
                    $"{who}: documents[{d}].pages[{p}].reviewer expected {(seesAuditorOnly ? "present" : "absent")}: {pages[p]}");
                if (seesAuditorOnly) Assert.Equal(Reviewers[d][p], Str(pages[p], "reviewer"));
            }
        }

        var grid = ArrayAt(attributes, "grid");
        Assert.True(grid.GetArrayLength() == Cells.Length, $"{who}: grid has {grid.GetArrayLength()} rows: {grid}");
        for (var r = 0; r < Cells.Length; r++)
        {
            var row = grid[r];
            Assert.True(row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == Cells[r].Length,
                $"{who}: grid[{r}] is not a {Cells[r].Length}-element array: {row}");
            for (var c = 0; c < Cells[r].Length; c++)
            {
                Assert.Equal(Cells[r][c], Str(row[c], "cell"));
                Assert.True(seesAuditorOnly == Has(row[c], "secret"),
                    $"{who}: grid[{r}][{c}].secret expected {(seesAuditorOnly ? "present" : "absent")}: {row[c]}");
                if (seesAuditorOnly) Assert.Equal(Secrets[r][c], Str(row[c], "secret"));
            }
        }

        Assert.Equal(expectedLabels ?? Labels, Strings(ArrayAt(attributes, "labels")));
    }
}
