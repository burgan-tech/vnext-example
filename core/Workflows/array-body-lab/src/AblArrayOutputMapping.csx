using System.Collections.Generic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// array-body-lab: a transition mapping that (wrongly) returns an array. Before the fix the array became the whole
/// instance data; the write funnel now refuses it and the step fails with Instance:100058.
/// </summary>
public class AblArrayOutputMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
        => Task.FromResult<dynamic>(new List<int> { 1, 2, 3 });
}
