using System.Linq;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: a gate that waits on EVERY child, whatever its flow (vnext#1259). The parent that carries it
/// lists spf-child and spf-instant-child in wakeOnSubProcessEnd but not spf-other-child, so the end of an
/// spf-other-child closes its correlation and wakes nothing — the case where the last child to end is not one the
/// gate is woken by.
/// </summary>
public class SpfAllChildrenRule : ScriptBase, IConditionMapping
{
    public async Task<bool> Handler(ScriptContext context)
    {
        var expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
        if (expected <= 0)
            return false;

        var children = await context.Related.SubCorrelationsAsync();
        return children.Count >= expected && children.All(child => child.CorrelationCompleted);
    }
}
