using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.RoleMatrixLab;

/// <summary>
/// List queries over protected master-schema fields (council 2026-11-30-query-leak-protected-fields). Group keys and
/// aggregates used to be computed from the raw stored value and returned as computed: a caller for whom every read
/// surface masks or prunes a field read it raw through <c>groupBy</c> / <c>max</c>. Now a group key or aggregate on an
/// <c>x-roles</c> / <c>x-masking</c> field the caller cannot read on every instance — or on its parent object — is
/// 400 <c>Validation:900010</c>. Only static roles open a field to a query; an instance-bound grant closes it for all.
/// <para>
/// Fixture: <c>role-matrix-lab</c> (master schema <c>role-matrix-master</c> 1.0.4), seeded by <c>SeedCaseMapping</c>:
/// <c>maskedForAll</c> (mask, no exemption), <c>maskedExceptAuditor</c> (mask, auditor exempt), <c>customer.tckn</c>
/// (mask, auditor exempt), <c>riskScore</c> (x-roles allow auditor), <c>ownerNote</c> (x-roles allow
/// <c>$InstanceStarter</c>), <c>hashedCustomerNo</c> (hash). Every query is scoped to the test's own instance by id.
/// The local core runs with <c>EnforceMasterSchemaFiltering=true</c> (host appsettings): filters and sorts on these
/// fields were already refused there (they cannot declare <c>x-filterOperators</c>); group keys and aggregates were not.
/// </para>
/// </summary>
public class SchemaFieldListQueryTests : RoleMatrixLabTestBase
{
    private const string RefusedCode = "900010";

    public SchemaFieldListQueryTests(VNextTestEnvironment environment) : base(environment) { }

    private async Task<(HttpStatusCode Status, string Body)> GroupAsync(
        string instanceId, string groupByJson, string? roles, string? actSub = null)
    {
        var envelope = $$$"""{"filter":{"id":{"eq":"{{{instanceId}}}"}},"groupBy":{{{groupByJson}}}}""";
        var url = $"api/v1/core/workflows/{Workflow}/instances?pageSize=10&filter={Uri.EscapeDataString(envelope)}";
        return await SendRawAsync(HttpMethod.Get, url, headers: HeadersFor(roles, actSub));
    }

    private static JsonElement OnlyGroup(string body)
    {
        var items = JsonDocument.Parse(body).RootElement.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        return items[0].Clone();
    }

    private static void AssertRefused((HttpStatusCode Status, string Body) response, string what)
    {
        Assert.True(response.Status == HttpStatusCode.BadRequest,
            $"{what}: expected 400, got {(int)response.Status} — the raw value leaks: {response.Body}");
        Assert.Contains(RefusedCode, response.Body);
        Assert.DoesNotContain("x-masking", response.Body);
        Assert.DoesNotContain("x-roles", response.Body);
        Assert.DoesNotContain(Auditor, response.Body);
    }

    [Fact]
    public async Task GroupingByAMaskedField_IsRefused_ForEveryCaller()
    {
        var instanceId = await StartCaseAsync("lq-mask");

        foreach (var role in new[] { Viewer, Auditor })
            AssertRefused(await GroupAsync(instanceId, """{"fields":["attributes.maskedForAll"]}""", role), $"{role} groupBy maskedForAll");
    }

    [Fact]
    public async Task AnAggregateOfAMaskedField_GroupedById_IsRefused_UnlessTheCallerIsExempt()
    {
        var instanceId = await StartCaseAsync("lq-agg");
        const string query = """{"fields":["id"],"aggregations":{"max":"maskedExceptAuditor"}}""";

        AssertRefused(await GroupAsync(instanceId, query, Viewer), "viewer max(maskedExceptAuditor)");

        var (status, body) = await GroupAsync(instanceId, query, Auditor);
        Assert.True(status == HttpStatusCode.OK, $"the exempt auditor lost the aggregate: {(int)status} {body}");
        Assert.Equal("12345678901", OnlyGroup(body).GetProperty("max").ToString());
    }

    [Fact]
    public async Task GroupingByTheParentOfAMaskedField_IsRefused()
    {
        // The key of an object group is the object's whole JSON text: customer.tckn would come back raw inside it.
        var instanceId = await StartCaseAsync("lq-parent");

        AssertRefused(await GroupAsync(instanceId, """{"fields":["attributes.customer"]}""", Viewer), "viewer groupBy customer");
    }

    [Fact]
    public async Task GroupingByAnXRolesField_IsRefusedForAViewer_AndServedToTheAllowedAuditor()
    {
        var instanceId = await StartCaseAsync("lq-roles");
        const string query = """{"fields":["attributes.riskScore"]}""";

        AssertRefused(await GroupAsync(instanceId, query, Viewer), "viewer groupBy riskScore");

        var (status, body) = await GroupAsync(instanceId, query, Auditor);
        Assert.True(status == HttpStatusCode.OK, $"the allowed auditor lost the group: {(int)status} {body}");
        Assert.Equal("72", OnlyGroup(body).GetProperty("name").GetString());
    }

    [Fact]
    public async Task AnInstanceBoundGrant_ClosesTheFieldToQueries_EvenForTheStarter()
    {
        // ownerNote is "allow $InstanceStarter": readable on the starter's own instance, but a list spans other
        // instances, so no caller may group on it.
        var instanceId = await StartCaseAsync("lq-owner", Approver, StarterActor);

        AssertRefused(await GroupAsync(instanceId, """{"fields":["attributes.ownerNote"]}""", Approver, StarterActor),
            "starter groupBy ownerNote");
    }

    [Fact]
    public async Task AHashedField_AndAnUnguardedField_StillGroup()
    {
        var instanceId = await StartCaseAsync("lq-free");

        var (status, body) = await GroupAsync(instanceId, """{"fields":["attributes.hashedCustomerNo"]}""", Viewer);
        Assert.True(status == HttpStatusCode.OK, $"hash group refused: {(int)status} {body}");
        Assert.StartsWith("HASHED:", OnlyGroup(body).GetProperty("name").GetString());

        (status, body) = await GroupAsync(instanceId, """{"fields":["attributes.caseRef"],"aggregations":{"count":true}}""", Viewer);
        Assert.True(status == HttpStatusCode.OK, $"unguarded group refused: {(int)status} {body}");
        Assert.Equal(1, OnlyGroup(body).GetProperty("count").GetInt32());
    }
}
