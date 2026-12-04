using System.Net;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.JsonPatchLab;

/// <summary>
/// JSON Patch under concurrency (vnext#1233). <c>updateData</c> takes no Busy reservation; the operations are applied to
/// the stored data under the instance's <c>FOR UPDATE</c> row lock, one document at a time, so parallel patches compose
/// instead of overwriting each other. An asynchronous patch is dry-run at its accept and applied by its job; when the data
/// changed in between so that it no longer fits, the apply skips it — the data stays as the other writer left it, the
/// hop's record is closed without a target state, and the instance is not faulted.
/// </summary>
public class JsonPatchLabConcurrencyTests : JsonPatchLabTestBase
{
    public JsonPatchLabConcurrencyTests(VNextTestEnvironment environment) : base(environment) { }

    [Fact]
    public async Task ParallelSyncPatches_AllApply_AndNoneIsLost()
    {
        const int writers = 10;
        var (id, _) = await StartSeededAsync(Scoped, "parallel-sync");

        var responses = await Task.WhenAll(Enumerable.Range(0, writers).Select(i =>
            PatchAsync(Scoped, id, $$"""[ { "op": "add", "path": "/documents/-", "value": { "title": "p{{i}}" } } ]""")));

        Assert.All(responses, r => AssertOk(r, "parallel append"));
        var titles = Titles(await GetAttributesAsync(Scoped, id));
        Assert.Equal(3 + writers, titles.Length);
        Assert.Equal(new[] { "a", "b", "c" }, titles[..3]);
        Assert.Equal(Enumerable.Range(0, writers).Select(i => $"p{i}").OrderBy(t => t, StringComparer.Ordinal),
            titles[3..].OrderBy(t => t, StringComparer.Ordinal));
        Assert.Equal(writers, UpdateRecords(await RecordsAsync(Scoped, id)).Count);
        await AssertNotFaultedAsync(Scoped, id);
    }

    [Fact]
    public async Task ParallelSyncPatches_ThatCannotAllFit_ApplyOnce_AndTheRestAre409()
    {
        const int writers = 8;
        var (id, _) = await StartSeededAsync(Scoped, "parallel-conflict");

        // Every request removes the element at index 2; only one of them can find it.
        var responses = await Task.WhenAll(Enumerable.Range(0, writers).Select(_ =>
            PatchAsync(Scoped, id, """[ { "op": "remove", "path": "/documents/2" } ]""")));

        Assert.Equal(1, responses.Count(r => r.Status == HttpStatusCode.OK));
        Assert.All(responses.Where(r => r.Status != HttpStatusCode.OK), r =>
        {
            Assert.True(r.Status == HttpStatusCode.Conflict, $"expected 409, got {(int)r.Status} {Trim(r.Body)}");
            Assert.Contains(Conflict, r.Body);
        });
        Assert.Equal(new[] { "a", "b" }, Titles(await GetAttributesAsync(Scoped, id)));
        await AssertNotFaultedAsync(Scoped, id);
    }

    [Fact]
    public async Task AnAsyncPatch_ThatNoLongerFitsAtItsApply_IsSkipped_NotFaulted()
    {
        // Ten asynchronous removes of the ONLY element race. Each is dry-run at its accept against the data of that moment;
        // every one accepted before the first job applied passes, but only one can apply. The others reach their apply
        // with nothing at /documents/0 and must be skipped. Whether more than one gets accepted depends on timing, so the
        // race is repeated on fresh instances until it has produced at least one skip.
        const int writers = 10;
        const int attempts = 5;
        var observed = new List<string>();

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var (id, _) = await StartSeededAsync(Scoped, $"async-skip-{attempt}");
            AssertOk(await PatchAsync(Scoped, id, """
                [ { "op": "remove", "path": "/documents/2" }, { "op": "remove", "path": "/documents/1" } ]
                """), "narrow to one element");

            var responses = await Task.WhenAll(Enumerable.Range(0, writers).Select(_ =>
                PatchAsync(Scoped, id, """[ { "op": "remove", "path": "/documents/0" } ]""", sync: false)));

            var accepted = responses.Count(r => r.Status == HttpStatusCode.Accepted);
            Assert.All(responses.Where(r => r.Status != HttpStatusCode.Accepted), r =>
                Assert.True(r.Status == HttpStatusCode.Conflict && r.Body.Contains(Conflict),
                    $"an accept was refused with something other than the dry-run conflict: {(int)r.Status} {Trim(r.Body)}"));
            Assert.True(accepted >= 1, "not one remove was accepted, although the element existed");

            // the narrowing patch + every accepted one, all closed
            await WaitUntilAsync(async () =>
                {
                    var records = UpdateRecords(await RecordsAsync(Scoped, id));
                    return records.Count == 1 + accepted && records.All(IsFinished);
                },
                $"the {accepted} accepted async patches did not all finish");

            var raced = UpdateRecords(await RecordsAsync(Scoped, id));
            var applied = raced.Count(r => !HasNoTargetState(r)) - 1; // minus the narrowing patch
            var skipped = raced.Count(HasNoTargetState);
            var (state, status) = await GetInstanceStateAsync(Scoped, id);
            observed.Add($"attempt {attempt}: accepted {accepted}, applied {applied}, skipped {skipped}, {state}/{status}");

            Assert.Equal(1, applied);
            Assert.Equal(accepted - 1, skipped);
            Assert.Empty(Titles(await GetAttributesAsync(Scoped, id)));
            Assert.Equal("ready", state);
            Assert.Equal("A", status);

            if (skipped > 0)
                return;
        }

        Assert.Fail($"the race never accepted two removes before the first applied, so the skip path was not exercised: {string.Join("; ", observed)}");
    }
}
