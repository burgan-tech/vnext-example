using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Core.IntegrationTests.Infrastructure;
using Xunit.Abstractions;

namespace Core.IntegrationTests.Tests.DbCostLab;

/// <summary>
/// DbCostLab — how many database commands one request of each reference flow costs today
/// (single-commit-hop plan, phase 0). Each row runs its flow once unmeasured (warm caches, compiled
/// scripts) and then <c>DBCOST_ROUNDS</c> times measured (default 1; the median per column is kept),
/// counts the request's <c>Db.*</c> spans in OpenObserve (<see cref="OpenObserveDbSpanCounter"/>) and the
/// <c>InstancesData</c> / <c>InstanceTasks</c> rows the instances ended with (runtime read API), and
/// appends one row to <c>{test output}/DbCostLab/dbcost-table.md</c> (+ <c>.json</c>).
/// <para>
/// A row is record-only unless <c>dbcost-ceilings.json</c> (next to this file) has an entry for it;
/// then every listed column must stay at or under its ceiling. Without OpenObserve every row SKIPS.
/// </para>
/// </summary>
public class DbCostLabTests : WorkflowTestBase
{
    private const string ManualHop = "dbcost-manual-hop";
    private const string AutoChain = "dbcost-auto-chain";
    private const string FiveTasks = "dbcost-five-tasks";
    private const string SubFlowParent = "dbcost-subflow-parent";
    private const string SubProcessParent = "dbcost-subprocess-parent";
    private const string SubProcessLater = "dbcost-subprocess-later";
    private const string Secured = "ige-secured";
    private const string Extended = "ige-extended";

    /// <summary>The row-security caller of the <c>get-instance-304-rowsec</c> row (rule: role + owner header).</summary>
    private static readonly Dictionary<string, string> SecuredReader = new()
    {
        ["sub"] = "dbcost-alice", ["act_sub"] = "dbcost-alice", ["role"] = "ige-reader", ["x-ige-owner"] = "dbcost-alice",
    };

    private static readonly TimeSpan Pause =
        TimeSpan.FromMilliseconds(int.TryParse(System.Environment.GetEnvironmentVariable("DBCOST_PAUSE_MS"), out var ms) ? ms : 1500);

    private static readonly int Rounds =
        int.TryParse(System.Environment.GetEnvironmentVariable("DBCOST_ROUNDS"), out var r) && r > 0 ? r : 1;

    private readonly ITestOutputHelper _output;
    private readonly HttpClient _http;
    private readonly List<string> _requestIds = [];

    public DbCostLabTests(VNextTestEnvironment environment, ITestOutputHelper output) : base(environment)
    {
        _output = output;
        _http = new HttpClient { BaseAddress = new Uri(environment.OrchestratorBaseUrl.TrimEnd('/') + "/") };
    }

    /// <summary>Row id → (flow, what is measured, hops, tasks). Hops count every transition executed, children included.</summary>
    public static readonly IReadOnlyDictionary<string, RowSpec> Specs = new Dictionary<string, RowSpec>
    {
        ["start-sync"] = new(ManualHop, "POST start?sync=true", Hops: 1, Tasks: 0),
        ["start-async"] = new(ManualHop, "POST start?sync=false", Hops: 1, Tasks: 0),
        ["manual-hop"] = new(ManualHop, "PATCH go (1 task)", Hops: 1, Tasks: 1),
        ["auto-chain"] = new(AutoChain, "PATCH go + 3 auto hops", Hops: 4, Tasks: 0),
        ["five-tasks"] = new(FiveTasks, "PATCH go (5 tasks, 2 parallel)", Hops: 1, Tasks: 5),
        ["subflow"] = new(SubFlowParent, "PATCH go → SubFlow S child finishes on its own", Hops: 4, Tasks: 0),
        ["subprocess-sync"] = new(SubProcessParent, "PATCH go-sync → SubProcess child finishes in the hop", Hops: 3, Tasks: 1),
        ["subprocess-later"] = new(SubProcessParent, "PATCH go-later → SubProcess child rests Active", Hops: 2, Tasks: 1),
        ["subprocess-later-callback"] = new(SubProcessLater, "PATCH child finish → parent receives completion", Hops: 1, Tasks: 0),
        ["history-none"] = new("dbcost-history-none", "POST start?sync=true (history: none, 2 onEntry tasks)", Hops: 2, Tasks: 2),
        ["history-full"] = new("dbcost-history-full", "POST start?sync=true (same shape, full history)", Hops: 2, Tasks: 2),
        // Reads (Phase 5A): one request on a settled instance, nothing written.
        ["get-instance-304"] = new(ManualHop, "GET instance, matching If-None-Match → 304", Hops: 0, Tasks: 0),
        ["get-instance-304-rowsec"] = new(Secured, "GET instance, matching If-None-Match → 304 (rowSecurity)", Hops: 0, Tasks: 0),
        ["get-instance-304-extended"] = new(Extended, "GET instance, matching body-hash If-None-Match → 304 (flow-defined GetInstance extension, unchanged output)", Hops: 0, Tasks: 0),
        ["get-instance-200"] = new(ManualHop, "GET instance, no If-None-Match → 200", Hops: 0, Tasks: 0),
        ["data-function-304"] = new(ManualHop, "GET functions/data, matching If-None-Match → 304", Hops: 0, Tasks: 0),
        ["state-function-304"] = new(ManualHop, "GET functions/state, matching If-None-Match → 304", Hops: 0, Tasks: 0),
        ["get-instance-version"] = new(ManualHop, "GET instance ?version=1.0.0 (3 data rows) → 200", Hops: 0, Tasks: 0),
        ["data-function-version"] = new(ManualHop, "GET functions/data ?version=1.0.0 (3 data rows) → 200", Hops: 0, Tasks: 0),
    };

