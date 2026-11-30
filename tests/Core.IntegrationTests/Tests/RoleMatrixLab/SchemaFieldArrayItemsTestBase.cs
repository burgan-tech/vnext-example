using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.RoleMatrixLab;

/// <summary>
/// Shared plumbing for the array-item field-protection suites (vnext#1261): the two sibling flows
/// <c>role-matrix-items</c> (<c>x-roles</c> inside <c>items</c>) and <c>role-matrix-items-mask</c> (<c>x-masking</c> inside
/// <c>items</c>). Every read goes through the lab's own helpers with the flow key passed explicitly — the base class's
/// <see cref="RoleMatrixLabTestBase.Workflow"/> is <c>role-matrix-lab</c>.
/// <para>
/// Instances are started with an instance <c>key</c> (start envelope <c>{ key, attributes }</c>) so the list surface can be
/// read filtered to exactly this instance (<c>{"key":{"eq":…}}</c>) instead of hoping it is on the first page.
/// </para>
/// </summary>
public abstract class SchemaFieldArrayItemsTestBase : RoleMatrixLabTestBase
{
    /// <summary>
    /// The write guard's refusal (vnext#1261 PR-A): a direct client merge whose body carries an array above an item path
    /// that is hidden from, or masked for, this caller — whatever the array holds — is refused before admission.
    /// </summary>
    protected const string WriteGuardCode = "Instance:100056";

    protected SchemaFieldArrayItemsTestBase(VNextTestEnvironment environment) : base(environment) { }

