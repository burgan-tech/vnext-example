using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>dbcost-lab: parent -> SubFlow child passes nothing; child -> parent marks completion.</summary>
public class DbcostSubFlowMapping : ScriptBase, ISubFlowMapping
{
    public Task<ScriptResponse> InputHandler(ScriptContext context) =>
        Task.FromResult(new ScriptResponse { Data = new ExpandoObject() });

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        dynamic merged = new ExpandoObject();
        ((IDictionary<string, object>)merged)["childCompleted"] = true;
        return Task.FromResult(new ScriptResponse { Data = merged });
    }
}