    public static TheoryData<string> Rows()
    {
        var data = new TheoryData<string>();
        foreach (var key in Specs.Keys) data.Add(key);
        return data;
    }

    [SkippableTheory]
    [MemberData(nameof(Rows))]
    public async Task Measure(string row)
    {
        using var counter = new OpenObserveDbSpanCounter();
        await counter.EnsureReachableAsync();

        var spec = Specs[row];
        await AssertPublishedAsync(row);
        await RunScenarioAsync(row); // warm-up, not measured

        var samples = new List<Sample>();
        for (var round = 0; round < Rounds; round++)
        {
            var measured = await RunScenarioAsync(row);
            var counts = await counter.CountAsync(measured.Window, measured.InstanceIds, measured.OwnTraceIds, measured.OwnRequestIds);
            var (dataRows, taskRows) = await CountRowsAsync(measured);
            samples.Add(new Sample(counts, dataRows, taskRows, measured.InstanceIds));
        }

        var result = DbCostTable.Record(row, spec, samples, counter.Endpoint, Environment.OrchestratorBaseUrl);
        _output.WriteLine(DbCostTable.Header);
        _output.WriteLine(DbCostTable.Format(result));
        _output.WriteLine($"instances: {string.Join(", ", samples[^1].InstanceIds)} · table: {DbCostTable.MarkdownPath}");

        DbCostCeilings.AssertWithin(row, result);
    }

    /// <summary>Flows each row starts, children included (their JSON lives in core/Workflows/dbcost-lab/).</summary>
    private static readonly IReadOnlyDictionary<string, string[]> RowFlows = new Dictionary<string, string[]>
    {
        ["subflow"] = [SubFlowParent, "dbcost-subflow-child"],
        ["subprocess-sync"] = [SubProcessParent, "dbcost-subprocess-quick", SubProcessLater],
        ["subprocess-later"] = [SubProcessParent, "dbcost-subprocess-quick", SubProcessLater],
        ["subprocess-later-callback"] = [SubProcessParent, "dbcost-subprocess-quick", SubProcessLater],
    };

    private static readonly SemaphoreSlim PublishGate = new(1, 1);
    private static readonly Dictionary<string, string?> PublishVerdicts = new(StringComparer.Ordinal);

