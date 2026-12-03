using System;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// transient-input-lab <c>login-throws</c>: a task input mapping that fails while it can read the value, the way a
/// parse of user input does — the exception message quotes the value. A value starting with <c>BAD</c> fails, a
/// missing value (a retry that did not send it again) fails differently, any other value passes.
/// </summary>
public class TiThrowingMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var password = context.TransientInput.GetString("password")
                       ?? throw new InvalidOperationException("transient-input-lab: no password on this hop");
        if (password.StartsWith("BAD", StringComparison.Ordinal))
            throw new FormatException($"The input string '{password}' was not in a correct format.");

        var http = (HttpTask)task;
        http.SetUrl(http.Url.Replace("API_BASEURL", GetConfigValue("Example:ApiBaseUrl", "http://localhost:3001")));
        http.SetBody(new { customerId = password, source = "transient-input-lab-retry" });
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        dynamic data = new ExpandoObject();
        data.retryPassed = true;
        return Task.FromResult(new ScriptResponse { Data = data });
    }
}
