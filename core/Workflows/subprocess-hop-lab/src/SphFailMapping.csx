using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-hop-lab S4: order 2 of the discarded hop. Always throws and the transition carries no error boundary,
/// so the hop fails unhandled: the instance faults at the source state and the whole hop is discarded.
/// </summary>
public class SphFailMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        throw new InvalidOperationException("subprocess-hop-lab: deliberate failure after the SubProcess task");
    }
}