    /// <summary>
    /// Fails the row with the runtime's own publish error when one of its flows was rejected. The SDK's
    /// <c>LocalDomainPublisher</c> only prints <c>[DomainPublisher] FAIL …</c> to the console and goes on, so a
    /// rejected component otherwise surfaces much later as a start 404 <c>Cache:300001</c>. Re-publishing the
    /// committed JSON answers 409 when it is already stored (fine), 2xx when the SDK's upload did not land
    /// (then <c>publish/completed</c> is called), and the validation error when it is invalid.
    /// </summary>
    private async Task AssertPublishedAsync(string row)
    {
        var flows = RowFlows.TryGetValue(row, out var list) ? list : [Specs[row].Flow];
        await PublishGate.WaitAsync();
        try
        {
            var published = false;
            foreach (var flow in flows)
            {
                if (!PublishVerdicts.ContainsKey(flow))
                {
                    var lab = flow.StartsWith("ige-", StringComparison.Ordinal) ? "instance-get-etag-lab" : "dbcost-lab";
                    var path = Path.Combine(Path.GetDirectoryName(DbCostCeilings.FilePath)!, "..", "..", "..", "..",
                        "core", "Workflows", lab, $"{flow}.json");
                    var (status, body) = await SendRawJsonAsync(HttpMethod.Post, "api/v1/definitions/publish",
                        await File.ReadAllTextAsync(path));
                    published |= (int)status is >= 200 and < 300;
                    PublishVerdicts[flow] = (int)status < 300 || status == HttpStatusCode.Conflict
                        ? null
                        : $"{(int)status} {body}";
                }

                Assert.True(PublishVerdicts[flow] is null, $"{flow} is not publishable — {PublishVerdicts[flow]}");
            }

            if (published) await SendRawAsync(HttpMethod.Post, "api/v1/definitions/publish/completed", new { });
        }
        finally
        {
            PublishGate.Release();
        }
    }

    // ── scenarios ────────────────────────────────────────────────────────────

    private async Task<Measured> RunScenarioAsync(string row)
    {
        switch (row)
        {
            case "start-sync":
            case "start-async":
            {
                var sync = row == "start-sync";
                var window = Open();
                var (id, trace) = await StartTracedAsync(ManualHop, sync);
                await WaitForInstanceStateAsync(ManualHop, id, "m-ready");
                await WaitUntilSettledAsync(ManualHop, id);
                return await CloseAsync(window, [ManualHop], [id], [trace]);
            }
            case "manual-hop":
                return await MeasureTransitionAsync(ManualHop, "go", "m-next");
            case "auto-chain":
                return await MeasureTransitionAsync(AutoChain, "go", "a-rest");
            case "five-tasks":
            {
                var measured = await MeasureTransitionAsync(FiveTasks, "go", "t-next");
                var data = await GetAttributesAsync(FiveTasks, measured.InstanceIds[0]);
                for (var n = 1; n <= 5; n++)
                    Assert.True(data.TryGetProperty($"step{n}", out _), $"task output step{n} missing — {data.GetRawText()}");
                return measured;
            }
            case "subflow":
                return await MeasureTransitionAsync(SubFlowParent, "go", "s-rest");
            case "subprocess-sync":
            case "subprocess-later":
            {
                var transition = row == "subprocess-sync" ? "go-sync" : "go-later";
                var measured = await MeasureTransitionAsync(SubProcessParent, transition, "p-rest");
                var child = await ChildIdAsync(measured.InstanceIds[0]);
                return measured with
                {
                    Flows = [SubProcessParent, row == "subprocess-sync" ? "dbcost-subprocess-quick" : SubProcessLater],
                    InstanceIds = [measured.InstanceIds[0], child],
                };
            }
            case "subprocess-later-callback":
            {
                var parent = await StartAsync(SubProcessParent, new { });
                await RunSyncAsync(SubProcessParent, parent, "go-later");
                await WaitForInstanceStateAsync(SubProcessParent, parent, "p-rest");
                var child = await ChildIdAsync(parent);
                await WaitForInstanceStateAsync(SubProcessLater, child, "l-wait");
                await Task.Delay(Pause);

                var window = Open();
                var trace = await RunSyncAsync(SubProcessLater, child, "finish");
                await WaitUntilAsync(async () => (await GetInstanceStateAsync(SubProcessLater, child)).Status == "C",
                    $"{SubProcessLater}/{child} never completed — {await DescribeAsync(SubProcessLater, child)}");
                return await CloseAsync(window, [SubProcessParent, SubProcessLater], [parent, child], [trace]);
            }
            case "history-none":
            case "history-full":
            {
                var flow = Specs[row].Flow;
                var window = Open();
                var (id, trace) = await StartTracedAsync(flow, sync: true);
                await WaitUntilAsync(async () => (await GetInstanceStateAsync(flow, id)).Status == "C",
                    $"{flow} never completed — {await DescribeAsync(flow, id)}");
                return await CloseAsync(window, [flow], [id], [trace]);
            }
            case "get-instance-304":
                return await MeasureReadAsync(ManualHop, "", conditional: true, HttpStatusCode.NotModified);
            case "get-instance-304-rowsec":
                return await MeasureReadAsync(Secured, "", conditional: true, HttpStatusCode.NotModified, SecuredReader);
            case "get-instance-304-extended":
                await InstanceGetEtagLab.IgeStampMock.EnsureSeededAsync(); // stable stamp per instance: the output does not change
                return await MeasureReadAsync(Extended, "", conditional: true, HttpStatusCode.NotModified);
            case "get-instance-200":
                return await MeasureReadAsync(ManualHop, "", conditional: false, HttpStatusCode.OK);
            case "data-function-304":
                return await MeasureReadAsync(ManualHop, "/functions/data", conditional: true, HttpStatusCode.NotModified);
            case "state-function-304":
                return await MeasureReadAsync(ManualHop, "/functions/state", conditional: true, HttpStatusCode.NotModified);
            case "get-instance-version":
                return await MeasureReadAsync(ManualHop, "?version=1.0.0", conditional: false, HttpStatusCode.OK, older: true);
            case "data-function-version":
                return await MeasureReadAsync(ManualHop, "/functions/data?version=1.0.0", conditional: false, HttpStatusCode.OK, older: true);
            default:
                throw new ArgumentOutOfRangeException(nameof(row), row, "unknown DbCostLab row");
        }
    }