    // ── lifecycle ────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts <paramref name="flow"/> with an instance key and <paramref name="attributes"/> as the start body, and waits
    /// for it to settle. Returns the instance id and key.
    /// </summary>
    protected async Task<(string Id, string Key)> StartKeyedAsync(string flow, string tag, object attributes, string? roles)
    {
        var key = $"{tag}-{Guid.NewGuid():N}";
        var (status, raw) = await SendRawAsync(HttpMethod.Post,
            $"api/v1/core/workflows/{flow}/instances/start?sync=true",
            new { key, attributes }, HeadersFor(roles));
        Assert.True((int)status < 400, $"start of {flow} answered {(int)status}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        var id = doc.RootElement.GetProperty("id").GetString()
                 ?? throw new InvalidOperationException($"start of {flow} carried no id: {raw}");

        await WaitUntilSettledAsync(flow, id, roles);
        await AssertNotFaultedAsync(flow, id, roles);
        return (id, key);
    }

    /// <summary>A transition run with <c>?sync=true</c>, status and raw body preserved (a 400 is what some tests want).</summary>
    protected Task<(HttpStatusCode Status, string Raw)> PatchSyncAsync(
        string flow, string instanceId, string transitionKey, object body, string? roles) =>
        SendRawAsync(new HttpMethod("PATCH"),
            $"api/v1/core/workflows/{flow}/instances/{instanceId}/transitions/{transitionKey}?sync=true",
            body, HeadersFor(roles));

    /// <summary>Asserts a sync transition was accepted (200) and returns the parsed response root.</summary>
    protected async Task<JsonElement> PatchSyncAcceptedAsync(
        string flow, string instanceId, string transitionKey, object body, string? roles)
    {
        var (status, raw) = await PatchSyncAsync(flow, instanceId, transitionKey, body, roles);
        Assert.True(status == HttpStatusCode.OK, $"'{transitionKey}' as {Who(roles)} answered {(int)status}: {raw}");
        await AssertNotFaultedAsync(flow, instanceId, roles);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Asserts the request was refused before admission: 400 with <paramref name="code"/> (the write guard's
    /// <see cref="WriteGuardCode"/> by default) — the instance is neither faulted nor moved.
    /// </summary>
    protected async Task AssertRefusedByTheWriteGuardAsync(
        string flow, string instanceId, string transitionKey, object body, string? roles, string code = WriteGuardCode)
    {
        var (status, raw) = await PatchSyncAsync(flow, instanceId, transitionKey, body, roles);

        Assert.True(status == HttpStatusCode.BadRequest,
            $"'{transitionKey}' as {Who(roles)} with {JsonSerializer.Serialize(body)} answered {(int)status} (expected 400 {code}): {raw}");
        Assert.Contains(code, raw);

        await AssertNotFaultedAsync(flow, instanceId, Auditor);
        var (state, instanceStatus) = await GetInstanceStateAsync(flow, instanceId, Auditor);
        Assert.Equal("drafting", state);
        Assert.Equal("A", instanceStatus);
    }

    // ── read surfaces ────────────────────────────────────────────────────────

    /// <summary>The data function's attributes for this caller; the unguarded <c>caseRef</c> must be there.</summary>
    protected async Task<JsonElement> DataAsync(string flow, string instanceId, string? roles)
    {
        var (status, attributes) = await GetDataAttributesAsync(instanceId, roles, flow);
        Assert.True(status == HttpStatusCode.OK, $"data function as {Who(roles)} answered {(int)status}");
        Assert.True(Has(attributes, "caseRef"), $"the unguarded caseRef is missing for {Who(roles)}: {attributes}");
        return attributes;
    }

    /// <summary>The data function's raw body — for "this value appears nowhere" assertions.</summary>
    protected async Task<string> DataRawAsync(string flow, string instanceId, string? roles)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{flow}/instances/{instanceId}/functions/data", headers: HeadersFor(roles));
        Assert.True(status == HttpStatusCode.OK, $"data function as {Who(roles)} answered {(int)status}: {raw}");
        return raw;
    }

    /// <summary>Instance GET's <c>attributes</c> for this caller.</summary>
    protected async Task<JsonElement> InstanceAttributesAsync(string flow, string instanceId, string? roles)
    {
        var instance = await Api.GetInstanceAsync(flow, instanceId, HeadersFor(roles));
        return instance.Body.GetProperty("attributes").Clone();
    }

    /// <summary>The list item for this instance, read with a filter on its key, and its <c>attributes</c>.</summary>
    protected async Task<JsonElement> ListedAttributesAsync(string flow, string instanceId, string key, string? roles)
    {
        var filter = Uri.EscapeDataString(JsonSerializer.Serialize(new { key = new { eq = key } }));
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{flow}/instances?filter={filter}&pageSize=10", headers: HeadersFor(roles));
        Assert.True(status == HttpStatusCode.OK, $"list as {Who(roles)} answered {(int)status}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        var item = FindItem(doc.RootElement, instanceId);
        Assert.True(item.HasValue, $"instance {instanceId} (key {key}) is not on the key-filtered list: {raw}");
        return item!.Value.GetProperty("attributes").Clone();
    }

    /// <summary>
    /// The list scoped to one case by key, grouped by <paramref name="groupByJson"/>; status and raw body. Syntax as in
    /// RowSecurityLab <c>CallerFilterAndGroupingTests</c> G-2 (string route): <c>groupBy</c> is its own query parameter,
    /// <c>{"fields":[…],"aggregations":{…}}</c>, next to a plain filter (vnext <c>docs/runtime/instance-filtering-and-queries.md</c>).
    /// </summary>
    protected Task<(HttpStatusCode Status, string Raw)> GroupedListAsync(string flow, string key, string groupByJson, string? roles)
    {
        var filter = Uri.EscapeDataString(JsonSerializer.Serialize(new { key = new { eq = key } }));
        return SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{flow}/instances?pageSize=10&filter={filter}&groupBy={Uri.EscapeDataString(groupByJson)}",
            headers: HeadersFor(roles));
    }

    /// <summary>
    /// The recorded request body of the history row for <paramref name="transitionKey"/>, as served to this caller by
    /// <c>GET …/instances/{id}/transitions</c>. An enveloped start records its <c>attributes</c>; an <c>attributes</c>
    /// wrapper is unwrapped defensively should a runtime record the envelope instead.
    /// </summary>
    protected async Task<JsonElement> HistoryBodyAsync(string flow, string instanceId, string transitionKey, string? roles)
    {
        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{flow}/instances/{instanceId}/transitions", headers: HeadersFor(roles));
        Assert.True(status == HttpStatusCode.OK, $"history as {Who(roles)} answered {(int)status}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        foreach (var row in doc.RootElement.GetProperty("transitions").EnumerateArray())
        {
            if (row.GetProperty("transitionId").GetString() != transitionKey) continue;

            Assert.True(row.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object,
                $"the {transitionKey} history row carries no body object for {Who(roles)}: {row}");
            if (body.TryGetProperty("attributes", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                body = wrapped;
            return body.Clone();
        }

        Assert.Fail($"history holds no {transitionKey} row: {raw}");
        return default;
    }

    // ── JSON helpers ─────────────────────────────────────────────────────────

    /// <summary>The named property, which must be an array.</summary>
    protected static JsonElement ArrayAt(JsonElement node, string property)
    {
        Assert.True(node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var value)
                    && value.ValueKind == JsonValueKind.Array,
            $"'{property}' is not an array here: {node}");
        return node.GetProperty(property);
    }

    protected static string? Str(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    protected static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText()).ToArray();

    protected static string Who(string? roles) => roles ?? "<no roles>";

    /// <summary>Depth-first search for the list item whose <c>id</c> is <paramref name="instanceId"/>.</summary>
    private static JsonElement? FindItem(JsonElement node, string instanceId)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                string.Equals(id.GetString(), instanceId, StringComparison.OrdinalIgnoreCase) &&
                node.TryGetProperty("attributes", out _))
                return node.Clone();
            foreach (var property in node.EnumerateObject())
                if (FindItem(property.Value, instanceId) is { } hit) return hit;
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in node.EnumerateArray())
                if (FindItem(element, instanceId) is { } hit) return hit;
        }

        return null;
    }
}
