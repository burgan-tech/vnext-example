using System.Collections;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// array-body-lab: a transition mapping that takes a non-object body. It reads the array the client sent and writes an
/// object built from it, so the instance data stays an object and nothing else is lost.
/// </summary>
public class AblCountMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
    {
        dynamic data = new ExpandoObject();
        data.received = context.Body is IList list ? list.Count : -1;
        return Task.FromResult<dynamic>(data);
    }
}
