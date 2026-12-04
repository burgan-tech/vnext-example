using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.JsonPatchLab;

/// <summary>
/// An <c>updateData</c> transition declared with <c>inputFormat: { type: "json-patch" }</c> takes an RFC 6902 JSON
/// Patch document (vnext#1233): <c>add</c>, <c>remove</c> and <c>replace</c>, applied in order and all or nothing to
/// the stored data, as the top-level array body only. Each test pins one rule of that contract against the locally
/// built runtime: the apply itself (objects, arrays, null), the RFC conflicts, the platform rules on top of the RFC,
/// the body shape, the scope, sync and async, the history, field security, the transition schema and retry — and that
/// merge, everywhere it was used before, still behaves exactly as before.
/// </summary>
public class JsonPatchLabTests : JsonPatchLabTestBase
{
    public JsonPatchLabTests(VNextTestEnvironment environment) : base(environment) { }

    // ── the apply ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sync_ReplaceRemoveAdd_OnArraysAndObjects_AreAppliedInOrder()
    {
        var (id, before) = await StartSeededAsync(Plain, "apply");
        var response = await PatchAsync(Plain, id, """
            [
              { "op": "replace", "path": "/documents/0/title", "value": "a2" },
              { "op": "remove",  "path": "/documents/1" },
              { "op": "add",     "path": "/documents/-", "value": { "title": "d" } },
              { "op": "add",     "path": "/profile/zip", "value": "34000" },
              { "op": "remove",  "path": "/profile/nickname" }
            ]
            """);

        AssertOk(response, "patch");
        var after = await GetAttributesAsync(Plain, id);
        Assert.Equal(new[] { "a2", "c", "d" }, Titles(after));
        // Members, not raw text: the stored form orders keys its own way.
        var profile = after.GetProperty("profile").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString(), StringComparer.Ordinal);
        Assert.Equal(new Dictionary<string, string?> { ["city"] = "Istanbul", ["zip"] = "34000" }, profile);
        Assert.Equal(JsonDocument.Parse(before).RootElement.GetProperty("caseRef").GetString(),
            after.GetProperty("caseRef").GetString());
        await AssertNotFaultedAsync(Plain, id);
    }

    [Fact]
    public async Task Sync_TheResponse_CarriesTheInstanceAtRest()
    {
        var (id, _) = await StartSeededAsync(Plain, "response");
        var response = await PatchAsync(Plain, id, """[ { "op": "replace", "path": "/profile/city", "value": "Konya" } ]""");

        AssertOk(response, "patch");
        var body = JsonDocument.Parse(response.Body).RootElement;
        Assert.Equal(id, body.GetProperty("id").GetString());
        Assert.Equal("A", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Sync_AddAtAnIndex_InsertsAndShiftsTheRest()
    {
        var (id, _) = await StartSeededAsync(Plain, "insert");
        AssertOk(await PatchAsync(Plain, id, """[ { "op": "add", "path": "/documents/1", "value": { "title": "x" } } ]"""), "insert");
        Assert.Equal(new[] { "a", "x", "b", "c" }, Titles(await GetAttributesAsync(Plain, id)));
    }

    [Fact]
    public async Task Sync_ANullValue_IsStored()
    {
        var (id, _) = await StartSeededAsync(Plain, "null");
        AssertOk(await PatchAsync(Plain, id, """[ { "op": "replace", "path": "/profile/nickname", "value": null } ]"""), "null");

        var profile = (await GetAttributesAsync(Plain, id)).GetProperty("profile");
        Assert.True(profile.TryGetProperty("nickname", out var nickname), $"nickname was removed: {profile.GetRawText()}");
        Assert.Equal(JsonValueKind.Null, nickname.ValueKind);
    }

    [Fact]
    public async Task Sync_AnEmptyDocument_ChangesNothing_AndIsNotAnError()
    {
        var (id, before) = await StartSeededAsync(Plain, "empty");
        AssertOk(await PatchAsync(Plain, id, "[]"), "empty patch");
        Assert.Equal(before, (await GetAttributesAsync(Plain, id)).GetRawText());
        await AssertNotFaultedAsync(Plain, id);
    }

    // ── merge keeps behaving exactly as before ────────────────────────────────

    [Fact]
    public async Task Merge_UpdateData_StillMergesObjects_ReplacesArraysWhole_AndNeverClearsWithNull()
    {
        var (id, _) = await StartSeededAsync(Merge, "merge");
        var response = await SendAsync(Merge, id, Update, """
            { "attributes": { "documents": [ { "title": "z" } ], "profile": { "zip": "1", "nickname": null } } }
            """);

        AssertOk(response, "merge");
        var after = await GetAttributesAsync(Merge, id);
        Assert.Equal(new[] { "z" }, Titles(after)); // an array is replaced whole
        var profile = after.GetProperty("profile");
        Assert.Equal("Istanbul", profile.GetProperty("city").GetString()); // an untouched key survives
        Assert.Equal("1", profile.GetProperty("zip").GetString()); // a new key is added
        Assert.Equal("x", profile.GetProperty("nickname").GetString()); // a null never clears — why json-patch exists
    }

    [Fact]
    public async Task AMergeTransition_OnAFlowWhoseUpdateDataTakesJsonPatch_StillMerges()
    {
        var (id, _) = await StartSeededAsync(Plain, "touch");
        var response = await SendAsync(Plain, id, "jpl-touch", """{ "attributes": { "profile": { "zip": "2" } } }""");

        AssertOk(response, "jpl-touch");
        await WaitForInstanceStateAsync(Plain, id, "touched");
        var profile = (await GetAttributesAsync(Plain, id)).GetProperty("profile");
        Assert.Equal("2", profile.GetProperty("zip").GetString());
        Assert.Equal("Istanbul", profile.GetProperty("city").GetString());
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/merge-patch+json")]
    [InlineData("application/vnd.custom+json")]
    public async Task AMergeBody_WithAnyOtherJsonMediaType_IsAcceptedAsBefore(string mediaType)
    {
        var (id, _) = await StartSeededAsync(Merge, "merge-media");
        var response = await SendAsync(Merge, id, Update, """{ "attributes": { "profile": { "zip": "3" } } }""", mediaType: mediaType);

        AssertOk(response, mediaType);
        Assert.Equal("3", (await GetAttributesAsync(Merge, id)).GetProperty("profile").GetProperty("zip").GetString());
    }

    [Fact]
    public async Task AMergeBody_LabelledJsonPatch_IsNowRefused_415_TheOneMergeChange()
    {
        // Before vnext#1233 ASP.NET's JSON formatter read any application/*+json, so a merge envelope mislabelled
        // application/json-patch+json was merged. The media type now means JSON Patch, so a transition that reads a merge
        // body refuses it instead of guessing.
        var (id, before) = await StartSeededAsync(Merge, "merge-mislabelled");
        var response = await SendAsync(Merge, id, Update, """{ "attributes": { "profile": { "zip": "4" } } }""", mediaType: PatchMedia);
        await AssertRefusedUnchangedAsync(Merge, id, before, response, HttpStatusCode.UnsupportedMediaType, MediaNotSupported);
    }

    // ── RFC conflicts: all or nothing ─────────────────────────────────────────

    [Fact]
    public async Task Sync_AMissingTarget_Is409_NothingIsWritten_AndTheErrorNamesNoValue()
    {
        var (id, before) = await StartSeededAsync(Plain, "conflict");
        var response = await PatchAsync(Plain, id, """
            [
              { "op": "replace", "path": "/documents/0/title", "value": "JPL-NEVER-ECHOED-VALUE" },
              { "op": "remove",  "path": "/profile/missing" }
            ]
            """);

        await AssertRefusedUnchangedAsync(Plain, id, before, response, HttpStatusCode.Conflict, Conflict);
        Assert.Contains("/profile/missing", response.Body);
        Assert.DoesNotContain("JPL-NEVER-ECHOED-VALUE", response.Body);
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/documents/7/title", "value": "z" } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/documents/3" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/documents/4", "value": { "title": "z" } } ]""")]
    [InlineData("""[ { "op": "add", "path": "/nowhere/child", "value": 1 } ]""")]
    [InlineData("""[ { "op": "add", "path": "/caseRef/child", "value": 1 } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/documents/01/title", "value": "z" } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/documents/-" } ]""")]
    public async Task Sync_AnIndexOutOfRangeOrAMissingParent_Is409(string ops)
    {
        var (id, before) = await StartSeededAsync(Plain, "range");
        await AssertRefusedUnchangedAsync(Plain, id, before, await PatchAsync(Plain, id, ops), HttpStatusCode.Conflict, Conflict);
    }

    // ── platform rules on top of the RFC ──────────────────────────────────────

    [Theory]
    [InlineData("""[ { "op": "test", "path": "/caseRef", "value": "x" } ]""")]
    [InlineData("""[ { "op": "move", "from": "/profile/city", "path": "/profile/town" } ]""")]
    [InlineData("""[ { "op": "copy", "from": "/profile/city", "path": "/profile/town" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "", "value": {} } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/CaseRef", "value": "x" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/caseRef" } ]""")]
    [InlineData("""[ { "path": "/caseRef", "value": "x" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "caseRef", "value": "x" } ]""")]
    [InlineData("""[ 42 ]""")]
    public async Task AnOperationOutsideTheContract_IsRefused(string ops)
    {
        var (id, before) = await StartSeededAsync(Plain, "rules");
        await AssertRefusedUnchangedAsync(Plain, id, before, await PatchAsync(Plain, id, ops), HttpStatusCode.BadRequest, Malformed);
    }

    [Fact]
    public async Task MoreThanTheDefaultHundredOperations_IsRefused()
    {
        var (id, before) = await StartSeededAsync(Plain, "limit");
        var ops = "[" + string.Join(",", Enumerable.Range(0, 101)
            .Select(i => $$"""{ "op": "add", "path": "/profile/k{{i}}", "value": {{i}} }""")) + "]";
        await AssertRefusedUnchangedAsync(Plain, id, before, await PatchAsync(Plain, id, ops), HttpStatusCode.BadRequest, Malformed);
    }

    [Fact]
    public async Task ExactlyTheDefaultHundredOperations_IsApplied()
    {
        var (id, _) = await StartSeededAsync(Plain, "limit-ok");
        var ops = "[" + string.Join(",", Enumerable.Range(0, 100)
            .Select(i => $$"""{ "op": "add", "path": "/profile/k{{i}}", "value": {{i}} }""")) + "]";

        AssertOk(await PatchAsync(Plain, id, ops), "100 operations");
        Assert.Equal(99, (await GetAttributesAsync(Plain, id)).GetProperty("profile").GetProperty("k99").GetInt32());
    }

    [Fact]
    public async Task APointerLongerThanOneKiB_IsRefused()
    {
        var (id, before) = await StartSeededAsync(Plain, "long");
        var ops = $$"""[ { "op": "add", "path": "/profile/{{new string('k', 1100)}}", "value": 1 } ]""";
        await AssertRefusedUnchangedAsync(Plain, id, before, await PatchAsync(Plain, id, ops), HttpStatusCode.BadRequest, Malformed);
    }

    [Fact]
    public async Task APointerDeeperThanThirtyTwoSegments_IsRefused()
    {
        var (id, before) = await StartSeededAsync(Plain, "deep");
        var ops = $$"""[ { "op": "add", "path": "/{{string.Join("/", Enumerable.Repeat("a", 33))}}", "value": 1 } ]""";
        await AssertRefusedUnchangedAsync(Plain, id, before, await PatchAsync(Plain, id, ops), HttpStatusCode.BadRequest, Malformed);
    }

    // ── the body shape ────────────────────────────────────────────────────────

    [Fact]
    public async Task ThePatchInsideTheEnvelope_IsRefused()
    {
        var (id, before) = await StartSeededAsync(Plain, "envelope");
        var response = await PatchAsync(Plain, id, """{ "attributes": [ { "op": "remove", "path": "/caseRef" } ] }""");
        await AssertRefusedUnchangedAsync(Plain, id, before, response, HttpStatusCode.BadRequest, BodyRequired);
    }

    [Fact]
    public async Task AnObjectBody_OnAJsonPatchUpdateData_IsRefused()
    {
        var (id, before) = await StartSeededAsync(Plain, "object");
        var response = await PatchAsync(Plain, id, """{ "attributes": { "caseRef": "x" } }""");
        await AssertRefusedUnchangedAsync(Plain, id, before, response, HttpStatusCode.BadRequest, BodyRequired);
    }

    [Fact]
    public async Task ThePatchInRawPayloadMode_IsRefused()
    {
        var (id, before) = await StartSeededAsync(Plain, "rawmode");
        var response = await SendAsync(Plain, id, Update, """[ { "op": "remove", "path": "/caseRef" } ]""",
            extraHeaders: new Dictionary<string, string> { ["x-vnext-payload-mode"] = "raw" });
        await AssertRefusedUnchangedAsync(Plain, id, before, response, HttpStatusCode.BadRequest, BodyRequired);
    }

    [Fact]
    public async Task TheJsonPatchMediaType_IsAccepted()
    {
        var (id, _) = await StartSeededAsync(Plain, "media");
        var response = await SendAsync(Plain, id, Update,
            """[ { "op": "replace", "path": "/profile/city", "value": "Ankara" } ]""", mediaType: PatchMedia);

        AssertOk(response, "application/json-patch+json");
        Assert.Equal("Ankara", (await GetAttributesAsync(Plain, id)).GetProperty("profile").GetProperty("city").GetString());
    }

    [Theory]
    [InlineData(Plain, "jpl-touch")]
    [InlineData(Merge, Update)]
    public async Task TheJsonPatchMediaType_OnAMergeTransition_Is415(string workflow, string transition)
    {
        var (id, before) = await StartSeededAsync(workflow, "415");
        var response = await SendAsync(workflow, id, transition,
            """[ { "op": "remove", "path": "/caseRef" } ]""", mediaType: PatchMedia);
        await AssertRefusedUnchangedAsync(workflow, id, before, response, HttpStatusCode.UnsupportedMediaType, MediaNotSupported);
    }

    [Fact]
    public async Task AnArray_OnAMergeUpdateData_IsStillTheNonObjectRefusal()
    {
        var (id, before) = await StartSeededAsync(Merge, "merge-array");
        var response = await SendAsync(Merge, id, Update, """[ { "op": "remove", "path": "/caseRef" } ]""");
        await AssertRefusedUnchangedAsync(Merge, id, before, response, HttpStatusCode.BadRequest, NotAnObject);
    }

    // ── scope ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task InsideTheScope_IsApplied()
    {
        var (id, _) = await StartSeededAsync(Scoped, "scope-in");
        AssertOk(await PatchAsync(Scoped, id, """[ { "op": "remove", "path": "/documents/0" } ]"""), "in scope");
        Assert.Equal(new[] { "b", "c" }, Titles(await GetAttributesAsync(Scoped, id)));
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/caseRef", "value": "x" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/documents", "value": [] } ]""")] // the scope itself is not inside it
    [InlineData("""[ { "op": "remove", "path": "/documents/0" }, { "op": "remove", "path": "/profile" } ]""")]
    public async Task OutsideTheScope_IsRefused(string ops)
    {
        var (id, before) = await StartSeededAsync(Scoped, "scope-out");
        await AssertRefusedUnchangedAsync(Scoped, id, before, await PatchAsync(Scoped, id, ops), HttpStatusCode.BadRequest, Malformed);
    }

    // ── async ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Async_IsAcceptedAndApplied()
    {
        var (id, _) = await StartSeededAsync(Plain, "async");
        var response = await PatchAsync(Plain, id, """[ { "op": "replace", "path": "/profile/city", "value": "Izmir" } ]""", sync: false);

        Assert.True(response.Status == HttpStatusCode.Accepted, $"expected 202, got {(int)response.Status} {Trim(response.Body)}");
        await WaitUntilAsync(async () =>
                (await GetAttributesAsync(Plain, id)).GetProperty("profile").GetProperty("city").GetString() == "Izmir",
            "the async patch was never applied");
        await WaitUntilSettledAsync(Plain, id);
        await AssertNotFaultedAsync(Plain, id);
    }

    [Theory]
    [InlineData("""[ { "op": "remove", "path": "/profile/missing" } ]""", HttpStatusCode.Conflict, Conflict)]
    [InlineData("""[ { "op": "move", "from": "/profile/city", "path": "/profile/town" } ]""", HttpStatusCode.BadRequest, Malformed)]
    [InlineData("""{ "attributes": [] }""", HttpStatusCode.BadRequest, BodyRequired)]
    public async Task Async_ARefusal_IsAnsweredAtTheAccept_AndNothingIsQueued(string body, HttpStatusCode expected, string code)
    {
        var (id, before) = await StartSeededAsync(Plain, "async-refused");
        var response = await PatchAsync(Plain, id, body, sync: false);

        await AssertRefusedUnchangedAsync(Plain, id, before, response, expected, code);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(before, (await GetAttributesAsync(Plain, id)).GetRawText());
        Assert.Empty(UpdateRecords(await RecordsAsync(Plain, id)));
    }

    // ── history ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheHistory_KeepsTheOperationsAsSent()
    {
        var (id, _) = await StartSeededAsync(Plain, "history");
        const string ops = """[{"op":"replace","path":"/profile/city","value":"Bursa"}]""";
        AssertOk(await PatchAsync(Plain, id, ops), "patch");

        var record = Assert.Single(UpdateRecords(await RecordsAsync(Plain, id)));
        Assert.True(record.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Array,
            $"the record's body is not the operation array: {record.GetRawText()}");
        Assert.Equal(JsonSerializer.Serialize(JsonDocument.Parse(ops).RootElement), JsonSerializer.Serialize(body));
        Assert.Equal("ready", record.GetProperty("toState").GetString());
    }

    [Theory]
    [InlineData(Secure, null)]
    [InlineData(Secure, Auditor)]
    [InlineData(Protected, null)]
    [InlineData(Protected, Auditor)]
    public async Task TheHistory_WithholdsThePatch_UnderFieldRules_WhateverTheCallersGrants(string workflow, string? roles)
    {
        // jpl-protected: the recorded operations carry the encrypted field's PLAINTEXT — served to nobody.
        var (id, _) = await StartSeededAsync(workflow, "history-rules", workflow == Secure ? Auditor : null);
        var ops = workflow == Secure
            ? """[ { "op": "replace", "path": "/customer/name", "value": "Elif" } ]"""
            : """[ { "op": "replace", "path": "/contact/email", "value": "plaintext@mail.test" } ]""";
        AssertOk(await PatchAsync(workflow, id, ops), "patch");

        var (status, raw) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{id}/transitions", headers: Headers(roles));
        Assert.True(status == HttpStatusCode.OK, $"history answered {(int)status}");
        Assert.DoesNotContain("plaintext@mail.test", raw);
        var record = Assert.Single(UpdateRecords(await RecordsAsync(workflow, id, roles)));
        Assert.True(!record.TryGetProperty("body", out var body) || body.ValueKind == JsonValueKind.Null,
            $"the patch body was served under field rules: {record.GetRawText()}");
    }

    // ── field security ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/audit", "value": "forged" } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/audit" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/audit", "value": "forged" } ]""")]
    public async Task AFieldTheCallerCannotSee_IsRefused(string ops)
    {
        var (id, before) = await StartSeededAsync(Secure, "hidden", Auditor);
        var response = await PatchAsync(Secure, id, ops);

        await AssertRefusedUnchangedAsync(Secure, id, before, response, HttpStatusCode.BadRequest, NotAddressable, Auditor);
        Assert.Equal("audit-original", (await GetAttributesAsync(Secure, id, Auditor)).GetProperty("audit").GetString());
        Assert.DoesNotContain("forged", response.Body);
    }

    [Fact]
    public async Task AFieldTheCallerCannotSee_IsRefusedTheSame_WhetherOrNotItExists()
    {
        // Decided from the operations and the rules before the data is read: the answer says nothing about the data.
        var (id, before) = await StartSeededAsync(Secure, "hidden-absent", Auditor);
        AssertOk(await PatchAsync(Secure, id, """[ { "op": "remove", "path": "/audit" } ]""", roles: Auditor), "auditor removes audit");
        var after = (await GetAttributesAsync(Secure, id, Auditor)).GetRawText();
        Assert.NotEqual(before, after);

        var response = await PatchAsync(Secure, id, """[ { "op": "remove", "path": "/audit" } ]""");
        await AssertRefusedUnchangedAsync(Secure, id, after, response, HttpStatusCode.BadRequest, NotAddressable, Auditor);
    }

    [Fact]
    public async Task AFieldTheCallerCanSee_IsWritable()
    {
        var (id, _) = await StartSeededAsync(Secure, "visible", Auditor);
        AssertOk(await PatchAsync(Secure, id, """[ { "op": "replace", "path": "/audit", "value": "reviewed" } ]""", roles: Auditor), "auditor");
        Assert.Equal("reviewed", (await GetAttributesAsync(Secure, id, Auditor)).GetProperty("audit").GetString());
    }

    [Fact]
    public async Task AMaskedLeaf_IsWritable()
    {
        var (id, _) = await StartSeededAsync(Secure, "masked-leaf", Auditor);
        AssertOk(await PatchAsync(Secure, id, """[ { "op": "replace", "path": "/customer/pan", "value": "4111111111111111" } ]"""), "masked leaf");

        var pan = (await GetAttributesAsync(Secure, id)).GetProperty("customer").GetProperty("pan").GetString();
        Assert.True(pan is not null && pan.EndsWith("1111", StringComparison.Ordinal) && !pan.StartsWith("4111", StringComparison.Ordinal),
            $"expected the new value, masked: {pan}");
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/customer", "value": { "name": "x" } } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/customer" } ]""")]
    public async Task AContainerOfAMaskedField_IsRefused(string ops)
    {
        var (id, before) = await StartSeededAsync(Secure, "masked-container", Auditor);
        await AssertRefusedUnchangedAsync(Secure, id, before, await PatchAsync(Secure, id, ops),
            HttpStatusCode.BadRequest, NotAddressable, Auditor);
    }

    [Fact]
    public async Task AnUnguardedSiblingOfAMaskedField_IsWritable()
    {
        var (id, _) = await StartSeededAsync(Secure, "sibling", Auditor);
        AssertOk(await PatchAsync(Secure, id, """[ { "op": "replace", "path": "/customer/name", "value": "Elif" } ]"""), "sibling");

        var customer = (await GetAttributesAsync(Secure, id, Auditor)).GetProperty("customer");
        Assert.Equal("Elif", customer.GetProperty("name").GetString());
        Assert.EndsWith("0004", customer.GetProperty("pan").GetString());
    }

    // ── the transition schema validates the result ────────────────────────────

    [Theory]
    [InlineData("""[ { "op": "remove", "path": "/caseRef" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/caseRef", "value": 5 } ]""")]
    public async Task AResultTheTransitionSchemaRefuses_IsRefused(string ops)
    {
        var (id, before) = await StartSeededAsync(Validated, "schema-bad");
        await AssertRefusedUnchangedAsync(Validated, id, before, await PatchAsync(Validated, id, ops), HttpStatusCode.BadRequest, Malformed);
    }

    [Fact]
    public async Task AResultTheTransitionSchemaAccepts_IsApplied_TheOperationsAreNotWhatItValidates()
    {
        // The schema requires caseRef; the operations do not carry it — the RESULT does.
        var (id, _) = await StartSeededAsync(Validated, "schema-ok");
        AssertOk(await PatchAsync(Validated, id, """[ { "op": "remove", "path": "/documents/0" } ]"""), "schema ok");
        Assert.Equal(new[] { "b", "c" }, Titles(await GetAttributesAsync(Validated, id)));
    }

    [Theory]
    [InlineData("""[ { "op": "add", "path": "/documents/-", "value": { "note": "no title" } } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/documents/0/title", "value": 7 } ]""")]
    public async Task WithAScope_TheTransitionSchemaValidatesTheSubtree_AndRefusesABadOne(string ops)
    {
        // jpl-documents-schema is an ARRAY schema: with scope /documents the subtree at the scope is what it validates.
        var (id, before) = await StartSeededAsync(ScopedValidated, "scope-schema-bad");
        await AssertRefusedUnchangedAsync(ScopedValidated, id, before, await PatchAsync(ScopedValidated, id, ops),
            HttpStatusCode.BadRequest, Malformed);
    }

    [Fact]
    public async Task WithAScope_TheTransitionSchemaValidatesTheSubtree_AndAcceptsAGoodOne()
    {
        var (id, _) = await StartSeededAsync(ScopedValidated, "scope-schema-ok");
        AssertOk(await PatchAsync(ScopedValidated, id, """[ { "op": "add", "path": "/documents/-", "value": { "title": "d" } } ]"""),
            "scoped + schema");
        Assert.Equal(new[] { "a", "b", "c", "d" }, Titles(await GetAttributesAsync(ScopedValidated, id)));
    }

    [Fact]
    public async Task TheTransitionSchema_SeesTheResultAsTheCallerSeesIt()
    {
        // jpl-visible-schema is closed and leaves audit out. A caller who cannot see audit is validated without it and
        // passes; the auditor sees audit, so the same closed schema refuses the auditor's result.
        var (id, _) = await StartSeededAsync(SecureValidated, "caller-view", Auditor);
        AssertOk(await PatchAsync(SecureValidated, id, """[ { "op": "replace", "path": "/customer/name", "value": "Elif" } ]"""),
            "a caller who cannot see audit");

        var before = (await GetAttributesAsync(SecureValidated, id, Auditor)).GetRawText();
        var auditor = await PatchAsync(SecureValidated, id, """[ { "op": "replace", "path": "/customer/name", "value": "Can" } ]""", roles: Auditor);
        await AssertRefusedUnchangedAsync(SecureValidated, id, before, auditor, HttpStatusCode.BadRequest, Malformed, Auditor);
        Assert.DoesNotContain("audit-original", auditor.Body);
    }

    // ── retry ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ATaskFailingAfterThePatch_FaultsTheHop_AndARetry_TakesNoPatch_ButTakesTheEmptyEnvelope()
    {
        var (id, _) = await StartSeededAsync(Plain, "retry");
        var failed = await SendAsync(Plain, id, Update, """[ { "op": "add", "path": "/documents/-", "value": { "title": "d" } } ]""",
            extraHeaders: new Dictionary<string, string> { ["x-jpl-fail"] = "1" });

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Plain, id)).Status == "F",
            $"the hop whose task failed did not fault (answered {(int)failed.Status} {Trim(failed.Body)})");
        var afterFault = Titles(await GetAttributesAsync(Plain, id));
        Assert.Equal(new[] { "a", "b", "c", "d" }, afterFault); // the patch was applied before the task ran

        // A body would be the patch applied a second time, or a merge: refused before the unfault.
        foreach (var body in new object[]
                 {
                     new { attributes = new { note = "x" } },
                     new { attributes = new[] { new { op = "add", path = "/documents/-", value = new { title = "e" } } } }
                 })
        {
            var withBody = await RetryAsync(Plain, id, body);
            Assert.True(withBody.Status == HttpStatusCode.BadRequest, $"retry with a body: {(int)withBody.Status} {Trim(withBody.Body)}");
            Assert.Contains(BodyRequired, withBody.Body);
            Assert.Equal("F", (await GetInstanceStateAsync(Plain, id)).Status);
        }

        // The client SDK's retry always sends the envelope, with empty attributes when it has no data.
        var retried = await RetryAsync(Plain, id, new { attributes = new { } });
        Assert.True((int)retried.Status < 400, $"retry with the empty envelope: {(int)retried.Status} {Trim(retried.Body)}");

        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Plain, id)).Status == "A",
            "the retried hop did not settle Active");
        Assert.Equal(afterFault, Titles(await GetAttributesAsync(Plain, id))); // applied exactly once
        Assert.Equal("ready", (await GetInstanceStateAsync(Plain, id)).State);
        var record = Assert.Single(UpdateRecords(await RecordsAsync(Plain, id))); // the retry reused the hop's record
        Assert.True(IsFinished(record) && !HasNoTargetState(record), $"the retried record did not complete: {record.GetRawText()}");
    }

    [Fact]
    public async Task ARetry_WithNoBodyAtAll_IsAccepted()
    {
        var (id, _) = await StartSeededAsync(Plain, "retry-nobody");
        await SendAsync(Plain, id, Update, """[ { "op": "replace", "path": "/profile/city", "value": "Van" } ]""",
            extraHeaders: new Dictionary<string, string> { ["x-jpl-fail"] = "1" });
        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Plain, id)).Status == "F", "the hop did not fault");

        var retried = await RetryAsync(Plain, id, new { });
        Assert.True((int)retried.Status < 400, $"retry {{}}: {(int)retried.Status} {Trim(retried.Body)}");
        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Plain, id)).Status == "A", "the retried hop did not settle");
        Assert.Equal("Van", (await GetAttributesAsync(Plain, id)).GetProperty("profile").GetProperty("city").GetString());
    }
}
