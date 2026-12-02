using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// dbcost-lab: starts dbcost-subprocess-later through a SYNC SubProcess task and records the child's id, so the
/// test can tie the child's spans and rows to the measured request.
/// </summary>
public class DbcostSubProcessLaterMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var sub = task as SubProcessTask;
        if (sub == null) throw new InvalidOperationException("Task must be a SubProcessTask");

        sub.SetDomain("core");
        sub.SetFlow("dbcost-subprocess-later");
        sub.SetVersion("1.0.0");
        sub.SetBody(new { });
        sub.SetKey(context.Instance.Id.ToString());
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
