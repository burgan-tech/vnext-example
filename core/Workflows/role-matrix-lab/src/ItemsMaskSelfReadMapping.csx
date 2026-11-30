using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// role-matrix-items-mask, <c>mirror</c> transition (vnext#1261): a GetInstanceData (type 13) task reads THIS instance
/// WITHOUT task headers and copies the <c>cards</c> array it was served into the unguarded <c>mirroredCards</c>.
/// <para>
/// Header-less = the transition caller's read (the <c>mirror-self</c> pattern). Driven by a viewer the copy holds the
/// masks (<c>cards[].pan</c> keepLast 4, <c>cards[].history[].ref</c> → <c>***</c>); driven by the auditor, <c>pan</c> in
/// clear and <c>ref</c> still <c>***</c> (no exemption on it). <c>mirroredCards</c> is unguarded, so whatever was copied
/// is served verbatim to every reader afterwards.
/// </para>
/// </summary>
public class ItemsMaskSelfReadMapping : ScriptBase, IMapping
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

        var cards = Get(data, "cards");
        LogInformation($"ItemsMaskSelfReadMapping: cards {(cards == null ? "<absent>" : "copied")}");

        return Task.FromResult(new ScriptResponse
        {
            Data = new
            {
                mirroredCards = cards ?? new List<object>()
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
