using System.Net;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;

namespace Core.IntegrationTests.Tests.TransientInputLab;

/// <summary>
/// Transient input (vnext#1237) on <c>transient-input-lab</c>: request fields a transition declares as
/// <c>transientInput</c> are read by its mapping and its onExecute input mappings, sent downstream, and never stored.
/// </summary>
/// <remarks>
/// <para>
/// Every secret this suite sends starts with <see cref="SecretPrefix"/> and every value that SHOULD be stored starts
/// with <see cref="VisiblePrefix"/>. The tests assert what a client can see (instance data, transition history,
/// incidents, response bodies); <c>scan-transient-canaries.sh</c> in the lab folder then scans every table, the Redis
/// keys and the host logs for the prefixes after a run — the visible prefix is the scan's positive control.
/// </para>
/// </remarks>
public class TransientInputLabTests : WorkflowTestBase
{
    private const string Lab = "transient-input-lab";
    private const string Parent = "transient-input-lab-parent";
    private const string SecretPrefix = "TI-SECRET-";
    private const string VisiblePrefix = "TI-VISIBLE-";
    private const string Withheld = "[withheld: transient input hop]";

    public TransientInputLabTests(VNextTestEnvironment environment) : base(environment) { }

    private static string Secret(string tag) => $"{SecretPrefix}{tag}-{Guid.NewGuid():N}";

    private static string Visible(string tag) => $"{VisiblePrefix}{tag}-{Guid.NewGuid():N}";

    // ── start ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Start_ReadsTheDeclaredSecret_StoresOnlyThatItArrived_AndRunsSyncForAnAsyncCaller()
    {
        var secret = Secret("start");
        var user = Visible("start");

        var (status, body) = await SendRawAsync(
            HttpMethod.Post, $"api/v1/core/workflows/{Lab}/instances/start?sync=false",
            new { attributes = new { userName = user, startSecret = secret } }, Headers());

        Assert.True(status == HttpStatusCode.OK, $"a declaring start runs sync even for sync=false; got {(int)status}: {body}");
        Assert.DoesNotContain(secret, body);
        var instanceId = Parse(body).GetProperty("id").GetString()!;
        await WaitForInstanceStateAsync(Lab, instanceId, "ready");

        var data = await GetAttributesAsync(Lab, instanceId);
        Assert.Equal(user, data.GetProperty("userName").GetString());
        Assert.True(data.GetProperty("startSecretSupplied").GetBoolean());
        Assert.Equal(secret.Length, data.GetProperty("startSecretLength").GetInt32());
        Assert.False(data.GetProperty("startRawBodyHasSecret").GetBoolean(), "the raw body lost the declared member");
        await AssertNothingStoredAsync(Lab, instanceId, secret);
    }

    // ── login: mapping, tasks, chained hop ──────────────────────────────────

    [Fact]
    public async Task Login_ReadsBothFields_SendsThemDownstream_AndStoresNone()
    {
        var instanceId = await StartReadyAsync();
        var password = Secret("password");
        var pin = Secret("pin");

        var (status, body) = await LoginAsync(Lab, instanceId, "login",
            new { userName = Visible("login"), password, device = new { pin, model = "TI-MODEL-X1" } });

        Assert.True(status == HttpStatusCode.OK, $"login runs sync even for sync=false; got {(int)status}: {body}");
        Assert.DoesNotContain(password, body);
        Assert.DoesNotContain(pin, body);
        await WaitForInstanceStateAsync(Lab, instanceId, "chained");

        var data = await GetAttributesAsync(Lab, instanceId);
        // The transition mapping read both values; the payload it saw no longer carried them.
        Assert.True(data.GetProperty("passwordSupplied").GetBoolean());
        Assert.Equal(password.Length, data.GetProperty("passwordLength").GetInt32());
        Assert.True(data.GetProperty("pinSupplied").GetBoolean());
        Assert.Equal(2, data.GetProperty("transientCount").GetInt32());
        Assert.False(data.GetProperty("bodyHasPassword").GetBoolean());
        Assert.True(data.GetProperty("bodyHasDevice").GetBoolean(), "the device object stays with its other members");
        Assert.Equal("TI-MODEL-X1", data.GetProperty("deviceModel").GetString());
        Assert.False(data.GetProperty("rawBodyHasPassword").GetBoolean());
        Assert.True(data.GetProperty("rawBodyHasUserName").GetBoolean());
        // Task 1's input mapping sent the password; MockLab echoed it back; the output mapping kept only the fact.
        Assert.True(data.GetProperty("echoReceived").GetBoolean());
        Assert.Equal(password.Length, data.GetProperty("echoLength").GetInt32());
        // Task 2 has no mapping: in a declaring hop its response is not merged into instance data.
        Assert.False(data.TryGetProperty("score", out _), "an unmapped task output must not be merged");
        Assert.False(data.TryGetProperty("echo", out _), "an unmapped task output must not be merged");
        // The chained automatic hop is a new hop: no values, and the raw body it reads lost the field too.
        Assert.Equal("count:0;raw:False", data.GetProperty("chainProbe").GetString());

        await AssertNothingStoredAsync(Lab, instanceId, password, pin);
    }

