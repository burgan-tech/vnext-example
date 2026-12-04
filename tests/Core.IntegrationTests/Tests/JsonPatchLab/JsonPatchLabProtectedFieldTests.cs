using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.JsonPatchLab;

/// <summary>
/// JSON Patch against fields the platform protects or owns (vnext#1233), on <c>jpl-protected</c>
/// (<c>jpl-protected-master</c>): an <c>x-encryption: encrypt</c> field is writable and sealed on write, an
/// <c>x-encryption: hash</c> field is writable and hashed on write, a value carrying a reserved token prefix is refused,
/// an <c>x-computed</c> or <c>x-storage</c> field is never writable, and a write that touches a protected value always
/// makes a new data version — so the version history never confirms a guessed value.
/// </summary>
public class JsonPatchLabProtectedFieldTests : JsonPatchLabTestBase
{
    public JsonPatchLabProtectedFieldTests(VNextTestEnvironment environment) : base(environment) { }

    private static JsonElement Contact(JsonElement data) => data.GetProperty("contact");

    [Fact]
    public async Task AnEncryptedField_IsWritable_AndSealedOnWrite()
    {
        var (id, _) = await StartSeededAsync(Protected, "encrypt");
        AssertOk(await PatchAsync(Protected, id, """[ { "op": "replace", "path": "/contact/email", "value": "new@mail.test" } ]"""), "encrypt");

        Assert.Equal("new@mail.test", Contact(await GetAttributesAsync(Protected, id, Auditor)).GetProperty("email").GetString());
        var other = Contact(await GetAttributesAsync(Protected, id)).GetProperty("email").GetString();
        Assert.True(other is not null && other.StartsWith("ENCRYPTED:AES256:", StringComparison.Ordinal),
            $"a caller outside the exemption must read the stored token, read: {other}");
    }

    [Fact]
    public async Task AnEncryptedField_CanBeAdded_AndRemoved()
    {
        var (id, _) = await StartSeededAsync(Protected, "encrypt-add-remove");
        AssertOk(await PatchAsync(Protected, id, """[ { "op": "remove", "path": "/contact/email" } ]"""), "remove");
        Assert.False(Contact(await GetAttributesAsync(Protected, id, Auditor)).TryGetProperty("email", out _));

        AssertOk(await PatchAsync(Protected, id, """[ { "op": "add", "path": "/contact/email", "value": "back@mail.test" } ]"""), "add");
        Assert.Equal("back@mail.test", Contact(await GetAttributesAsync(Protected, id, Auditor)).GetProperty("email").GetString());
    }

    [Fact]
    public async Task AHashedField_IsWritable_AndHashedOnWrite()
    {
        var (id, _) = await StartSeededAsync(Protected, "hash");
        var seeded = Contact(await GetAttributesAsync(Protected, id)).GetProperty("taxId").GetString();
        AssertOk(await PatchAsync(Protected, id, """[ { "op": "replace", "path": "/contact/taxId", "value": "22222222222" } ]"""), "hash");

        var digest = Contact(await GetAttributesAsync(Protected, id, Auditor)).GetProperty("taxId").GetString();
        Assert.True(digest is not null && digest.StartsWith("HASHED:SHA256:", StringComparison.Ordinal), $"not a digest: {digest}");
        Assert.NotEqual(seeded, digest);
        Assert.DoesNotContain("22222222222", digest);
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/contact/city", "value": "ENCRYPTED:AES256:i1:forged" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/contact/email", "value": "ENCRYPTED:AES256:i1:forged" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/contact/taxId", "value": "HASHED:SHA256:00" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/contact/note", "value": { "inner": "HASHED:SHA256:00" } } ]""")]
    public async Task AValueCarryingAReservedTokenPrefix_IsRefused(string ops)
    {
        var (id, before) = await StartSeededAsync(Protected, "reserved");
        await AssertRefusedUnchangedAsync(Protected, id, before, await PatchAsync(Protected, id, ops), HttpStatusCode.BadRequest, ReservedValue);
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/customer/fullName", "value": "Forged Name" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/customer/fullName", "value": "Forged Name" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/customer", "value": { "firstName": "A" } } ]""")] // a container of it
    [InlineData("""[ { "op": "add", "path": "/scan", "value": { "component": "x", "file": "00000000-0000-0000-0000-000000000001" } } ]""")]
    [InlineData("""[ { "op": "add", "path": "/scan/component", "value": "x" } ]""")]
    public async Task AComputedOrFileField_IsNeverWritable(string ops)
    {
        var (id, before) = await StartSeededAsync(Protected, "runtime-owned");
        await AssertRefusedUnchangedAsync(Protected, id, before, await PatchAsync(Protected, id, ops), HttpStatusCode.BadRequest, NotAddressable);
    }

    [Fact]
    public async Task TheComputedField_FollowsWhatThePatchWrote()
    {
        var (id, _) = await StartSeededAsync(Protected, "computed");
        AssertOk(await PatchAsync(Protected, id, """[ { "op": "replace", "path": "/customer/lastName", "value": "Byron" } ]"""), "lastName");
        Assert.Equal("Ada Byron", (await GetAttributesAsync(Protected, id)).GetProperty("customer").GetProperty("fullName").GetString());
    }

    // ── versions ──────────────────────────────────────────────────────────────

    private async Task<int> UpdateRecordCountAsync(string id) => UpdateRecords(await RecordsAsync(Protected, id)).Count;

    private async Task<string?> DataETagAsync(string id)
    {
        var instance = await GetInstanceJsonAsync(Protected, id, Auditor);
        return instance.TryGetProperty("eTag", out var tag) ? tag.GetString() : null;
    }

    [Fact]
    public async Task AnUnprotectedWriteOfTheSameValue_IsDeduplicated()
    {
        var (id, _) = await StartSeededAsync(Protected, "dedup");
        var before = await DataETagAsync(id);
        AssertOk(await PatchAsync(Protected, id, """[ { "op": "replace", "path": "/contact/city", "value": "Istanbul" } ]"""), "same city");

        Assert.Equal(1, await UpdateRecordCountAsync(id));
        Assert.Equal(before, await DataETagAsync(id));
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/contact/email", "value": "old@mail.test" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/contact/taxId", "value": "11111111111" } ]""")]
    public async Task AProtectedWriteOfTheSameValue_IsNeverDeduplicated(string ops)
    {
        // Were it deduplicated, an unchanged version would confirm that the caller guessed the stored value.
        var (id, _) = await StartSeededAsync(Protected, "never-dedup");
        var before = await DataETagAsync(id);
        AssertOk(await PatchAsync(Protected, id, ops), "same protected value");

        Assert.NotEqual(before, await DataETagAsync(id));
    }
}
