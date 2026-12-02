using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Core.IntegrationTests.Tests.DbCostLab;

/// <summary>
/// Counts the <c>Db.*</c> spans one measured request caused, from OpenObserve's trace stream over REST.
/// <para>
/// <b>How spans are tied to the request.</b> The runtime stamps <c>vnext.instance.id</c> (OpenObserve
/// column <c>vnext_instance_id</c>; also <c>vnext_root_instance_id</c> / <c>vnext_parent_instance_id</c>
/// on SubFlow descendants) on its business spans — <c>Instance.Create</c>, <c>Admission.Reserve</c>,
/// <c>Db.LockAndReadHead</c>, <c>Db.InsertInstanceData</c>, <c>Instance.Activation/*</c>, the
/// <c>*.Handle</c> / <c>TransitionJob.Execute/*</c> roots of asynchronous work. The EF/Npgsql command
/// spans (<c>Db.SELECT</c>, <c>Db.UPDATE</c>, <c>Db.INSERT</c>, <c>Db.Query</c>) do NOT carry it; they share
/// the trace id. So the counter (1) collects every trace in the time window that holds a span tagged
/// with one of the measured instance ids, plus the trace ids the test sent itself (<c>traceparent</c>) and
/// the traces carrying its <c>x-request-id</c> as baggage (<c>x_request_id</c>),
/// (2) drops traces rooted in a <c>GET</c> server span — the test's own polling and row reads — and
/// (3) counts the <c>Db.*</c> spans of the remaining traces by name.
/// </para>
/// <para>
/// <b>Not attributable.</b> Queue bookkeeping runs in the worker's own trace with no instance tag:
/// Dapr job callbacks (<c>POST /job/{jobName}</c> → claim/finish the <c>BackgroundJobs</c> row),
/// <c>Inbox.Process</c>, <c>Outbox.Process</c> and <c>POST events/*</c>. Those <c>Db.*</c> spans are
/// reported separately as <see cref="DbSpanCounts.QueueInWindow"/>: everything of that kind in the
/// window for this domain — exact only while nothing else runs on the runtime.
/// </para>
/// <para>
/// Unreachable OpenObserve, rejected credentials, or no span for the test's own trace after a bounded
/// wait all raise <see cref="Xunit.SkipException"/> — the measurement is skipped, never failed or
/// passed silently.
/// </para>
/// </summary>
public sealed class OpenObserveDbSpanCounter : IDisposable
{
    /// <summary>The span names the table breaks out; every other <c>Db.*</c> name still counts in the total.</summary>
    public static readonly string[] BrokenOutNames =
        ["Db.SELECT", "Db.UPDATE", "Db.INSERT", "Db.Query", "Db.LockAndReadHead", "Db.InsertInstanceData"];

    private static readonly string[] QueueRoots =
        ["POST /job/{jobName}", "Inbox.Process", "Outbox.Process", "POST events/{name}/{version}"];

    private readonly HttpClient _http;
    private readonly string _searchUrl;
    private readonly string _stream;
    private readonly TimeSpan _wait;

