using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// transient-input-lab: the automatic hop chained after <c>login</c> runs in the same request but is a new hop. Its
/// task input mapping reports what it can see — the count of transient values and whether the raw body still names
/// the field — through the echo endpoint, so the output mapping can store it.
/// </summary>
public class TiChainProbeMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var http = (HttpTask)task;
        http.SetUrl(http.Url.Replace("API_BASEURL", GetConfigValue("Example:ApiBaseUrl", "http://localhost:3001")));
        var rawHasPassword = context.RawBody?.Contains("password") ?? false;
        http.SetBody(new
        {
            customerId = $"count:{context.TransientInput.Count};raw:{rawHasPassword}",
            source = "chain-probe"
        });
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        string? echoed = context.Body?.data?.echo?.customerId;
        dynamic data = new ExpandoObject();
        data.chainProbe = echoed;
        return Task.FromResult(new ScriptResponse { Data = data });
    }
}
