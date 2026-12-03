using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>transient-input-lab: the automatic transitions fire unconditionally.</summary>
public class TiAlwaysRule : ScriptBase, IConditionMapping
{
    public Task<bool> Handler(ScriptContext context) => Task.FromResult(true);
}