    public OpenObserveDbSpanCounter()
    {
        var baseUrl = Env("OPENOBSERVE_URL", "http://localhost:5080").TrimEnd('/');
        var org = Env("OPENOBSERVE_ORG", "default");
        _stream = Env("OPENOBSERVE_STREAM", "vnext");
        _searchUrl = $"{baseUrl}/api/{org}/_search?type=traces";
        _wait = TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("DBCOST_OO_WAIT_SECONDS"), out var s) ? s : 45);

        // Defaults are the root login of vnext's etc/docker/docker-compose.yml (local dev stack only).
        var user = Env("OPENOBSERVE_USER", "root@example.com");
        var password = Env("OPENOBSERVE_PASSWORD", "Complexpass#@123");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
    }

    public string Endpoint => _searchUrl;

    /// <summary>Skips the calling test when OpenObserve does not answer an authenticated search.</summary>
    public async Task EnsureReachableAsync()
    {
        var now = NowMicros();
        try
        {
            await QueryAsync($"SELECT count(*) AS c FROM \"{_stream}\"", now - 60_000_000, now);
        }
        catch (SkipException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new SkipException($"OpenObserve unreachable at {_searchUrl} ({ex.GetType().Name}: {ex.Message}) — DbCostLab measures nothing without traces");
        }
        catch (InvalidOperationException ex)
        {
            // e.g. a fresh OpenObserve without the trace stream yet: there is nothing to count.
            throw new SkipException($"OpenObserve cannot search stream '{_stream}': {ex.Message}");
        }
    }

    /// <summary>
    /// Waits (bounded) until the spans of the measured request have landed and stopped changing, then
    /// returns the per-name counts.
    /// </summary>
    /// <param name="window">Request window; span start times outside it are not counted.</param>
    /// <param name="instanceIds">Every instance the request touched (parent, children).</param>
    /// <param name="ownTraceIds">Trace ids the test sent in <c>traceparent</c> on the measured request(s).</param>
    /// <param name="ownRequestIds"><c>x-request-id</c> values of those requests (baggage column <c>x_request_id</c>).</param>
    public async Task<DbSpanCounts> CountAsync(
        (DateTimeOffset Start, DateTimeOffset End) window, IReadOnlyCollection<string> instanceIds,
        IReadOnlyCollection<string> ownTraceIds, IReadOnlyCollection<string> ownRequestIds)
    {
        var start = ToMicros(window.Start);
        var end = ToMicros(window.End);
        var clock = Stopwatch.StartNew();
        DbSpanCounts? previous = null;

        while (true)
        {
            var current = await ReadOnceAsync(start, end, instanceIds, ownTraceIds, ownRequestIds);

            // Settled = our own trace has landed and two reads ≥ 3 s apart agree (the collector batches).
            if (current.OwnTraceSeen && previous is not null && previous.SameAs(current)) return current;

            if (clock.Elapsed > _wait)
            {
                if (!current.OwnTraceSeen)
                    throw new SkipException(
                        $"OpenObserve returned no span for trace(s) {string.Join(",", ownTraceIds)} within {_wait.TotalSeconds:0}s " +
                        "— the runtime is not exporting to this OpenObserve (otel collector?), nothing to measure");
                return current with { Settled = false };
            }

            previous = current;
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    private async Task<DbSpanCounts> ReadOnceAsync(
        long start, long end, IReadOnlyCollection<string> instanceIds, IReadOnlyCollection<string> ownTraceIds,
        IReadOnlyCollection<string> ownRequestIds)
    {
        var ids = InList(instanceIds);
        var own = InList(ownTraceIds);
        var tagged =
            $"vnext_instance_id IN ({ids}) OR vnext_root_instance_id IN ({ids}) OR vnext_parent_instance_id IN ({ids}) " +
            $"OR workflow_instance_id IN ({ids}) OR trace_id IN ({own}) OR x_request_id IN ({InList(ownRequestIds)})";

        // Every candidate trace, flagged when its root span is a GET server span (a read, not the request).
        var traces = await QueryAsync(
            $"SELECT trace_id, max(CASE WHEN span_kind = '2' AND operation_name LIKE 'GET %' " +
            $"AND (reference_parent_span_id IS NULL OR reference_parent_span_id = '') THEN 1 ELSE 0 END) AS is_read " +
            $"FROM \"{_stream}\" WHERE trace_id IN (SELECT DISTINCT trace_id FROM \"{_stream}\" WHERE {tagged}) GROUP BY trace_id",
            start, end, 2000);

        var kept = traces
            .Where(h => h.GetProperty("is_read").GetInt64() == 0 ||
                        ownTraceIds.Contains(h.GetProperty("trace_id").GetString()))
            .Select(h => h.GetProperty("trace_id").GetString()!)
            .ToList();
        var readTraces = traces.Count - kept.Count;
        var ownSeen = kept.Any(ownTraceIds.Contains);

        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        if (kept.Count > 0)
        {
            foreach (var hit in await QueryAsync(
                         $"SELECT operation_name, count(*) AS c FROM \"{_stream}\" WHERE trace_id IN ({InList(kept)}) " +
                         "AND operation_name LIKE 'Db.%' GROUP BY operation_name", start, end, 200))
            {
                byName[hit.GetProperty("operation_name").GetString()!] = (int)hit.GetProperty("c").GetInt64();
            }
        }

        var exclude = kept.Count > 0 ? $"AND d.trace_id NOT IN ({InList(kept)})" : "";
        var queue = await QueryAsync(
            $"SELECT count(*) AS c FROM \"{_stream}\" d JOIN (SELECT trace_id FROM \"{_stream}\" " +
            $"WHERE (reference_parent_span_id IS NULL OR reference_parent_span_id = '') " +
            $"AND operation_name IN ({InList(QueueRoots)}) AND service_service_namespace = '{Escape(Infrastructure.TestDomain.Name)}') r " +
            $"ON d.trace_id = r.trace_id WHERE d.operation_name LIKE 'Db.%' {exclude}", start, end);
        var queueCount = queue.Count > 0 ? (int)queue[0].GetProperty("c").GetInt64() : 0;

        return new DbSpanCounts(byName, kept.Count, readTraces, queueCount, ownSeen, Settled: true);
    }

    private async Task<List<JsonElement>> QueryAsync(string sql, long start, long end, int size = 100)
    {
        var payload = JsonSerializer.Serialize(new
        {
            query = new { sql, start_time = start, end_time = end, from = 0, size }
        });
        using var response = await _http.PostAsync(_searchUrl, new StringContent(payload, Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SkipException($"OpenObserve rejected the credentials ({(int)response.StatusCode}) — set OPENOBSERVE_USER / OPENOBSERVE_PASSWORD");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"OpenObserve search failed {(int)response.StatusCode}: {body}\nSQL: {sql}");

        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("hits", out var hits)
            ? hits.EnumerateArray().Select(h => h.Clone()).ToList()
            : [];
    }

    private static string InList(IEnumerable<string> values)
    {
        var list = values.Select(v => $"'{Escape(v)}'").ToList();
        return list.Count == 0 ? "''" : string.Join(",", list);
    }

    private static string Escape(string value) => value.Replace("'", "''");

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public static long ToMicros(DateTimeOffset at) => (at.ToUnixTimeMilliseconds()) * 1000;

    private static long NowMicros() => ToMicros(DateTimeOffset.UtcNow);

    public void Dispose() => _http.Dispose();
}

/// <summary>Per-name <c>Db.*</c> span counts of one measured request.</summary>
/// <param name="ByName">Counts by span name (every <c>Db.*</c> name seen).</param>
/// <param name="Traces">Traces counted (request trace + asynchronous continuations).</param>
/// <param name="ReadTraces">Candidate traces dropped because they were GET reads.</param>
/// <param name="QueueInWindow">Window-scoped <c>Db.*</c> spans of queue workers (job / inbox / outbox), not instance-attributable.</param>
/// <param name="OwnTraceSeen">The test's own request trace has landed.</param>
/// <param name="Settled">False when the bounded wait ended before two reads agreed.</param>
public sealed record DbSpanCounts(
    IReadOnlyDictionary<string, int> ByName, int Traces, int ReadTraces, int QueueInWindow, bool OwnTraceSeen, bool Settled)
{
    public int Total => ByName.Values.Sum();

    public int Get(string name) => ByName.TryGetValue(name, out var c) ? c : 0;

    public bool SameAs(DbSpanCounts other) =>
        Traces == other.Traces && QueueInWindow == other.QueueInWindow &&
        ByName.Count == other.ByName.Count && ByName.All(kv => other.Get(kv.Key) == kv.Value);
}
