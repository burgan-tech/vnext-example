using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.ArrayBodyLab;

/// <summary>
/// Characterization of non-object (JSON array) request bodies on the data-writing intakes, found while analysing
/// vnext#1233 (JSON Patch input). Each test asserts the SAFE contract — a body that is not a JSON object is refused with
/// a client error and the stored instance data is untouched — so a red test on a given runtime is the reproduction and
/// its failure message records what that runtime actually did.
/// </summary>
/// <remarks>
/// <c>abl-plain</c> has no master schema; <c>abl-schema</c> declares an open object master schema. Neither has a
/// transition mapping or a transition schema, so nothing but the runtime's own intake stands between the body and the
/// merge.
/// </remarks>
public class ArrayBodyLabTests : WorkflowTestBase
{
    private const string Plain = "abl-plain";
    private const string WithSchema = "abl-schema";
    private const string Mapped = "abl-mapped";
    private const string BadStart = "abl-bad-start";
    private const string TaskOutput = "abl-task-output";
    private const string Refused = "Instance:100058";
    private const string ArrayBody = "[1, 2, 3]";

    public ArrayBodyLabTests(VNextTestEnvironment environment) : base(environment) { }

    private static object Seed(string tag) => new
    {
        name = $"ABL-VISIBLE-{tag}-{Guid.NewGuid():N}",
        documents = new[] { "a", "b" }
    };

    private async Task<(string Id, string Before)> StartSeededAsync(string workflow, string tag)
    {
        var id = await StartAsync(workflow, Seed(tag));
        await WaitForInstanceStateAsync(workflow, id, "ready");
        var before = (await GetAttributesAsync(workflow, id)).GetRawText();
        return (id, before);
    }

    private async Task AssertUntouchedAsync(string workflow, string id, string before, string what,
        HttpStatusCode status, string body)
    {
        var after = await GetAttributesAsync(workflow, id);
        var (state, instanceStatus) = await GetInstanceStateAsync(workflow, id);
        var observed = $"{what}: HTTP {(int)status} {Trim(body)} → now {state}/{instanceStatus} attributes={Trim(after.GetRawText())}";

        Assert.True(after.ValueKind == JsonValueKind.Object, $"instance data is no longer an object. {observed}");
        Assert.True(after.GetRawText() == before, $"instance data changed (before {Trim(before)}). {observed}");
        Assert.True(instanceStatus != "F", $"the instance faulted. {observed}");
        Assert.True(status == HttpStatusCode.BadRequest, $"expected 400. {observed}");
        Assert.Contains(Refused, body);
    }

    private static string Trim(string text) => text.Length > 300 ? text[..300] + "…" : text;

    private Task<(HttpStatusCode Status, string Body)> PatchAsync(
        string workflow, string id, string transition, string json, bool rawMode = false, bool sync = true)
    {
        var headers = Headers();
        if (rawMode) headers["x-vnext-payload-mode"] = "raw";
        return SendRawJsonAsync(HttpMethod.Patch,
            $"api/v1/core/workflows/{workflow}/instances/{id}/transitions/{transition}?sync={(sync ? "true" : "false")}",
            json, headers);
    }

    // ── updateData (no mapping, no transition schema) ────────────────────────

    [Fact]
    public async Task UpdateData_EnvelopeArrayAttributes_IsRefused_AndDataStays()
    {
        var (id, before) = await StartSeededAsync(Plain, "ud-envelope");
        var (status, body) = await PatchAsync(Plain, id, "abl-update", $$"""{"attributes": {{ArrayBody}} }""");
        await AssertUntouchedAsync(Plain, id, before, "updateData {\"attributes\":[1,2,3]}", status, body);
    }

    [Fact]
    public async Task UpdateData_RawModeHeaderArray_IsRefused_AndDataStays()
    {
        var (id, before) = await StartSeededAsync(Plain, "ud-rawmode");
        var (status, body) = await PatchAsync(Plain, id, "abl-update", ArrayBody, rawMode: true);
        await AssertUntouchedAsync(Plain, id, before, "updateData [1,2,3] + x-vnext-payload-mode: raw", status, body);
    }

    [Fact]
    public async Task UpdateData_RawArrayWithoutHeader_IsAClientError_AndDataStays()
    {
        var (id, before) = await StartSeededAsync(Plain, "ud-raw");
        var (status, body) = await PatchAsync(Plain, id, "abl-update", ArrayBody);
        await AssertUntouchedAsync(Plain, id, before, "updateData [1,2,3] (no header)", status, body);
    }

