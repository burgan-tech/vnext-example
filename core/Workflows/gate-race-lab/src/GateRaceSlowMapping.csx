using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// gate-race-lab: the `to-b` hop's slow HTTP task (MockLab api/gate-race/delay-{ms}/slow). Resolves the
/// API_BASEURL placeholder; the output writes `slow: true` so the hop has a data output that lands AFTER
/// the test's concurrent `set-flag` updateData.
/// </summary>
public class GateRaceSlowMapping : ScriptBase, IMapping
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
        object slow = null;
        try { slow = context.Body?.data?.slow; } catch { }
        target["slow"] = slow != null && bool.TryParse(slow.ToString(), out var parsed) && parsed;
        target["slowAt"] = DateTime.UtcNow.ToString("o");
        return Task.FromResult(new ScriptResponse { Data = result });
    }
}
