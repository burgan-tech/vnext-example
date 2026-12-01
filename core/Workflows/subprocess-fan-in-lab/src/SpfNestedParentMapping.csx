using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: starts spf-parent as a SubFlow of spf-grandparent with the grandparent's items and expected
/// count (vnext#1259) — the fan-in gate then lives in a SubFlow child.
/// </summary>
public class SpfNestedParentMapping : ScriptBase, ISubFlowMapping
{
    public Task<ScriptResponse> InputHandler(ScriptContext context)
    {
        dynamic input = new ExpandoObject();
        input.items = GetPropertyValue<object>(context.Instance?.Data, "items", null);
        input.expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
        return Task.FromResult(new ScriptResponse { Data = input });
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse());
}
