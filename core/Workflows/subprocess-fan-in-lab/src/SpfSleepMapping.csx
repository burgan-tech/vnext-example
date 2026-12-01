using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// subprocess-fan-in-lab (cross-domain, vnext#1259): the task of spf-xd-slow-child's automatic <c>done</c>. It waits
/// <c>$.sleepMs</c> (default 65 s) inside the child's own start — past the orchestration's 60 s remote-invocation timeout —
/// so the parent's start call fails while the child lives on and ends later.
/// </summary>
public class SpfSleepMapping : ScriptBase, IMapping
{
    public async Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        // Typed, not var: Data is dynamic (see SpfXdAllSettledRule).
        int sleepMs = GetPropertyValue<int>(context.Instance?.Data, "sleepMs", 65000);
        await Task.Delay(sleepMs);
        return new ScriptResponse();
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse());
}
