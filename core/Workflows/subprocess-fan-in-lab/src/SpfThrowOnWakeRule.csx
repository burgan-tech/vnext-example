using System;
using System.Linq;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: a broken gate rule (vnext#1259). It answers false while no child has ended — so the parent
/// enters the gate normally — and throws once any child has, i.e. on the evaluation a child's end triggers.
/// </summary>
public class SpfThrowOnWakeRule : ScriptBase, IConditionMapping
{
    public async Task<bool> Handler(ScriptContext context)
    {
        var children = await context.Related.SubCorrelationsAsync("spf-child");
        if (children.Any(child => child.CorrelationCompleted))
            throw new InvalidOperationException("spf-throw-on-wake: the gate rule is broken");

        return false;
    }
}
