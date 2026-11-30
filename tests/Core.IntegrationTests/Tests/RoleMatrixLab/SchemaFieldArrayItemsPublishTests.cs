using System.Net;
using System.Text.Json.Nodes;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.RoleMatrixLab;

/// <summary>
/// Publish rules for field protection under array <c>items</c> (vnext#1261, one PR, not a breaking change). Each case
/// publishes an ad-hoc master schema (key <c>role-matrix-items-probe</c>, a fresh version per call — publish is
/// version-immutable) the way <c>SchemaRolesLabTests</c> does, and asserts the status:
/// <list type="bullet">
/// <item>Published WITH A WARNING (200, the warning is only logged): <c>x-roles</c> where the runtime never reads it —
/// on the <c>items</c> schema itself, under <c>$defs</c>/<c>$ref</c>, under <c>additionalProperties</c>. It always
/// published, so it keeps publishing; the field stays unprotected there.</item>
/// <item>Refused (400): a malformed grant inside an item property's <c>x-roles</c>, and a masked item value under an array
/// that declares a filter keyword (an <c>includes</c> filter would be a guessing oracle).</item>
/// <item>Accepted (200): <c>x-encryption</c> (encrypt and hash) under items, the three lab schemas, and the clean twins.</item>
/// </list>
/// A runtime without the fix accepts <c>x-roles</c> anywhere and refuses <c>x-masking</c> / <c>x-encryption</c> under items
/// outright: there the malformed-grant refusal and every masking/encryption positive are red.
/// </summary>
public class SchemaFieldArrayItemsPublishTests : RoleMatrixLabTestBase
{
    private const string ProbeKey = "role-matrix-items-probe";

    public SchemaFieldArrayItemsPublishTests(VNextTestEnvironment environment) : base(environment) { }

    // ── published with a warning ─────────────────────────────────────────────

    /// <summary>
    /// <c>x-roles</c> belongs on the array property (or on an item PROPERTY); on the <c>items</c> schema itself it is never
    /// read. Not a breaking change: it publishes, with a logged warning.
    /// </summary>
    [Fact]
    public Task XRolesOnTheItemsSchemaItself_PublishesWithAWarning() =>
        AssertAcceptedAsync(Properties(new JsonObject
        {
            ["tags"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string", ["x-roles"] = AllowAuditor() }
            }
        }));

    [Fact]
    public Task XRolesUnderADefsDefinitionReferencedByItems_PublishesWithAWarning() =>
        AssertAcceptedAsync(new JsonObject
        {
            ["type"] = "object",
            ["$defs"] = new JsonObject
            {
                ["row"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["label"] = new JsonObject { ["type"] = "string" },
                        ["secret"] = new JsonObject { ["type"] = "string", ["x-roles"] = AllowAuditor() }
                    }
                }
            },
            ["properties"] = new JsonObject
            {
                ["rows"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/row" } }
            }
        });