    /// <summary>Starts an instance (not measured), pauses, then measures one sync transition until <paramref name="restState"/>.</summary>
    private async Task<Measured> MeasureTransitionAsync(string flow, string transition, string restState)
    {
        var id = await StartAsync(flow, new { });
        await WaitUntilSettledAsync(flow, id);
        await Task.Delay(Pause); // let the start's post-commit tail leave the window

        var window = Open();
        var trace = await RunSyncAsync(flow, id, transition);
        await WaitForInstanceStateAsync(flow, id, restState);
        await WaitUntilSettledAsync(flow, id);
        return await CloseAsync(window, [flow], [id], [trace]);
    }

    /// <summary>
    /// A read row: starts an instance (not measured) — for <paramref name="older"/> runs it to <c>m-done</c>, so it
    /// holds three data rows (1.0.0, 1.1.0, 1.2.0) and <c>?version=1.0.0</c> is an older one — settles it, reads
    /// <c>{instance}{suffix}</c> once to take its ETag (and warm the caches), pauses, then measures ONE GET of the
    /// same URL, conditional or not. The expected status is asserted so a row never measures the wrong path.
    /// </summary>
    private async Task<Measured> MeasureReadAsync(
        string flow, string suffix, bool conditional, HttpStatusCode expected,
        IReadOnlyDictionary<string, string>? caller = null, bool older = false)
    {
        var (startStatus, startBody, _, _) = await SendTracedAsync(HttpMethod.Post,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/start?sync=true",
            new
            {
                key = $"dbcost-{Guid.NewGuid():N}", tags = new[] { "dbcost-lab" },
                attributes = caller is null ? (object)new { } : new { owner = caller["x-ige-owner"] },
            },
            caller);
        Assert.True((int)startStatus < 300, $"start {flow} answered {(int)startStatus}: {startBody}");
        var id = JsonDocument.Parse(startBody).RootElement.GetProperty("id").GetString()!;
        if (older)
        {
            // go writes a row through its task; finish needs a body to write one (a task-less hop with no data
            // change writes none) — three rows, so the pinned read has bodies it must NOT load.
            await RunSyncAsync(flow, id, "go");
            await RunSyncAsync(flow, id, "finish", new { finishedBy = "dbcost" });
            Assert.Equal(3, await CountDataRowsAsync(flow, id));
        }

        var url = $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}{suffix}";
        var (primeStatus, primeBody, _, etag) = await SendTracedAsync(HttpMethod.Get, url, null, caller);
        Assert.True(primeStatus == HttpStatusCode.OK && etag is not null, $"GET {url} answered {(int)primeStatus}, ETag {etag}: {primeBody}");
        await Task.Delay(Pause); // let the start's post-commit tail leave the window

