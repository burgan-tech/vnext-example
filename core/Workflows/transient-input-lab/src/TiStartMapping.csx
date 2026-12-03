using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// transient-input-lab start mapping (vnext#1237): the start transition declares <c>startSecret</c> as transient
/// input. The mapping reads it and stores only the fact that it arrived — never the value.
/// </summary>
public class TiStartMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
    {
        dynamic data = new ExpandoObject();
        data.userName = Member(context.Body, "userName")?.ToString();
        data.startSecretSupplied = context.TransientInput.Has("startSecret");
        data.startSecretLength = context.TransientInput.GetString("startSecret")?.Length ?? 0;
        // The declared member left the raw body before any script ran.
        data.startRawBodyHasSecret = context.RawBody?.Contains("startSecret") ?? false;
        return Task.FromResult<dynamic>(data);
    }

    private static object? Member(object? source, string name)
        => source is System.Collections.Generic.IDictionary<string, object> map && map.TryGetValue(name, out var value)
            ? value
            : null;
}
