using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.FanOut;

/// <summary>
/// fan-out-documents: the flow built to exercise <c>FanOutTask</c> (TaskType 21, inline mode) —
/// a collection resolved from instance data at runtime, one referenced inner task run per item
/// in parallel, and the per-item outcomes joined by policy into ONE task result and ONE
/// instance-data write.
/// <para>
/// <b>What this asserts.</b> The happy path (5 documents, all succeed, full result set under the
/// join's <c>resultKey</c> plus a correct <c>{resultKey}Summary</c>), the partial-failure branch
/// (2 of 5 fail deterministically at MockLab, the summary reports <c>failed: 2</c>, the failed
/// rows carry error codes, and an auto transition routes to <c>documents-partial-failure</c>),
/// and — the one that matters most — the <b>single-write invariant</b>: the whole batch produces
/// exactly ONE new instance-data version, not N. That invariant is the entire reason the design
/// runs item handlers on discarded branch contexts with <c>SuppressDataApply</c> and funnels
/// everything through a single output step; if it regresses, fan-out becomes N concurrent writers
/// racing on one aggregate and every other guarantee here is worthless.
/// </para>
/// <para>
/// <b>Every shape asserted here is produced by the RUNTIME, not by the scenario.</b> The flow's
/// <c>IFanOutMapping</c> overrides <c>ItemInputHandler</c> only — it needs to, because an
/// <c>HttpTask</c>'s per-item URL lives on the cloned task and no other hook can reach it — and
/// deliberately leaves <c>OutputHandler</c> unoverridden. The default-interface implementation
/// returns <c>null</c>, the executor reads that as "not overridden" and falls through to
/// <c>BuildDefaultOutput</c>. So <c>documentResults</c>, its row shape and
/// <c>documentResultsSummary</c> below are all the runtime's default packaging, and these tests
/// passing is itself the end-to-end proof of that fallback. An earlier revision hand-wrote an
/// <c>OutputHandler</c> reproducing the same shape (the member used to be abstract); restoring it
/// would make every assertion here self-referential.
/// </para>
/// <para>
/// <b>How the invariant is measured (since the single-commit hop, vnext Phase 2).</b> A transition hop
/// now writes ONE <c>InstancesData</c> row with ONE version bump for all of its tasks, so the old
/// instrument — stamp tasks reading <c>LatestData.Version</c> around the batch and doing patch arithmetic
/// — no longer measures anything (mid-hop every task sees the hop's single pending version). The
/// guard is restated on what still distinguishes a single-writer batch from N writers:
/// (a) the <c>process-documents</c> hop (whose target state's onEntry runs the batch, followed by a
/// task-less auto hop that writes no data) adds exactly ONE row on <c>GET …/data/history</c>, one
/// version bump past the pre-hop head, and that row is the one carrying the batch output;
/// (b) every root key the hop adds is one the flow's own tasks own — the join's <c>resultKey</c>
/// (<c>documentResults</c> + <c>documentResultsSummary</c>) and the two stamp tasks' keys — so no item
/// response was merged at the data root or under its own / the inner task's key;
/// (c) the task journal (<c>GET …/functions/tasks</c>) lists one batch row plus one row per item,
/// keyed <c>fan-out-documents-task#{index}</c> (0-based), failed items included with
/// <c>businessStatus: failed</c>. On a runtime before Phase 2 (one data version per task output) (a)
/// fails: the stamp tasks and the batch each add a row. The stamp tasks stay in the fixture as
/// informational keys only.
/// </para>
/// </summary>
public class FanOutDocumentsTests : WorkflowTestBase
{
    private const string Workflow = "fan-out-documents";
    private const string ProcessTransition = "process-documents";
    private const string CompletedState = "documents-completed";
    private const string PartialFailureState = "documents-partial-failure";

    private static readonly TimeSpan BatchBudget = TimeSpan.FromSeconds(90);

    public FanOutDocumentsTests(VNextTestEnvironment environment) : base(environment) { }

    // ── happy path ───────────────────────────────────────────────────────────