        var headers = new Dictionary<string, string>(caller ?? new Dictionary<string, string>());
        if (conditional) headers["If-None-Match"] = etag!;
        var window = Open();
        var (status, body, trace, _) = await SendTracedAsync(HttpMethod.Get, url, null, headers);
        Assert.True(status == expected, $"measured GET {url} answered {(int)status}, expected {(int)expected}: {body}");
        return await CloseAsync(window, [flow], [id], [trace]);
    }

    private DateTimeOffset Open()
    {
        _requestIds.Clear(); // only the requests sent inside the window are the measured ones
        return DateTimeOffset.UtcNow.AddMilliseconds(-200);
    }

    private async Task<Measured> CloseAsync(
        DateTimeOffset start, string[] flows, string[] ids, string[] traces)
    {
        // Post-commit tail (outbox relay, cleanup handlers) belongs to the request.
        await Task.Delay(Pause);
        return new Measured((start, DateTimeOffset.UtcNow), flows, ids, traces, [.. _requestIds]);
    }

    // ── traced requests ──────────────────────────────────────────────────────

    private async Task<(string Id, string TraceId)> StartTracedAsync(string flow, bool sync)
    {
        var (status, body, trace, _) = await SendTracedAsync(HttpMethod.Post,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/start?sync={(sync ? "true" : "false")}",
            new { key = $"dbcost-{Guid.NewGuid():N}", tags = new[] { "dbcost-lab" }, attributes = new { } });
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted,
            $"start {flow} sync={sync} answered {(int)status}: {body}");
        using var document = JsonDocument.Parse(body);
        var id = document.RootElement.GetProperty("id").GetString()
                 ?? throw new InvalidOperationException($"start {flow} carried no id: {body}");
        return (id, trace);
    }

    private async Task<string> RunSyncAsync(string flow, string id, string transition, object? payload = null)
    {
        var (status, body, trace, _) = await SendTracedAsync(HttpMethod.Patch,
            $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/transitions/{transition}?sync=true", payload ?? new { });
        Assert.True((int)status < 400, $"'{transition}' on {flow}/{id} was refused with {(int)status}: {body}");
        return trace;
    }

    /// <summary>Sends a request with its own W3C <c>traceparent</c>, so its trace id is known exactly.</summary>
    /// <remarks>Also records the <c>x-request-id</c> it sent: the runtime carries it as baggage
    /// (<c>x_request_id</c>) onto lanes that hold no instance tag.</remarks>
    /// <remarks><paramref name="extraHeaders"/> are added to (or replace) the default caller headers; the returned
    /// ETag is the response's <c>ETag</c> header (null when absent).</remarks>
    private async Task<(HttpStatusCode Status, string Body, string TraceId, string? ETag)> SendTracedAsync(
        HttpMethod method, string url, object? body, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var traceId = Guid.NewGuid().ToString("N");
        var headers = Headers();
        if (extraHeaders is not null)
            foreach (var (key, value) in extraHeaders) headers[key] = value;
        _requestIds.Add(headers["x-request-id"]);
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);
        request.Headers.TryAddWithoutValidation("traceparent", $"00-{traceId}-{Guid.NewGuid().ToString("N")[..16]}-01");

        using var response = await _http.SendAsync(request);
        var etag = response.Headers.ETag?.ToString()
                   ?? (response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), traceId, etag);
    }

    private async Task<string> ChildIdAsync(string parent)
    {
        var data = await GetAttributesAsync(SubProcessParent, parent);
        return data.TryGetProperty("childId", out var id) && id.GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"SubProcess output carried no childId — {data.GetRawText()}");
    }

    // ── rows the instances ended with (runtime read API) ─────────────────────

    /// <summary>
    /// Sum over the measured instances of <c>GET …/data/history</c> rows (one per <c>InstancesData</c> write)
    /// and <c>functions/tasks</c> items (one per <c>InstanceTasks</c> row). Null when the runtime has no such
    /// read. Lifetime totals: they include the setup start's own rows.
    /// </summary>
    private async Task<(int? DataRows, int? TaskRows)> CountRowsAsync(Measured measured)
    {
        int? data = 0, tasks = 0;
        for (var i = 0; i < measured.InstanceIds.Length; i++)
        {
            var flow = measured.Flows[Math.Min(i, measured.Flows.Length - 1)];
            var id = measured.InstanceIds[i];
            data = Add(data, await CountDataRowsAsync(flow, id));
            tasks = Add(tasks, await CountItemsAsync($"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/functions/tasks"));
        }

        return (data, tasks);

        static int? Add(int? sum, int? value) => sum is null || value is null ? null : sum + value;
    }

    private async Task<int?> CountDataRowsAsync(string flow, string id)
    {
        var total = 0;
        for (var page = 1; page <= 50; page++)
        {
            var (status, body) = await SendRawAsync(HttpMethod.Get,
                $"api/v1/{TestDomain.Name}/workflows/{flow}/instances/{id}/data/history?page={page}&pageSize=100&includeData=false",
                headers: Headers());
            if (status != HttpStatusCode.OK)
            {
                _output.WriteLine($"data/history for {flow}/{id} answered {(int)status} — dataRows n/a");
                return null;
            }

            using var document = JsonDocument.Parse(body);
            total += document.RootElement.GetProperty("items").GetArrayLength();
            if (!document.RootElement.TryGetProperty("hasNext", out var next) || !next.GetBoolean()) return total;
        }

        return total;
    }

    private async Task<int?> CountItemsAsync(string url)
    {
        var (status, body) = await SendRawAsync(HttpMethod.Get, url, headers: Headers());
        if (status != HttpStatusCode.OK)
        {
            _output.WriteLine($"{url} answered {(int)status} — taskRows n/a");
            return null;
        }

        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("items").GetArrayLength();
    }
}

