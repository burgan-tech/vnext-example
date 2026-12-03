using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// instance-get-etag-lab: GetInstance extension of ige-extended. Calls a MockLab route that answers a fresh guid
/// on every call, so the extension's output changes on every GET while the instance itself is never written.
/// </summary>
public class IgeStampMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var httpTask = task as HttpTask;
        if (httpTask == null) throw new InvalidOperationException("Task must be an HttpTask");
        httpTask.SetUrl(httpTask.Url.Replace("API_BASEURL", GetConfigValue("Example:ApiBaseUrl", "http://localhost:3001")));
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        object stamp = null;
        try { stamp = context.Body?.data?.data?.stamp; } catch { }
        if (stamp == null) { try { stamp = context.Body?.data?.stamp; } catch { } }

        dynamic result = new ExpandoObject();
        ((IDictionary<string, object>)result)["stamp"] = stamp?.ToString();
        return Task.FromResult(new ScriptResponse { Data = result });
    }
}