    // ── intake refusals: before the schema, nothing stored ──────────────────

    [Theory]
    [InlineData("""{"password": 12345678}""", "Transition:100026")]
    [InlineData("""{"password": true}""", "Transition:100026")]
    [InlineData("""{"device": {"pin": {"v": "x"}}}""", "Transition:100026")]
    [InlineData("""{"Password": "@@SECRET@@"}""", "Transition:100027")]
    [InlineData("""{"password": "@@SECRET@@", "password": "@@SECRET@@"}""", "Transition:100027")]
    [InlineData("""{"device": [{"pin": "@@SECRET@@"}]}""", "Transition:100027")]
    public async Task AMalformedDeclaredField_IsRefusedBeforeTheSchema_AndNothingMoves(string attributes, string code)
    {
        var instanceId = await StartReadyAsync();
        var secret = Secret("refused");
        var json = $$"""{"attributes": {{attributes.Replace("@@SECRET@@", secret)}} }""";

        var (status, body) = await SendRawJsonAsync(
            HttpMethod.Patch, $"api/v1/core/workflows/{Lab}/instances/{instanceId}/transitions/login?sync=false",
            json, Headers());

        Assert.True(status == HttpStatusCode.BadRequest, $"expected 400 {code}, got {(int)status}: {body}");
        Assert.Contains(code, body);
        Assert.DoesNotContain(secret, body);
        Assert.DoesNotContain("12345678", body);
        var (state, instanceStatus) = await GetInstanceStateAsync(Lab, instanceId);
        Assert.Equal(("ready", "A"), (state, instanceStatus));
        await AssertNothingStoredAsync(Lab, instanceId, secret);
    }

    // ── failure, incident and retry ─────────────────────────────────────────