public sealed record RowSpec(string Flow, string Call, int Hops, int Tasks);

/// <summary>One measured run: its window, the flows/instances it touched, the trace and request ids the test sent.</summary>
public sealed record Measured(
    (DateTimeOffset Start, DateTimeOffset End) Window, string[] Flows, string[] InstanceIds, string[] OwnTraceIds,
    string[] OwnRequestIds);

public sealed record Sample(DbSpanCounts Counts, int? DataRows, int? TaskRows, string[] InstanceIds);

/// <summary>The aggregated row (median per column over the measured rounds).</summary>
public sealed record RowResult(
    string Row, RowSpec Spec, IReadOnlyDictionary<string, int> ByName, int Other, int Total,
    int? DataRows, int? TaskRows, int Queue, int Traces, bool Settled, int Rounds, IReadOnlyList<int> TotalPerRound)
{
    /// <summary>Column value by ceiling key: a span name, <c>total</c>, <c>other</c>, <c>dataRows</c>, <c>taskRows</c>, <c>queue</c>.</summary>
    public int? Column(string key) => key switch
    {
        "total" => Total,
        "other" => Other,
        "dataRows" => DataRows,
        "taskRows" => TaskRows,
        "queue" => Queue,
        _ when ByName.TryGetValue(key, out var v) => v,
        _ when key.StartsWith("Db.", StringComparison.Ordinal) => 0,
        _ => throw new ArgumentException($"unknown DbCostLab ceiling column '{key}'"),
    };
}