    [Fact]
    public Task XRolesUnderAdditionalProperties_PublishesWithAWarning() =>
        AssertAcceptedAsync(Properties(new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = new JsonObject { ["type"] = "string", ["x-roles"] = AllowAuditor() }
            }
        }));

    // ── refused ──────────────────────────────────────────────────────────────

    /// <summary>
    /// An <c>includes</c> filter on the array matches partial element objects, so it would answer "is the masked value
    /// X?" — any filter keyword on an ancestor of an item-level mask is refused.
    /// </summary>
    [Fact]
    public Task XMaskingOnAnItemProperty_UnderAnArrayDeclaringIncludes_IsRefused() =>
        AssertRefusedAsync(Properties(Cards(filterOperators: true)));

    /// <summary>
    /// A grant without a role inside an item property's <c>x-roles</c>: a lenient parse would drop it and could turn an
    /// allow-list into a blacklist (fail open), so it is refused at publish.
    /// </summary>
    [Fact]
    public Task AMalformedGrantInAnItemPropertysXRoles_IsRefused() =>
        AssertRefusedAsync(Properties(new JsonObject
        {
            ["documents"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["addedBy"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["x-roles"] = new JsonArray(new JsonObject { ["grant"] = "allow" })
                        }
                    }
                }
            }
        }));

    // ── accepted ─────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>x-encryption</c> inside items is applied per element (each value its own token / digest), so it publishes — it
    /// was refused before the fix.
    /// </summary>
    [Theory]
    [InlineData("encrypt")]
    [InlineData("hash")]
    public Task EncryptionUnderItems_Publishes(string type) =>
        AssertAcceptedAsync(Properties(new JsonObject
        {
            ["documents"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["ssn"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["x-encryption"] = new JsonObject { ["type"] = type }
                        }
                    }
                }
            }
        }));

    /// <summary>The committed lab master schemas publish (content republished under the probe key and a fresh version).</summary>
    [Theory]
    [InlineData("role-matrix-items-master.json")]
    [InlineData("role-matrix-items-mask-master.json")]
    [InlineData("role-matrix-items-encrypt-master.json")]
    public async Task TheLabSchemas_Publish(string file)
    {
        var component = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(RepoRoot, "core", "Schemas", "role-matrix-lab", file)))!.AsObject();
        var schema = component["attributes"]!["schema"]!.AsObject().DeepClone().AsObject();
        schema.Remove("$id"); // the probe key is not the committed component's

        await AssertAcceptedAsync(schema);
    }

    /// <summary>Where <c>x-roles</c> belongs: on the array property and on an item property — publishes (no warning).</summary>
    [Fact]
    public Task XRolesOnTheArrayProperty_AndOnAnItemProperty_Publishes() =>
        AssertAcceptedAsync(Properties(new JsonObject
        {
            ["tags"] = new JsonObject
            {
                ["type"] = "array",
                ["x-roles"] = AllowAuditor(),
                ["items"] = new JsonObject { ["type"] = "string" }
            },
            ["documents"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["addedBy"] = new JsonObject { ["type"] = "string", ["x-roles"] = AllowAuditor() }
                    }
                }
            }
        }));

    /// <summary>Clean twin of the <c>includes</c> refusal: the same masked item property without the filter keyword publishes.</summary>
    [Fact]
    public Task XMaskingOnAnItemProperty_WithoutAFilterKeyword_Publishes() =>
        AssertAcceptedAsync(Properties(Cards(filterOperators: false)));

    // ── helpers ──────────────────────────────────────────────────────────────

    private async Task AssertRefusedAsync(JsonObject schema)
    {
        var (status, body) = await PublishProbeAsync(schema);
        Assert.True(status == HttpStatusCode.BadRequest,
            $"expected 400, publish answered {(int)status}: {body}\nschema: {schema.ToJsonString()}");
    }

    private async Task AssertAcceptedAsync(JsonObject schema)
    {
        var (status, body) = await PublishProbeAsync(schema);
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created,
            $"expected 200, publish answered {(int)status}: {body}\nschema: {schema.ToJsonString()}");
    }

    private static JsonObject Properties(JsonObject properties) =>
        new() { ["type"] = "object", ["properties"] = properties };

    private static JsonArray AllowAuditor() =>
        new(new JsonObject { ["role"] = Auditor, ["grant"] = "allow" });

    private static JsonObject Cards(bool filterOperators)
    {
        var cards = new JsonObject
        {
            ["type"] = "array",
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["holder"] = new JsonObject { ["type"] = "string" },
                    ["pan"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["x-masking"] = new JsonObject
                        {
                            ["operator"] = "mask",
                            ["params"] = new JsonObject { ["keepLast"] = 4 }
                        }
                    }
                }
            }
        };
        if (filterOperators) cards["x-filterOperators"] = new JsonArray("includes");
        return new JsonObject { ["cards"] = cards };
    }

    /// <summary>A fresh master-schema component around <paramref name="schema"/> (unique version: publish is version-immutable).</summary>
    private Task<(HttpStatusCode Status, string Body)> PublishProbeAsync(JsonObject schema)
    {
        var component = new JsonObject
        {
            ["key"] = ProbeKey,
            ["version"] = $"9.{DateTime.UtcNow:yyMMdd}.{Random.Shared.Next(1, int.MaxValue)}",
            ["domain"] = "core",
            ["flow"] = "sys-schemas",
            ["flowVersion"] = "1.0.0",
            ["tags"] = new JsonArray("integration-test", "role-matrix-lab", "array-items"),
            ["attributes"] = new JsonObject { ["type"] = "master", ["schema"] = schema }
        };

        return SendRawJsonAsync(HttpMethod.Post, "api/v1/definitions/publish", component.ToJsonString(), Headers());
    }

    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "vnext.config.json"))) return directory.FullName;
                directory = directory.Parent;
            }

            throw new InvalidOperationException("vnext.config.json not found above " + AppContext.BaseDirectory);
        }
    }
}
