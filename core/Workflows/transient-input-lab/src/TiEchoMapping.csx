using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// transient-input-lab: sends the transient values downstream (MockLab <c>api/dml/echo</c>, which echoes
/// <c>customerId</c> and <c>customer.name</c> back). The input mapping is one of the two places that can read them;
/// the output mapping keeps only the fact that the downstream echoed something.
/// </summary>
public class TiEchoMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var http = (HttpTask)task;
        http.SetUrl(http.Url.Replace("API_BASEURL", GetConfigValue("Example:ApiBaseUrl", "http://localhost:3001")));
        http.SetBody(new
        {
            customerId = context.TransientInput.GetString("password"),
            customer = new { name = context.TransientInput.GetString("device.pin") },
            source = "transient-input-lab"
        });
        // Audit data of the journaled request: the runtime withholds it whole for this hop.
        return Task.FromResult(new ScriptResponse { Data = new { sentPassword = context.TransientInput.GetString("password") } });
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        string? echoed = context.Body?.data?.echo?.customerId;
        dynamic data = new ExpandoObject();
        data.echoReceived = !string.IsNullOrEmpty(echoed);
        data.echoLength = echoed?.Length ?? 0;
        return Task.FromResult(new ScriptResponse { Data = data });
    }
}