/// <summary>Collects the rows of this test run and rewrites the table files after each one.</summary>
public static class DbCostTable
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, RowResult> Results = new(StringComparer.Ordinal);
    private static readonly DateTimeOffset RunStarted = DateTimeOffset.UtcNow;

    public static string Directory => Path.Combine(AppContext.BaseDirectory, "DbCostLab");
    public static string MarkdownPath => Path.Combine(Directory, "dbcost-table.md");
    public static string JsonPath => Path.Combine(Directory, "dbcost-table.json");

    public const string Header =
        "| row | flow | call | hops | tasks | SELECT | UPDATE | INSERT | Query | LockAndReadHead | InsertInstanceData | other Db.* | total | InstancesData rows | InstanceTasks rows | queue Db.* (window) | traces | total per round |";

    private const string Rule =
        "|---|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|";

    public static RowResult Record(string row, RowSpec spec, IReadOnlyList<Sample> samples, string openObserve, string runtime)
    {
        var names = samples.SelectMany(s => s.Counts.ByName.Keys).Distinct().ToList();
        var byName = names.ToDictionary(n => n, n => Median(samples.Select(s => s.Counts.Get(n))), StringComparer.Ordinal);
        var total = Median(samples.Select(s => s.Counts.Total));
        var brokenOut = OpenObserveDbSpanCounter.BrokenOutNames.Sum(n => byName.GetValueOrDefault(n));
        var result = new RowResult(
            row, spec, byName, Math.Max(0, total - brokenOut), total,
            samples.Any(s => s.DataRows is null) ? null : Median(samples.Select(s => s.DataRows!.Value)),
            samples.Any(s => s.TaskRows is null) ? null : Median(samples.Select(s => s.TaskRows!.Value)),
            Median(samples.Select(s => s.Counts.QueueInWindow)),
            Median(samples.Select(s => s.Counts.Traces)),
            samples.All(s => s.Counts.Settled), samples.Count, samples.Select(s => s.Counts.Total).ToList());

        lock (Gate)
        {
            Results[row] = result;
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(MarkdownPath, Render(openObserve, runtime));
            File.WriteAllText(JsonPath, JsonSerializer.Serialize(
                Results.Values.OrderBy(r => Order(r.Row)).Select(r => new
                {
                    r.Row, r.Spec.Flow, r.Spec.Call, r.Spec.Hops, r.Spec.Tasks, spans = r.ByName, r.Other, r.Total,
                    r.DataRows, r.TaskRows, queueInWindow = r.Queue, r.Traces, r.Settled, r.Rounds, r.TotalPerRound,
                }),
                new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }

        return result;
    }

    public static string Format(RowResult r)
    {
        string N(string name) => r.ByName.GetValueOrDefault(name).ToString();
        string Rows(int? v) => v?.ToString() ?? "n/a";
        return $"| {r.Row}{(r.Settled ? "" : " ⚠ unsettled")} | {r.Spec.Flow} | {r.Spec.Call} | {r.Spec.Hops} | {r.Spec.Tasks} | " +
               $"{N("Db.SELECT")} | {N("Db.UPDATE")} | {N("Db.INSERT")} | {N("Db.Query")} | {N("Db.LockAndReadHead")} | " +
               $"{N("Db.InsertInstanceData")} | {r.Other} | **{r.Total}** | {Rows(r.DataRows)} | {Rows(r.TaskRows)} | {r.Queue} | {r.Traces} | {string.Join(" / ", r.TotalPerRound)} |";
    }

    private static string Render(string openObserve, string runtime)
    {
        var text = new StringBuilder()
            .AppendLine("# DbCostLab — Db.* spans per request")
            .AppendLine()
            .AppendLine($"Run started {RunStarted:yyyy-MM-dd HH:mm:ss} UTC · runtime {runtime} · OpenObserve {openObserve} · " +
                        $"domain `{TestDomain.Name}` · rounds per row {Results.Values.FirstOrDefault()?.Rounds ?? 1} (median)")
            .AppendLine()
            .AppendLine(Header)
            .AppendLine(Rule);
        foreach (var r in Results.Values.OrderBy(r => Order(r.Row))) text.AppendLine(Format(r));
        text.AppendLine()
            .AppendLine("`total` = every `Db.*` span in the request's traces (instance-attributed). `queue Db.*` = job / inbox / " +
                        "outbox worker spans in the same window, not instance-attributable — exact only on an otherwise idle runtime. " +
                        "Row counts are lifetime totals of the measured instances (setup start included).");
        return text.ToString();
    }

    private static int Order(string row) => DbCostLabTests.Specs.Keys.ToList().IndexOf(row);

    private static int Median(IEnumerable<int> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted[(sorted.Count - 1) / 2];
    }
}

/// <summary>
/// Optional per-row maximums from <c>dbcost-ceilings.json</c> (committed next to the tests):
/// <c>{ "manual-hop": { "total": 20, "Db.UPDATE": 5, "dataRows": 2 } }</c>. A row without an entry is record-only.
/// </summary>
public static class DbCostCeilings
{
    public static string FilePath
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "vnext.config.json")))
                directory = directory.Parent;
            if (directory is null) throw new InvalidOperationException("vnext.config.json not found above " + AppContext.BaseDirectory);
            return Path.Combine(directory.FullName, "tests", "Core.IntegrationTests", "Tests", "DbCostLab", "dbcost-ceilings.json");
        }
    }

    public static void AssertWithin(string row, RowResult result)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
        if (!document.RootElement.TryGetProperty(row, out var ceilings)) return; // record-only

        var breaches = new List<string>();
        foreach (var ceiling in ceilings.EnumerateObject())
        {
            var actual = result.Column(ceiling.Name);
            if (actual is null) breaches.Add($"{ceiling.Name}: not measurable on this runtime (ceiling {ceiling.Value})");
            else if (actual > ceiling.Value.GetInt32()) breaches.Add($"{ceiling.Name}: {actual} > {ceiling.Value}");
        }

        Assert.True(breaches.Count == 0, $"DbCostLab '{row}' exceeds its ceilings ({FilePath}): {string.Join("; ", breaches)}");
    }
}
