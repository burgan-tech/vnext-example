using System.Net;
using Core.IntegrationTests.Infrastructure;
using Xunit;

namespace Core.IntegrationTests.Tests.JsonPatchLab;

/// <summary>
/// The two configuration keys of JSON Patch input (vnext#1233), which only a runtime started with them can show. Each
/// test runs only when <c>VNEXT_JPL_RUNTIME</c> names the configuration the orchestration host was started with, and
/// is skipped otherwise — a default runtime cannot exercise either key. How to start the host for each: the lab README.
/// <list type="bullet">
/// <item><c>VNEXT_JPL_RUNTIME=max-operations-3</c>: <c>WorkflowExecution__InstanceDataWrite__JsonPatchMaxOperations=3</c>.</item>
/// <item><c>VNEXT_JPL_RUNTIME=json-patch-off</c>: <c>WorkflowExecution__InstanceDataWrite__JsonPatchInput=false</c>.</item>
/// </list>
/// </summary>
public class JsonPatchLabRuntimeConfigTests : JsonPatchLabTestBase
{
    public JsonPatchLabRuntimeConfigTests(VNextTestEnvironment environment) : base(environment) { }

    private static void RequireRuntime(string profile)
    {
        var current = System.Environment.GetEnvironmentVariable("VNEXT_JPL_RUNTIME");
        Skip.IfNot(string.Equals(current, profile, StringComparison.Ordinal),
            $"needs the orchestration host started with the '{profile}' configuration and VNEXT_JPL_RUNTIME={profile} " +
            $"(now '{current ?? "unset"}') — see Tests/JsonPatchLab/README.md");
    }

    private static string Ops(int count) => "[" + string.Join(",", Enumerable.Range(0, count)
        .Select(i => $$"""{ "op": "add", "path": "/profile/k{{i}}", "value": {{i}} }""")) + "]";

    [SkippableFact]
    public async Task ALoweredOperationLimit_RefusesOneMore()
    {
        RequireRuntime("max-operations-3");
        var (id, before) = await StartSeededAsync(Plain, "max3-over");
        await AssertRefusedUnchangedAsync(Plain, id, before, await PatchAsync(Plain, id, Ops(4)), HttpStatusCode.BadRequest, Malformed);
    }

    [SkippableFact]
    public async Task ALoweredOperationLimit_AppliesUpToIt()
    {
        RequireRuntime("max-operations-3");
        var (id, _) = await StartSeededAsync(Plain, "max3-at");
        AssertOk(await PatchAsync(Plain, id, Ops(3)), "3 operations");
        Assert.Equal(2, (await GetAttributesAsync(Plain, id)).GetProperty("profile").GetProperty("k2").GetInt32());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchedOff_EveryJsonPatchRequest_IsRefused_NeverReadAsAMerge(bool sync)
    {
        RequireRuntime("json-patch-off");
        var (id, before) = await StartSeededAsync(Plain, "off");
        var response = await PatchAsync(Plain, id, """[ { "op": "replace", "path": "/profile/city", "value": "Off" } ]""", sync);
        await AssertRefusedUnchangedAsync(Plain, id, before, response, HttpStatusCode.BadRequest, PatchDisabled);
    }

    [SkippableFact]
    public async Task SwitchedOff_MergeKeepsWorking()
    {
        RequireRuntime("json-patch-off");
        var (id, _) = await StartSeededAsync(Merge, "off-merge");
        AssertOk(await SendAsync(Merge, id, Update, """{ "attributes": { "profile": { "zip": "5" } } }"""), "merge");
        Assert.Equal("5", (await GetAttributesAsync(Merge, id)).GetProperty("profile").GetProperty("zip").GetString());
    }
}
