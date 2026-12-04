using System;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// json-patch-lab: the updateData hop's onExecution script task. It fails when the REQUEST carries the header
/// <c>x-jpl-fail: 1</c> and does nothing otherwise — so a test can fault the hop AFTER its JSON Patch was applied, then
/// retry it with a request that does not carry the header (a retry runs with its own headers).
/// </summary>
public class JplFailOnHeaderMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        string? fail = null;
        try
        {
            fail = (string?)context.Headers["x-jpl-fail"];
        }
        catch (Exception)
        {
            // header absent on this request
        }

        if (fail == "1")
            throw new InvalidOperationException("json-patch-lab: failing after the patch, as the request asked (x-jpl-fail: 1)");

        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
        => Task.FromResult(new ScriptResponse());
}
