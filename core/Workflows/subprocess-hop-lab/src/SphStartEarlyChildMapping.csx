using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-hop-lab S1: starts sp-early-child through a SYNC same-domain SubProcess task. The child runs straight
/// to its Finish state inside its own start, so its terminal event can reach the parent's domain before the parent's
/// hop has committed the P correlation. Records the child id so the test can match the correlation.
/// </summary>
public class SphStartEarlyChildMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var sub = task as SubProcessTask;
        if (sub == null) throw new InvalidOperationException("Task must be a SubProcessTask");

        sub.SetDomain("core");
        sub.SetFlow("sp-early-child");
        sub.SetVersion("1.0.0");
        sub.SetBody(new { parentId = context.Instance.Id.ToString() });
        sub.SetSync(true);
        return Task.FromResult(new ScriptResponse());
    }

    // Same-domain start output nests under data.value; read the flat shape too.
    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        object id = null;
        try { id = context.Body?.data?.value?.id; } catch { }
        if (id == null) { try { id = context.Body?.data?.id; } catch { } }

        dynamic result = new ExpandoObject();
        ((IDictionary<string, object>)result)["childId"] = id?.ToString();
        return Task.FromResult(new ScriptResponse { Data = result });
    }
}