    // ── an ordinary manual transition ─────────────────────────────────────────

    [Fact]
    public async Task ManualTransition_EnvelopeArrayAttributes_IsRefused_AndDataStays()
    {
        var (id, before) = await StartSeededAsync(Plain, "touch-envelope");
        var (status, body) = await PatchAsync(Plain, id, "abl-touch", $$"""{"attributes": {{ArrayBody}} }""");
        await AssertUntouchedAsync(Plain, id, before, "abl-touch {\"attributes\":[1,2,3]}", status, body);
    }

    // ── a flow with a master schema ──────────────────────────────────────────

    [Fact]
    public async Task UpdateData_EnvelopeArray_OnAMasterSchemaFlow_IsRefused_AndNotFaulted()
    {
        var (id, before) = await StartSeededAsync(WithSchema, "schema-envelope");
        var (status, body) = await PatchAsync(WithSchema, id, "abl-update", $$"""{"attributes": {{ArrayBody}} }""");
        await AssertUntouchedAsync(WithSchema, id, before, "abl-schema updateData {\"attributes\":[1,2,3]}", status, body);
    }

    // ── start ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Start_EnvelopeArrayAttributes_IsRefused_AndCreatesNoInstance()
    {
        var (status, body) = await SendRawJsonAsync(HttpMethod.Post,
            $"api/v1/core/workflows/{Plain}/instances/start?sync=true", $$"""{"attributes": {{ArrayBody}} }""", Headers());

        var observed = $"start {{\"attributes\":[1,2,3]}}: HTTP {(int)status} {Trim(body)}";
        if (status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted
            && JsonDocument.Parse(body).RootElement.TryGetProperty("id", out var idElement))
        {
            var id = idElement.GetString()!;
            observed += $" → {await DescribeAsync(Plain, id)}";
        }

        Assert.True(status == HttpStatusCode.BadRequest, $"expected 400. {observed}");
        Assert.Contains(Refused, body);
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("true")]
    public async Task UpdateData_ScalarAttributes_IsRefused_AndDataStays(string scalar)
    {
        var (id, before) = await StartSeededAsync(Plain, "ud-scalar");
        var (status, body) = await PatchAsync(Plain, id, "abl-update", $$"""{"attributes": {{scalar}} }""");
        await AssertUntouchedAsync(Plain, id, before, $"updateData {{\"attributes\":{scalar}}}", status, body);
    }

    // ── a transition with a mapping takes a non-object body ─────────────────

    [Fact]
    public async Task MappedUpdateData_TakesARawModeArray_AndWritesTheObjectItsMappingBuilds()
    {
        var (id, before) = await StartSeededAsync(Mapped, "mapped-raw");
        var (status, body) = await PatchAsync(Mapped, id, "abl-update", ArrayBody, rawMode: true);

        Assert.True(status == HttpStatusCode.OK, $"expected 200, got {(int)status}: {Trim(body)}");
        var after = await GetAttributesAsync(Mapped, id);
        Assert.Equal(3, after.GetProperty("received").GetInt32());
        Assert.Equal(JsonDocument.Parse(before).RootElement.GetProperty("name").GetString(), after.GetProperty("name").GetString());
    }

    [Fact]
    public async Task MappedUpdateData_TakesAnEnvelopeArray()
    {
        var (id, _) = await StartSeededAsync(Mapped, "mapped-envelope");
        var (status, body) = await PatchAsync(Mapped, id, "abl-update", $$"""{"attributes": {{ArrayBody}} }""");

        Assert.True(status == HttpStatusCode.OK, $"expected 200, got {(int)status}: {Trim(body)}");
        Assert.Equal(3, (await GetAttributesAsync(Mapped, id)).GetProperty("received").GetInt32());
    }

    [Fact]
    public async Task MappedUpdateData_RawArrayWithoutTheHeader_IsAClientError()
    {
        // Without x-vnext-payload-mode: raw a top-level array is read as a standard payload, which it cannot be.
        var (id, before) = await StartSeededAsync(Mapped, "mapped-noheader");
        var (status, body) = await PatchAsync(Mapped, id, "abl-update", ArrayBody);
        await AssertUntouchedAsync(Mapped, id, before, "mapped updateData [1,2,3] (no header)", status, body);
    }

