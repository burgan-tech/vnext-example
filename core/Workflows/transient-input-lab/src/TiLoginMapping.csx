using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// transient-input-lab <c>login</c> mapping (vnext#1237): reads both declared fields and stores what a flow may
/// legitimately keep about them (that they arrived, their length) — never the values.
/// </summary>
public class TiLoginMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
    {
        dynamic data = new ExpandoObject();
        data.userName = Member(context.Body, "userName")?.ToString();
        data.passwordSupplied = context.TransientInput.Has("password");
        data.passwordLength = context.TransientInput.GetString("password")?.Length ?? 0;
        data.pinSupplied = context.TransientInput.Has("device.pin");
        data.transientCount = context.TransientInput.Count;
        // The payload the mapping sees has lost the declared members; a sibling field stays.
        data.bodyHasPassword = Member(context.Body, "password") != null;
        data.bodyHasDevice = Member(context.Body, "device") != null;
        data.deviceModel = Member(Member(context.Body, "device"), "model")?.ToString();
        data.rawBodyHasPassword = context.RawBody?.Contains("password") ?? false;
        data.rawBodyHasUserName = context.RawBody?.Contains("userName") ?? false;
        return Task.FromResult<dynamic>(data);
    }

    private static object? Member(object? source, string name)
        => source is System.Collections.Generic.IDictionary<string, object> map && map.TryGetValue(name, out var value)
            ? value
            : null;
}
