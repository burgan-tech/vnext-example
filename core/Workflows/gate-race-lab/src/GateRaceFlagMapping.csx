using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// gate-race-lab: the `set-flag` updateData's slow HTTP task (gate-race-state only; MockLab
/// api/gate-race/flag-800/flag). Writes the answer's `flag` into the data, 800 ms after the updateData
/// loaded the instance — i.e. after the chain has committed `b` and parked.
/// </summary>
public class GateRaceFlagMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        if (task is HttpTask http)
        {
            http.SetUrl(http.Url.Replace("API_BASEURL", GetConfigValue("Example:ApiBaseUrl", "http://localhost:3001")));
        }
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        dynamic result = new ExpandoObject();
        var target = (IDictionary<string, object>)result;
        object flag = null;
        try { flag = context.Body?.data?.flag; } catch { }
        target["flag"] = flag != null && bool.TryParse(flag.ToString(), out var parsed) && parsed;
        target["flagAt"] = DateTime.UtcNow.ToString("o");
        return Task.FromResult(new ScriptResponse { Data = result });
    }
}
