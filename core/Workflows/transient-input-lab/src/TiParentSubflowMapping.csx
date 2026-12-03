using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// transient-input-lab-parent: starts transient-input-lab as a SubFlow. The child's start transition declares
/// <c>startSecret</c>; the parent sends none (a runtime-produced payload), so the child starts with an empty holder.
/// </summary>
public class TiParentSubflowMapping : ScriptBase, ISubFlowMapping
{
    public Task<ScriptResponse> InputHandler(ScriptContext context)
    {
        dynamic input = new ExpandoObject();
        input.userName = Member(context.Instance.Data, "userName")?.ToString();
        return Task.FromResult(new ScriptResponse { Data = input });
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        dynamic output = new ExpandoObject();
        output.childSettled = true;
        return Task.FromResult(new ScriptResponse { Data = output });
    }

    private static object? Member(object? source, string name)
        => source is System.Collections.Generic.IDictionary<string, object> map && map.TryGetValue(name, out var value)
            ? value
            : null;
}
