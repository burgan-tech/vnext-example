using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab: the task of spf-child's <c>boom</c> transition. It always throws, and the child
/// declares no error boundary, so the child faults — the parent sees its SubProcess end as Faulted.
/// </summary>
public class SpfBoomMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
        => throw new InvalidOperationException("subprocess-fan-in-lab: boom");

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse());
}