    [Fact]
    public async Task FiveDocuments_AllSucceed_ReachCompletedWithTheFullResultSet()
    {
        var documents = new[] { "DOC-1", "DOC-2", "DOC-3", "DOC-4", "DOC-5" };
        var instanceId = await RunBatchAsync("fanout-happy", documents, CompletedState);

        var attributes = await GetAttributesAsync(Workflow, instanceId);
        var results = ReadResults(attributes);

        Assert.Equal(5, results.Length);
        Assert.All(results, row => Assert.True(
            row.GetProperty("isSuccess").GetBoolean(),
            $"item '{Key(row)}' failed: {Text(row, "errorCode")} {Text(row, "errorMessage")}"));

        // join.ordered is a no-op in inline mode precisely because results are ALWAYS sorted by
        // index — pin that, so a future durable mode cannot quietly change it here.
        Assert.Equal(documents, results.Select(Key).ToArray());
        Assert.Equal(Enumerable.Range(0, 5), results.Select(row => row.GetProperty("index").GetInt32()));

        AssertSummary(attributes, total: 5, succeeded: 5, failed: 0);
        Assert.False(Summary(attributes).GetProperty("timedOut").GetBoolean());
    }

    // ── the single-write invariant ───────────────────────────────────────────

    [Fact]
    public async Task TheWholeBatch_ProducesExactlyOneInstanceDataVersion()
    {
        var documents = new[] { "DOC-1", "DOC-2", "DOC-3", "DOC-4", "DOC-5" };
        var instanceId = await StartBatchInstanceAsync("fanout-single-write", documents);
        var before = await DataHistoryAsync(instanceId);

        await RunProcessAsync(instanceId, CompletedState);

        await AssertSingleWriterBatchAsync(instanceId, before, documents, failedIndexes: []);
    }

    [Fact]
    public async Task TheWholeBatch_ProducesExactlyOneInstanceDataVersion_EvenWhenItemsFail()
    {
        // The failure path is the likelier regression: an implementation that "helpfully" applies
        // each failed item's error to the instance data as it happens breaks the invariant without
        // breaking the happy path, and would pass every other test in this class.
        var documents = new[] { "DOC-1", "DOC-FAIL-A", "DOC-3", "DOC-FAIL-B", "DOC-5" };
        var instanceId = await StartBatchInstanceAsync("fanout-single-write-partial", documents);
        var before = await DataHistoryAsync(instanceId);

        await RunProcessAsync(instanceId, PartialFailureState);

        await AssertSingleWriterBatchAsync(instanceId, before, documents, failedIndexes: [1, 3]);
    }

    // ── partial failure ──────────────────────────────────────────────────────