    [Fact]
    public async Task AFailingInputMapping_FaultsWithAWithheldIncident_AndRetryNeedsTheValueAgain()
    {
        var instanceId = await StartReadyAsync();
        var bad = "BAD-" + Secret("throws");

        var (status, body) = await LoginAsync(Lab, instanceId, "login-throws", new { password = bad });
        Assert.DoesNotContain(bad, body);
        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Lab, instanceId)).Status == "F",
            $"{Lab}/{instanceId} did not fault (login-throws answered {(int)status}: {body})");

        var first = await ActiveIncidentAsync(Lab, instanceId);
        Assert.DoesNotContain(bad, first);
        Assert.Contains(Withheld, first);

        // Retry without the value: the value was never stored, so the hop runs with none — and fails again.
        var (retryStatus, retryBody) = await RetryAsync(Lab, instanceId, body: null);
        Assert.DoesNotContain(bad, retryBody);
        await WaitUntilAsync(async () => (await GetInstanceStateAsync(Lab, instanceId)).Status == "F",
            $"{Lab}/{instanceId}: a retry without the value should fault again (retry answered {(int)retryStatus}: {retryBody})");
        Assert.Contains(Withheld, await ActiveIncidentAsync(Lab, instanceId));

        // Retry with the value sent again: admitted like the original request; the hop passes.
        var good = "GOOD-" + Secret("retry");
        var (okStatus, okBody) = await RetryAsync(Lab, instanceId, new { attributes = new { password = good } });
        Assert.True((int)okStatus < 400, $"retry with the value was refused with {(int)okStatus}: {okBody}");
        Assert.DoesNotContain(good, okBody);
        await WaitForInstanceStateAsync(Lab, instanceId, "retried-ok");
        Assert.True((await GetAttributesAsync(Lab, instanceId)).GetProperty("retryPassed").GetBoolean());

        await AssertNothingStoredAsync(Lab, instanceId, bad, good);
    }

    // ── SubFlow proxy ───────────────────────────────────────────────────────

    [Fact]
    public async Task ALoginSentToTheParent_IsProxiedToTheChild_RunsSync_AndNeitherStoresIt()
    {
        var parentId = await StartAsync(Parent, new { userName = Visible("parent") });
        await WaitUntilAsync(async () => (await GetActiveSubflowsAsync(Parent, parentId)).Count == 1,
            $"{Parent}/{parentId} never opened its child");
        var childId = (await GetActiveSubflowsAsync(Parent, parentId)).Values.Single();
        await WaitForInstanceStateAsync(Lab, childId, "ready");

        var password = Secret("proxy");
        var pin = Secret("proxy-pin");
        var (status, body) = await LoginAsync(Parent, parentId, "login",
            new { userName = Visible("proxy"), password, device = new { pin } });

        Assert.True((int)status < 400, $"the proxied login was refused with {(int)status}: {body}");
        Assert.DoesNotContain(password, body);
        await WaitForInstanceStateAsync(Parent, parentId, "parent-done");
        await WaitForInstanceStateAsync(Lab, childId, "chained");

        var child = await GetAttributesAsync(Lab, childId);
        Assert.True(child.GetProperty("passwordSupplied").GetBoolean(), "the leaf admitted the proxied request");
        Assert.Equal(2, child.GetProperty("transientCount").GetInt32());
        Assert.False(child.GetProperty("rawBodyHasPassword").GetBoolean(), "the leaf stripped the client's raw body");
        Assert.True(child.GetProperty("echoReceived").GetBoolean());

        await AssertNothingStoredAsync(Lab, childId, password, pin);
        await AssertNothingStoredAsync(Parent, parentId, password, pin);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private async Task<string> StartReadyAsync()
    {
        var instanceId = await StartAsync(Lab, new { userName = Visible("ready") });
        await WaitForInstanceStateAsync(Lab, instanceId, "ready");
        return instanceId;
    }

    private Task<(HttpStatusCode Status, string Body)> LoginAsync(
        string workflow, string instanceId, string transition, object attributes) =>
        SendRawAsync(HttpMethod.Patch,
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/transitions/{transition}?sync=false",
            new { attributes }, Headers());

    private Task<(HttpStatusCode Status, string Body)> RetryAsync(string workflow, string instanceId, object? body) =>
        SendRawAsync(HttpMethod.Post, $"api/v1/core/workflows/{workflow}/instances/{instanceId}/retry?sync=false",
            body, Headers());

    private async Task<string> ActiveIncidentAsync(string workflow, string instanceId)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get,
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/incidents/active", headers: Headers());
        Assert.True(status == HttpStatusCode.OK, $"no active incident ({(int)status}): {body}");
        return body;
    }

    /// <summary>
    /// Everything a client can read back about the instance: its data (every version), the transition history and the
    /// incident history. None of it may carry a secret.
    /// </summary>
    private async Task AssertNothingStoredAsync(string workflow, string instanceId, params string[] secrets)
    {
        var reads = new[]
        {
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}",
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/functions/data",
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/transitions",
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/incidents?page=1&pageSize=50",
            $"api/v1/core/workflows/{workflow}/instances/{instanceId}/functions/tasks",
        };

        foreach (var url in reads)
        {
            var (_, body) = await SendRawAsync(HttpMethod.Get, url, headers: Headers());
            foreach (var secret in secrets)
                Assert.False(body.Contains(secret, StringComparison.Ordinal), $"{url} carries a transient value: {body}");
        }
    }

    private static JsonElement Parse(string body) => JsonDocument.Parse(body).RootElement.Clone();
}
