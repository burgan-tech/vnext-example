using System.Linq;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: the fan-in gate (vnext#1259). Opens when every spf-child the parent started has ended —
/// completed, faulted or cancelled all count — read from the parent's own correlation rows through
/// <c>context.Related.SubCorrelationsAsync</c>, which reads no child and so has no cap on how many it counts.
/// <c>expected</c> comes from the start body, so a correlation that was never written (a failed spawn) keeps the gate
/// shut instead of letting it open early.
/// </summary>
public class SpfAllSettledRule : ScriptBase, IConditionMapping
{
    public async Task<bool> Handler(ScriptContext context)
    {
        var expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
        if (expected <= 0)
            return false;

        var children = await context.Related.SubCorrelationsAsync("spf-child");
        return children.Count >= expected && children.All(child => child.CorrelationCompleted);
    }
}
