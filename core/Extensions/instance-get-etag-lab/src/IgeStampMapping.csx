using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// instance-get-etag-lab: GetInstance extension of ige-extended. Calls the MockLab route with the instance id in the
/// query (`?instance={id}`). MockLab answers a stable stamp per instance until a test moves it (a per-instance rule
/// set through the MockLab admin API), so the extension's output can change while the instance is never written.
/// </summary>
public class IgeStampMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        var httpTask = task as HttpTask;
        if (httpTask == null) throw new InvalidOperationException("Task must be an HttpTask");
        var url = httpTask.Url.Replace("API_BASEURL", GetConfigValue("Example:ApiBaseUrl", "http://localhost:3001"));
        var instance = context.Instance?.Id.ToString() ?? "";
        httpTask.SetUrl(url + (url.Contains("?") ? "&" : "?") + "instance=" + Uri.EscapeDataString(instance));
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
