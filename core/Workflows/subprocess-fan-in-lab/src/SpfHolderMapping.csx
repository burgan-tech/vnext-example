using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>subprocess-fan-in-lab: starts the spf-holder SubFlow empty; nothing flows back (vnext#1259).</summary>
public class SpfHolderMapping : ScriptBase, ISubFlowMapping
{
    public Task<ScriptResponse> InputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse { Data = new ExpandoObject() });

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse());
}
