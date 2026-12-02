using System.Threading.Tasks;
using BBT.Workflow.Scripting;

public class DbcostAlwaysTrueRule : ScriptBase, IConditionMapping
{
    public Task<bool> Handler(ScriptContext context)
    {
        return Task.FromResult(true);
    }
}
