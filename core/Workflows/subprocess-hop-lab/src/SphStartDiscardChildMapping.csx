using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-hop-lab S4: order 1 of the discarded hop. Starts sp-discard-child (same domain, sync) and hands it the
/// parent id; the order-2 task then fails, so the hop is discarded and its own output (and data) never lands. The
/// test finds the children by the parentId attribute they carry, not through the parent.
/// </summary>
public class SphStartDiscardChildMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var sub = task as SubProcessTask;
        if (sub == null) throw new InvalidOperationException("Task must be a SubProcessTask");

        sub.SetDomain("core");
        sub.SetFlow("sp-discard-child");
        sub.SetVersion("1.0.0");
        sub.SetBody(new { parentId = context.Instance.Id.ToString() });
        sub.SetSync(true);
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        return Task.FromResult(new ScriptResponse());
    }
}