    [Fact]
    public async Task TwoOfFiveFail_RoutesToPartialFailure_AndTheFailedRowsCarryErrorCodes()
    {
        var documents = new[] { "DOC-1", "DOC-FAIL-A", "DOC-3", "DOC-FAIL-B", "DOC-5" };
        var instanceId = await RunBatchAsync("fanout-partial", documents, PartialFailureState);

        var attributes = await GetAttributesAsync(Workflow, instanceId);

        // allSettled means the FanOut TASK succeeded — partial failure is data, not an error.
        // The instance must not be Faulted; it must have branched.
        await AssertNotFaultedAsync(Workflow, instanceId);
        AssertSummary(attributes, total: 5, succeeded: 3, failed: 2);

        var results = ReadResults(attributes);
        var failed = results.Where(row => !row.GetProperty("isSuccess").GetBoolean()).ToArray();
        var succeeded = results.Where(row => row.GetProperty("isSuccess").GetBoolean()).ToArray();

        Assert.Equal(new[] { "DOC-FAIL-A", "DOC-FAIL-B" }, failed.Select(Key).OrderBy(k => k).ToArray());
        Assert.Equal(new[] { "DOC-1", "DOC-3", "DOC-5" }, succeeded.Select(Key).OrderBy(k => k).ToArray());

        // The code itself is not pinned to a literal: FanOut stamps its own codes
        // (FanOut:ItemTimeout / BatchTimeout / ItemCancelled / ItemNotStarted / ItemFailed) but an
        // inner task's own error code passes through UNCHANGED, so a MockLab 500 legitimately
        // surfaces either. What must hold is that a failed row is never silently code-less.
        Assert.All(failed, row => Assert.False(
            string.IsNullOrWhiteSpace(Text(row, "errorCode")),
            $"failed item '{Key(row)}' carried no error code — a caller branching on which items " +
            "failed has nothing to branch on"));

        // Which documents failed is readable straight off the default packaging's rows — the
        // scenario does not need (and no longer has) a mapping-authored failedDocumentIds mirror.
        // Rows keep their batch position even on the failure path, so the index is pinned too.
        Assert.Equal(new[] { 1, 3 }, failed.Select(row => row.GetProperty("index").GetInt32()).OrderBy(i => i).ToArray());
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts an instance carrying <paramref name="documentIds"/> as its <c>documents</c> array,
    /// fires the transition whose target state's onEntry runs the fan-out batch, and waits for the
    /// auto transition to land the instance on <paramref name="expectedState"/>.
    /// </summary>
    private async Task<string> RunBatchAsync(string testId, string[] documentIds, string expectedState)
    {
        var instanceId = await StartBatchInstanceAsync(testId, documentIds);
        await RunProcessAsync(instanceId, expectedState);
        return instanceId;
    }

    private Task<string> StartBatchInstanceAsync(string testId, string[] documentIds) =>
        StartAsync(Workflow, new
        {
            testId,
            documents = documentIds.Select(id => new { id, url = $"https://example.invalid/{id}.pdf" }).ToArray()
        });

    private async Task RunProcessAsync(string instanceId, string expectedState)
    {
        await RunAcceptedAsync(Workflow, instanceId, ProcessTransition, settleTimeout: BatchBudget);
        await WaitForInstanceStateAsync(Workflow, instanceId, expectedState, timeout: BatchBudget);
    }

    /// <summary>Root keys the batch hop may add: the join's resultKey pair and the two stamp tasks' keys.</summary>
    private static readonly string[] KeysTheBatchHopOwns =
    [
        "documentResults", "documentResultsSummary",                  // fan-out-documents-task (join.resultKey)
        "versionBeforeFanOutBatch", "batchArmedAtUtc",                // fanout-stamp-before-task
        "versionAfterFanOut", "batchSettledAtUtc",                    // fanout-stamp-task
    ];

    /// <summary>
    /// The single-writer invariant, read from the data-history and task-journal surfaces.
    /// <para>
    /// (a) Exactly one new <c>InstancesData</c> row, one version bump past the pre-hop head, and it is
    /// the row carrying <c>documentResults</c>. (b) The keys that row adds at the data root are a subset of
    /// <see cref="KeysTheBatchHopOwns"/> and none of them is an item's response field or the inner task's
    /// own slot. (c) The journal holds one batch row and one row per item
    /// (<c>fan-out-documents-task#0..#N-1</c>, all on <c>process-documents</c>), the failed items with
    /// <c>businessStatus: failed</c>.
    /// </para>
    /// </summary>
    private async Task AssertSingleWriterBatchAsync(
        string instanceId, IReadOnlyList<DataRow> before, string[] documents, int[] failedIndexes)
    {
        // (a) one row for the whole hop
        var after = await DataHistoryAsync(instanceId);
        var added = after.Count - before.Count;
        Assert.True(added == 1,
            $"the process-documents hop added {added} instance-data rows " +
            $"({string.Join(", ", before.Select(r => r.Version))} → {string.Join(", ", after.Select(r => r.Version))}) " +
            $"for {documents.Length} items. Exactly ONE is required: a hop writes one data version, and the " +
            "fan-out batch is single-writer by design — item handlers run with SuppressDataApply on discarded " +
            "branch contexts and only the single batch output is merged.");

        var previousHead = before[0];
        var head = after[0];
        Assert.True(head.IsLatest, $"newest data-history row {head.Version} is not flagged latest");
        Assert.Equal(previousHead.Version, after[1].Version);
        Assert.True(Bumped(previousHead.Version, head.Version),
            $"the batch hop's row {head.Version} is not one version bump past the pre-hop head {previousHead.Version}");
        Assert.True(head.Data.TryGetProperty("documentResults", out _),
            $"the one row the hop added ({head.Version}) does not carry the batch output 'documentResults'");

        // (b) nothing but the owned keys at the root
        var previousKeys = previousHead.Data.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var newKeys = head.Data.EnumerateObject().Select(p => p.Name).Where(k => !previousKeys.Contains(k)).ToArray();
        var foreign = newKeys.Except(KeysTheBatchHopOwns, StringComparer.Ordinal).ToArray();
        Assert.True(foreign.Length == 0,
            $"the batch hop added root keys no task of the flow owns: {string.Join(", ", foreign)} — an item " +
            "response (or the inner task's own slot) was merged into the instance data instead of only into " +
            "the batch output 'documentResults'");
        Assert.Equal(documents, ReadResults(head.Data).Select(Key).ToArray());

        // (c) the journal: one batch row + one row per item, failed items included
        var journal = await TaskJournalAsync(instanceId);
        var batchRows = journal.Where(t => t.TaskKey == BatchTaskKey).ToArray();
        Assert.True(batchRows.Length == 1, $"expected one '{BatchTaskKey}' journal row, found {batchRows.Length}");

        var itemRows = journal.Where(t => t.TaskKey.StartsWith(BatchTaskKey + "#", StringComparison.Ordinal))
            .OrderBy(t => t.TaskKey, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            Enumerable.Range(0, documents.Length).Select(i => $"{BatchTaskKey}#{i}").OrderBy(k => k, StringComparer.Ordinal),
            itemRows.Select(t => t.TaskKey));
        Assert.All(itemRows.Append(batchRows[0]), row => Assert.Equal(ProcessTransition, row.TransitionKey));

        var failedKeys = failedIndexes.Select(i => $"{BatchTaskKey}#{i}").ToHashSet(StringComparer.Ordinal);
        Assert.All(itemRows, row => Assert.True(
            row.BusinessStatus == (failedKeys.Contains(row.TaskKey) ? "failed" : "success"),
            $"journal row {row.TaskKey} has businessStatus '{row.BusinessStatus}'"));
    }

    private const string BatchTaskKey = "fan-out-documents-task";

    /// <summary>
    /// <c>to</c> is <c>from</c> bumped once on one component: the version strategy decides which component
    /// moves, so any single +1 with lower components reset counts.
    /// </summary>
    private static bool Bumped(string from, string to)
    {
        static int[]? Parse(string v)
        {
            var parts = v.Split('-', '+')[0].Split('.');
            return parts.Length == 3 && parts.All(p => int.TryParse(p, out _)) ? parts.Select(int.Parse).ToArray() : null;
        }

        var a = Parse(from);
        var b = Parse(to);
        if (a is null || b is null) return false;
        return (b[0] == a[0] + 1 && b[1] == 0 && b[2] == 0)
               || (b[0] == a[0] && b[1] == a[1] + 1 && b[2] == 0)
               || (b[0] == a[0] && b[1] == a[1] && b[2] == a[2] + 1);
    }

    private sealed record DataRow(string Version, bool IsLatest, JsonElement Data);

    private sealed record JournalRow(string TaskKey, string? TransitionKey, string? BusinessStatus);

    /// <summary><c>GET …/data/history</c> with data, newest first (one row per <c>InstancesData</c> write).</summary>
    private async Task<IReadOnlyList<DataRow>> DataHistoryAsync(string instanceId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{Workflow}/instances/{instanceId}/data/history?page=1&pageSize=100&includeData=true",
            headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"data/history answered {(int)status}: {body}");

        using var document = JsonDocument.Parse(body);
        Assert.False(document.RootElement.TryGetProperty("hasNext", out var next) && next.GetBoolean(),
            "data/history has more than 100 rows — the fixture writes a handful");
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => new DataRow(i.GetProperty("version").GetString() ?? "", i.GetProperty("isLatest").GetBoolean(),
                i.GetProperty("data").Clone()))
            .ToList();
    }

    /// <summary><c>GET …/functions/tasks</c> — the <c>InstanceTasks</c> journal, item rows included.</summary>
    private async Task<IReadOnlyList<JournalRow>> TaskJournalAsync(string instanceId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{Workflow}/instances/{instanceId}/functions/tasks", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"functions/tasks answered {(int)status}: {body}");

        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => new JournalRow(i.GetProperty("taskKey").GetString() ?? "",
                i.TryGetProperty("transitionKey", out var t) ? t.GetString() : null,
                i.TryGetProperty("businessStatus", out var b) ? b.GetString() : null))
            .ToList();
    }

    private static JsonElement[] ReadResults(JsonElement attributes)
    {
        Assert.True(attributes.TryGetProperty("documentResults", out var results),
            "instance data carried no 'documentResults' — the join's resultKey never landed");
        return results.EnumerateArray().ToArray();
    }

    private static JsonElement Summary(JsonElement attributes)
    {
        Assert.True(attributes.TryGetProperty("documentResultsSummary", out var summary),
            "instance data carried no '{resultKey}Summary' — the branch conditions have nothing to read");
        return summary;
    }

    private static void AssertSummary(JsonElement attributes, int total, int succeeded, int failed)
    {
        var summary = Summary(attributes);
        Assert.Equal(total, summary.GetProperty("total").GetInt32());
        Assert.Equal(succeeded, summary.GetProperty("succeeded").GetInt32());
        Assert.Equal(failed, summary.GetProperty("failed").GetInt32());
    }

    private static string Key(JsonElement row) => row.GetProperty("itemKey").GetString() ?? "";

    private static string Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
