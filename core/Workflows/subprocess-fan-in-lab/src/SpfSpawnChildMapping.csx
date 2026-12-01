using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: starts one SubProcess child per item of <c>$.items</c> (vnext#1259). Each item may name its
/// child flow (<c>flow</c>, default <c>spf-child</c>) and domain (<c>domain</c>, default <c>core</c>); the parent's
/// <c>childSync</c> (default false) starts every child synchronously — a child that runs straight to its end then ends
/// inside its own start, before the parent wrote the correlation. The child key is derived from the parent id and the
/// item id, so a test can find every child from the parent id alone and end it in the order it chooses.
/// </summary>
public class SpfSpawnChildMapping : ScriptBase, IFanOutMapping
{
    /// <summary>The lab's component version; keep in step with VERSION in build-subprocess-fan-in-lab.py.</summary>
    private const string LabVersion = "1.0.7";

    public Task<ScriptResponse> ItemInputHandler(WorkflowTask task, ScriptContext context, FanOutItem item)
    {
        var sub = task as SubProcessTask;
        if (sub == null) throw new InvalidOperationException("The fan-out inner task must be a SubProcessTask");

        object value = item.Value;
        sub.SetDomain(GetPropertyValue<string>(value, "domain", "core"));
        sub.SetFlow(GetPropertyValue<string>(value, "flow", "spf-child"));
        sub.SetVersion(LabVersion);
        sub.SetBody(new { item = item.ItemKey });
        sub.SetKey($"spf-{context.Instance.Id:N}-{item.ItemKey}");
        sub.SetSync(GetPropertyValue<bool>(context.Instance?.Data, "childSync", false));
        return Task.FromResult(new ScriptResponse());
    }
}
