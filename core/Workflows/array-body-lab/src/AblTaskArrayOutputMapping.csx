using System.Collections.Generic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// array-body-lab: a script task's output mapping that (wrongly) returns an array as the data to write. Before the fix
/// the array became the whole instance data; now the task fails (its error boundary decides — none here, so the
/// instance faults) and the data stays as it was.
/// </summary>
public class AblTaskArrayOutputMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
        => Task.FromResult(new ScriptResponse());

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse { Data = new List<int> { 1, 2, 3 } });
}
