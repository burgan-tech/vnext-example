using System.Linq;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab (cross-domain): the fan-in gate of spf-xd-parent (vnext#1259) — opens when every child of
/// <c>$.childFlow</c> (spf-xd-child by default) it started in the partner domain has ended. Reads the parent's own
/// correlation rows, so no child is read across the domain boundary.
/// </summary>
public class SpfXdAllSettledRule : ScriptBase, IConditionMapping
{
    public async Task<bool> Handler(ScriptContext context)
    {
        var expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
        if (expected <= 0)
            return false;

        // Typed, not var: Data is dynamic, so a var here stays dynamic and the lambda below would not compile (CS1977).
        string childFlow = GetPropertyValue<string>(context.Instance?.Data, "childFlow", "spf-xd-child");
        var children = await context.Related.SubCorrelationsAsync(childFlow);
        return children.Count >= expected && children.All(child => child.CorrelationCompleted);
    }
}
