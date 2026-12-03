using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.ErrorBoundaryLab;

/// <summary>
/// Single-commit hop, Phase 3 — failure = discard (rule accepted 2026-12-03).
/// <para>
/// A hop that faults (abort or unhandled failure) persists nothing of its own work: the instance rests
/// Faulted at the hop's SOURCE state with the pre-hop data, the incident names where the failure happened,
/// and each task keeps its row on the journal (<c>functions/tasks</c>). A retry re-runs EVERY task of the
/// hop — not only the one that failed — because the succeeded tasks' outputs were discarded with the hop.
/// </para>
/// <para>
/// Fixture: <c>case-discard</c> (error-boundary-lab 1.2.1) runs <c>eb-marker-script-task</c> (stamps
/// <c>markerAfterFailure</c> / <c>markerAfterFailureAt</c>) and then <c>eb-script-fail-task</c> with a task-level
/// abort; the failure injector fails until instance data carries <c>shouldFail: false</c>, which the retry body
/// supplies.
/// </para>
/// </summary>
public class HopDiscardTests : ErrorBoundaryLabTestBase
{
    private const string Case = "case-discard";

    public HopDiscardTests(VNextTestEnvironment environment) : base(environment) { }

    [Fact]
    public async Task AFaultedHop_RestsAtTheSourceStateWithThePreHopData_AndRetryRerunsEveryTask()
    {
        var instanceId = await StartCaseAsync(Workflow, Case);
        var before = await DataRowsAsync(instanceId);

        await FireCaseAsync(Workflow, instanceId, Case);
        await WaitUntilFaultedAsync(Workflow, instanceId);

        // Rests at the source state; nothing of the hop is in the data — no new row, no marker key.
        var (state, _) = await GetInstanceStateAsync(Workflow, instanceId);
        Assert.Equal(HubState, state);

        var after = await DataRowsAsync(instanceId);
        Assert.Equal(before.Select(r => r.Version), after.Select(r => r.Version));
        Assert.Equal(before[0].Data.GetRawText(), after[0].Data.GetRawText());
        var attributes = await GetAttributesAsync(Workflow, instanceId);
        Assert.False(attributes.TryGetProperty("markerAfterFailure", out _),
            $"the succeeded marker task's output survived the faulted hop: {attributes.GetRawText()}");

        var incident = BoundaryIncident(await GetIncidentItemsAsync(Workflow, instanceId));
        Assert.Equal(Case, Text(incident, "transition"));
        Assert.Equal("eb-script-fail-task", Text(incident, "task"));
        Assert.Equal("Abort", Text(incident, "boundaryAction"));
        var faultedAt = DateTimeOffset.Parse(Text(incident, "createdAt"));

        // Each task kept its row: the marker succeeded, the injector failed.
        var journal = await JournalAsync(instanceId);
        var marker = Assert.Single(journal, row => row.TaskKey == "eb-marker-script-task");
        Assert.Equal("success", marker.BusinessStatus);
        Assert.Equal("failed", Assert.Single(journal, row => row.TaskKey == "eb-script-fail-task").BusinessStatus);

        // Retry with the injector disarmed: the hop runs again from the source state and lands.
        var (retryStatus, retryBody) = await RetryAsync(Workflow, instanceId, new { attributes = new { shouldFail = false } });
        Assert.True(retryStatus == HttpStatusCode.OK, $"retry answered {(int)retryStatus}: {retryBody}");
        await WaitForInstanceStateAsync(Workflow, instanceId, "landed");

        // The marker re-ran: its output is in the data (it could only come from the retried hop, the first
        // attempt's output was discarded) and it was stamped after the fault, on a new journal row.
        attributes = await GetAttributesAsync(Workflow, instanceId);
        Assert.True(attributes.TryGetProperty("markerAfterFailure", out var stamped) && stamped.GetBoolean(),
            $"the retried hop did not re-run the marker task: {attributes.GetRawText()}");
        Assert.True(DateTimeOffset.Parse(attributes.GetProperty("markerAfterFailureAt").GetString()!) > faultedAt,
            "markerAfterFailureAt predates the fault — the marker was not re-run by the retry");
        Assert.True(attributes.GetProperty("scriptRecovered").GetBoolean());

        var rerun = (await JournalAsync(instanceId))
            .Where(row => row.TaskKey == "eb-marker-script-task")
            .OrderByDescending(row => row.StartedAt)
            .First();
        Assert.NotEqual(marker.Id, rerun.Id);
        Assert.True(rerun.StartedAt > faultedAt, $"newest marker row started {rerun.StartedAt:o}, before the fault {faultedAt:o}");
    }

    private sealed record DataRow(string Version, JsonElement Data);

    private sealed record JournalRow(string Id, string TaskKey, string? BusinessStatus, DateTimeOffset StartedAt);

    private async Task<List<DataRow>> DataRowsAsync(string instanceId)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{Workflow}/instances/{instanceId}/data/history?pageSize=100&includeData=true",
            headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"data/history answered {(int)status}: {raw}");
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => new DataRow(item.GetProperty("version").GetString()!, item.GetProperty("data").Clone()))
            .ToList();
    }

    private async Task<List<JournalRow>> JournalAsync(string instanceId)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{Workflow}/instances/{instanceId}/functions/tasks", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"functions/tasks answered {(int)status}: {raw}");
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("transitionKey").GetString() == Case)
            .Select(item => new JournalRow(
                item.GetProperty("id").GetString()!,
                item.GetProperty("taskKey").GetString()!,
                item.GetProperty("businessStatus").GetString(),
                DateTimeOffset.Parse(item.GetProperty("startedAt").GetString()!)))
            .ToList();
    }
}
