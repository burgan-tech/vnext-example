using System.Net;
using System.Text.Json.Nodes;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.JsonPatchLab;

/// <summary>
/// What publish accepts for <c>inputFormat</c> (vnext#1233): <c>json-patch</c> on <c>updateData</c> only, never beside a
/// <c>mapping</c> or an <c>output</c> block, with an optional <c>scope</c> that is a camelCase JSON Pointer below the
/// root; <c>merge</c> takes no scope. Each case publishes a variant of <c>jpl-plain</c> under its own stable key through
/// <c>api/v1/definitions/publish</c>: a refused publish stores nothing, and an accepted one answers "already published"
/// on a re-run (publish is version-immutable), which counts as accepted.
/// </summary>
public class JsonPatchLabPublishTests : JsonPatchLabTestBase
{
    public JsonPatchLabPublishTests(VNextTestEnvironment environment) : base(environment) { }

    private static readonly JsonNode Mapping = JsonNode.Parse("""
        { "location": "./src/JplFailOnHeaderMapping.csx", "code": "dXNpbmcgU3lzdGVtOw==" }
        """)!;

    private static JsonObject Variant(string tag)
    {
        var path = Path.Combine(RepoRoot(), "core", "Workflows", "json-patch-lab", "jpl-plain.json");
        var definition = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        definition["key"] = $"jpl-publish-{tag}";
        var attributes = definition["attributes"]!.AsObject();
        attributes["updateData"]!.AsObject()["onExecutionTasks"] = new JsonArray();
        return definition;
    }

    private static JsonObject UpdateData(JsonObject definition) => definition["attributes"]!["updateData"]!.AsObject();

    private static JsonObject Touch(JsonObject definition) =>
        definition["attributes"]!["states"]![0]!["transitions"]![0]!.AsObject();

    private Task<(HttpStatusCode Status, string Body)> PublishAsync(JsonObject definition) =>
        SendRawJsonAsync(HttpMethod.Post, "api/v1/definitions/publish", definition.ToJsonString(), Headers());

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "vnext.config.json"))) return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("vnext.config.json not found above " + AppContext.BaseDirectory);
    }

    private async Task AssertRefusedAsync(JsonObject definition, string because)
    {
        var (status, body) = await PublishAsync(definition);
        Assert.True((int)status is >= 400 and < 500, $"{because}: publish answered {(int)status} {Trim(body)}");
        Assert.Contains("inputFormat", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/documents")]
    [InlineData("/profile/address")]
    [InlineData("/a~1b")]
    public async Task JsonPatchOnUpdateData_IsPublished(string? scope)
    {
        var definition = Variant(scope switch { null => "ok", "/documents" => "ok-documents", "/profile/address" => "ok-nested", _ => "ok-escaped" });
        UpdateData(definition)["inputFormat"] = scope is null
            ? new JsonObject { ["type"] = "json-patch" }
            : new JsonObject { ["type"] = "json-patch", ["scope"] = scope };

        AssertPublished(await PublishAsync(definition));
    }

    private static void AssertPublished((HttpStatusCode Status, string Body) response)
    {
        var alreadyThere = response.Status == HttpStatusCode.Conflict
                           || response.Body.Contains("already", StringComparison.OrdinalIgnoreCase);
        Assert.True((int)response.Status < 300 || alreadyThere, $"publish answered {(int)response.Status} {Trim(response.Body)}");
    }

    [Fact]
    public async Task AnExplicitMerge_IsPublished_SameAsLeavingInputFormatOut()
    {
        var definition = Variant("merge");
        UpdateData(definition)["inputFormat"] = new JsonObject { ["type"] = "merge" };
        Touch(definition)["inputFormat"] = new JsonObject { ["type"] = "merge" };

        AssertPublished(await PublishAsync(definition));
    }

    [Fact]
    public async Task JsonPatch_OnAStateTransition_IsRefused()
    {
        var definition = Variant("state");
        Touch(definition)["inputFormat"] = new JsonObject { ["type"] = "json-patch" };
        await AssertRefusedAsync(definition, "json-patch on a state transition");
    }

    [Fact]
    public async Task JsonPatch_OnTheStartTransition_IsRefused()
    {
        var definition = Variant("start");
        definition["attributes"]!["startTransition"]!.AsObject()["inputFormat"] = new JsonObject { ["type"] = "json-patch" };
        await AssertRefusedAsync(definition, "json-patch on the start transition");
    }

    [Fact]
    public async Task JsonPatch_BesideAMapping_IsRefused()
    {
        var definition = Variant("mapping");
        UpdateData(definition)["inputFormat"] = new JsonObject { ["type"] = "json-patch" };
        UpdateData(definition)["mapping"] = Mapping.DeepClone();
        await AssertRefusedAsync(definition, "json-patch beside a mapping");
    }

    [Theory]
    [InlineData("")]
    [InlineData("documents")]
    [InlineData("/Documents")]
    [InlineData("/list/-")]
    [InlineData("/a~2b")]
    public async Task AnInvalidScope_IsRefused(string scope)
    {
        var definition = Variant("bad-scope");
        UpdateData(definition)["inputFormat"] = new JsonObject { ["type"] = "json-patch", ["scope"] = scope };
        await AssertRefusedAsync(definition, $"scope '{scope}'");
    }

    [Fact]
    public async Task AScopeOnMerge_IsRefused()
    {
        var definition = Variant("merge-scope");
        UpdateData(definition)["inputFormat"] = new JsonObject { ["type"] = "merge", ["scope"] = "/documents" };
        await AssertRefusedAsync(definition, "merge with a scope");
    }

    [Fact]
    public async Task AnUnknownType_IsRefused()
    {
        var definition = Variant("type");
        UpdateData(definition)["inputFormat"] = new JsonObject { ["type"] = "xml-patch" };
        await AssertRefusedAsync(definition, "inputFormat.type xml-patch");
    }
}
