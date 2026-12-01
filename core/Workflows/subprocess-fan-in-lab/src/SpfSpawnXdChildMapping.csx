using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab (cross-domain, vnext#1259): starts one SubProcess child per item of <c>$.items</c> in ANOTHER
/// domain — <c>$.childDomain</c>/<c>$.childFlow</c>/<c>$.childVersion</c> of the parent (spf-xd-parent in core starts
/// spf-xd-child in partner; spf-xd-partner-parent in partner starts spf-child in core). Key
/// <c>spf-{parentId:N}-{itemId}</c>; started synchronously when <c>$.childSync</c> is true (a child that ends at once then
/// ends inside its own start), else async.
/// </summary>
public class SpfSpawnXdChildMapping : ScriptBase, IFanOutMapping
{
    /// <summary>The partner lab version (build-subprocess-fan-in-lab.py PARTNER_VERSION).</summary>
    private const string PartnerVersion = "1.0.4";

    public Task<ScriptResponse> ItemInputHandler(WorkflowTask task, ScriptContext context, FanOutItem item)
    {
        var sub = task as SubProcessTask;
        if (sub == null) throw new InvalidOperationException("The fan-out inner task must be a SubProcessTask");

        sub.SetDomain(GetPropertyValue<string>(context.Instance?.Data, "childDomain", "partner"));
        sub.SetFlow(GetPropertyValue<string>(context.Instance?.Data, "childFlow", "spf-xd-child"));
        sub.SetVersion(GetPropertyValue<string>(context.Instance?.Data, "childVersion", PartnerVersion));
        sub.SetBody(new { item = item.ItemKey });
        sub.SetKey($"spf-{context.Instance.Id:N}-{item.ItemKey}");
        sub.SetSync(GetPropertyValue<bool>(context.Instance?.Data, "childSync", false));
        return Task.FromResult(new ScriptResponse());
    }
}
