using System.Collections.Generic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>gate-race-lab: the parked gate on `b` — `go` fires once the data carries `flag: true`.</summary>
public class GateRaceFlagRule : ScriptBase, IConditionMapping
{
    public Task<bool> Handler(ScriptContext context)
    {
        var data = context.Instance?.Data as IDictionary<string, object>;
        var open = data != null && data.TryGetValue("flag", out var raw) && raw != null
                   && bool.TryParse(raw.ToString(), out var flag) && flag;
        return Task.FromResult(open);
    }
}
