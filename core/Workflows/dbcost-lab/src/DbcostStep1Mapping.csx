using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>dbcost-lab: task output 1 — writes one key so every task produces a data output.</summary>
public class DbcostStep1Mapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context) =>
        Task.FromResult(new ScriptResponse());

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        dynamic result = new ExpandoObject();
        ((IDictionary<string, object>)result)["step1"] = 1;
        return Task.FromResult(new ScriptResponse { Data = result });
    }
}
