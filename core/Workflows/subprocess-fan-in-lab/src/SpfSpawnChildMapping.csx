using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: starts one spf-child per item of <c>$.items</c> through an ASYNC SubProcess task
/// (vnext#1259). The child key is derived from the parent id and the item id, so a test can find every
/// child from the parent id alone and end it in the order it chooses.
/// </summary>
public class SpfSpawnChildMapping : ScriptBase, IFanOutMapping
{
    public Task<ScriptResponse> ItemInputHandler(WorkflowTask task, ScriptContext context, FanOutItem item)
    {
        var sub = task as SubProcessTask;
        if (sub == null) throw new InvalidOperationException("The fan-out inner task must be a SubProcessTask");

        sub.SetDomain("core");
        sub.SetFlow("spf-child");
        sub.SetVersion("1.0.1");
        sub.SetBody(new { item = item.ItemKey });
        sub.SetKey($"spf-{context.Instance.Id:N}-{item.ItemKey}");
        sub.SetSync(false);
        return Task.FromResult(new ScriptResponse());
    }
}
