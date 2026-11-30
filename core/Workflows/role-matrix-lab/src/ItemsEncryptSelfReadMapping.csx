using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// role-matrix-items-encrypt, <c>mirror</c> transition (vnext#1261): a GetInstanceData (type 13) task reads THIS instance
/// WITHOUT task headers (= as the transition caller, the <c>mirror-self</c> pattern) and records what it was served for
/// each <c>ids</c> element in the unguarded <c>mirroredIds</c>.
/// <para>
/// A token is never copied: the write funnel refuses an <c>ENCRYPTED:</c> value at any path other than its own rule key
/// (it would fault the instance), so <c>ssn</c> is recorded as <c>"&lt;token&gt;"</c> when the task was served the token
/// (a non-exempt caller) and as the plaintext otherwise (the auditor). <c>ref</c> (hash, no exemption) is recorded as
/// <c>"&lt;digest&gt;"</c> when it is a <c>HASHED:</c> digest. <c>label</c> is copied as served.
/// </para>
/// </summary>
public class ItemsEncryptSelfReadMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var get = task as GetInstanceDataTask ?? throw new InvalidOperationException("Task must be a GetInstanceDataTask");
        get.SetInstance(context.Instance.Id.ToString());
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        // Body = { isSuccess, data: <GetInstanceDataOutput { data, extensions, ... }>, ... }
        object? body = context.Body;
        var dto = Get(body, "data") ?? body;
        var data = Get(dto, "data") ?? dto;

        var mirrored = new List<object>();
        if (Get(data, "ids") is IEnumerable<object> ids)
        {
            foreach (var element in ids)
            {
                mirrored.Add(new Dictionary<string, object?>
                {
                    ["label"] = Get(element, "label")?.ToString(),
                    ["ssn"] = Marker(Get(element, "ssn")?.ToString()),
                    ["ref"] = Marker(Get(element, "ref")?.ToString())
                });
            }
        }

        LogInformation($"ItemsEncryptSelfReadMapping: {mirrored.Count} ids recorded");

        return Task.FromResult(new ScriptResponse
        {
            Data = new
            {
                mirroredIds = mirrored
            }
        });
    }

    private static string Marker(string? value) =>
        value == null ? "<absent>"
        : value.StartsWith("ENCRYPTED:", StringComparison.Ordinal) ? "<token>"
        : value.StartsWith("HASHED:", StringComparison.Ordinal) ? "<digest>"
        : value;

    private static object? Get(object? node, string name)
    {
        if (node is IDictionary<string, object> dict)
            foreach (var kv in dict)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }
}
