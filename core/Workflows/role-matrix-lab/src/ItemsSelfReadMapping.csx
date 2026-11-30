using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// role-matrix-items, <c>mirror</c> transition (vnext#1261): a GetInstanceData (type 13) task reads THIS instance WITHOUT
/// task headers and copies the <c>documents</c> array it was served into the unguarded <c>mirroredDocuments</c>.
/// <para>
/// Same pattern as role-matrix-lab's <c>mirror-self</c> (<c>SelfReadMapping.csx</c>): a trigger task carries its caller's
/// credential (sub, act_sub, position, client_id, role) wherever its own mapping sets none. This mapping sets none, so the
/// read is the transition caller's: driven by a viewer, the copied elements must lack <c>addedBy</c> and
/// <c>pages[].reviewer</c>; driven by the auditor, they carry both. Reading <c>mirroredDocuments</c> afterwards as the
/// auditor (who sees everything) shows exactly what the task was served.
/// </para>
/// </summary>
public class ItemsSelfReadMapping : ScriptBase, IMapping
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

        var documents = Get(data, "documents");
        LogInformation($"ItemsSelfReadMapping: documents {(documents == null ? "<absent>" : "copied")}");

        return Task.FromResult(new ScriptResponse
        {
            Data = new
            {
                mirroredDocuments = documents ?? new List<object>()
            }
        });
    }

    private static object? Get(object? node, string name)
    {
        if (node is IDictionary<string, object> dict)
            foreach (var kv in dict)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }
}