    [Fact]
    public async Task AMappingThatReturnsAnArray_FailsTheStep_AndTheDataStaysAnObject()
    {
        var (id, before) = await StartSeededAsync(Mapped, "bad-output");
        var (status, body) = await PatchAsync(Mapped, id, "abl-bad-output", """{"attributes": {"note": "x"}}""");

        var after = await GetAttributesAsync(Mapped, id);
        var (state, instanceStatus) = await GetInstanceStateAsync(Mapped, id);
        var observed = $"abl-bad-output: HTTP {(int)status} {Trim(body)} → now {state}/{instanceStatus} attributes={Trim(after.GetRawText())}";

        Assert.True(after.ValueKind == JsonValueKind.Object, $"instance data is no longer an object. {observed}");
        Assert.True(after.GetRawText() == before, $"instance data changed. {observed}");
        Assert.True(state == "ready", $"the failed step must not move the instance. {observed}");
    }
    // ── the other intakes and writers ───────────────────────────────────────

    [Fact]
    public async Task Start_RawArrayWithoutTheHeader_IsAClientError()
    {
        // A top-level array cannot be bound to the standard envelope: 400, never the binder's 500.
        var (status, body) = await SendRawJsonAsync(HttpMethod.Post,
            $"api/v1/core/workflows/{Plain}/instances/start?sync=true", ArrayBody, Headers());

        Assert.True(status == HttpStatusCode.BadRequest, $"expected 400, got {(int)status}: {Trim(body)}");
        Assert.Contains(Refused, body);
    }

    [Fact]
    public async Task UpdateData_AsyncEnvelopeArray_IsRefusedAtTheAccept_AndDataStays()
    {
        // sync=false validates at the accept: the 400 comes before any job is queued.
        var (id, before) = await StartSeededAsync(Plain, "ud-async");
        var (status, body) = await PatchAsync(Plain, id, "abl-update", $$"""{"attributes": {{ArrayBody}} }""", sync: false);
        await AssertUntouchedAsync(Plain, id, before, "async updateData {\"attributes\":[1,2,3]}", status, body);
    }

    [Fact]
    public async Task AStartMappingThatReturnsAnArray_FailsTheStart()
    {
        var (status, body) = await SendRawJsonAsync(HttpMethod.Post,
            $"api/v1/core/workflows/{BadStart}/instances/start?sync=true", """{"attributes": {"name": "x"}}""", Headers());

        Assert.True(status == HttpStatusCode.BadRequest, $"expected 400, got {(int)status}: {Trim(body)}");
        Assert.Contains(Refused, body);
    }

    [Fact]
    public async Task ATaskThatOutputsAnArray_FailsTheTask_AndARetryWithAnArrayBodyIsRefusedBeforeTheUnfault()
    {
        var (id, before) = await StartSeededAsync(TaskOutput, "task-output");
        // An empty body: the hop merges nothing itself, so any change to the data could only come from the task output.
        var (status, body) = await PatchAsync(TaskOutput, id, "abl-run-task", "{}");

        var after = await GetAttributesAsync(TaskOutput, id);
        var (state, instanceStatus) = await GetInstanceStateAsync(TaskOutput, id);
        var observed = $"abl-run-task: HTTP {(int)status} {Trim(body)} → now {state}/{instanceStatus} attributes={Trim(after.GetRawText())}";
        Assert.True(after.GetRawText() == before, $"instance data changed. {observed}");
        Assert.True(instanceStatus == "F", $"the unhandled task failure must fault the instance. {observed}");

        var (incidentStatus, incident) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{TaskOutput}/instances/{id}/incidents/active", null, Headers());
        Assert.True(incidentStatus == HttpStatusCode.OK, $"expected the active incident, got {(int)incidentStatus}: {Trim(incident)}");
        Assert.Contains("returned a JSON array", incident);

        // A retry carrying an array body is refused BEFORE the unfault: the instance stays Faulted and retryable.
        var (retryStatus, retryBody) = await SendRawJsonAsync(HttpMethod.Post,
            $"api/v1/core/workflows/{TaskOutput}/instances/{id}/retry?sync=true", $$"""{"attributes": {{ArrayBody}} }""", Headers());
        Assert.True(retryStatus == HttpStatusCode.BadRequest, $"expected 400, got {(int)retryStatus}: {Trim(retryBody)}");
        Assert.Contains(Refused, retryBody);
        var (_, statusAfterRetry) = await GetInstanceStateAsync(TaskOutput, id);
        Assert.Equal("F", statusAfterRetry);
    }
}
