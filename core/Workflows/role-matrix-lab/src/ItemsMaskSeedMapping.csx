using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Scripting;

/// <summary>
/// role-matrix-items-mask start task (vnext#1261): seeds the two masked arrays in clear.
/// <code>
/// cards[]                     two elements, the second with a shorter history
///   holder                    unguarded
///   pan                       x-masking mask keepLast 4, allow: auditor
///   history[].ref             x-masking replace "***", no exemption
/// phones[]                    scalar items, x-masking mask keepFirst 2, no exemption
/// </code>
/// <para>
/// Seeded by a start task by design: the values are fixed and the same for every case, whoever starts it. The write guard
/// (a direct client merge of an array above a masked item path → 400) does not run on a start — there is no stored data
/// to overwrite — so this is not a workaround for it.
/// </para>
/// </summary>
public class ItemsMaskSeedMapping : ScriptBase, IMapping
{
    public Task<ScriptResponse> InputHandler(WorkflowTask task, ScriptContext context)
    {
        return Task.FromResult(new ScriptResponse());
    }

    public Task<ScriptResponse> OutputHandler(ScriptContext context)
    {
        dynamic result = new ExpandoObject();
        var target = (IDictionary<string, object>)result;

        target["cards"] = new List<object>
        {
            new Dictionary<string, object>
            {
                ["holder"] = "Ayşe Yılmaz",
                ["pan"] = "4111111111111111",
                ["history"] = new List<object>
                {
                    new Dictionary<string, object> { ["ref"] = "hist-ref-1a" },
                    new Dictionary<string, object> { ["ref"] = "hist-ref-1b" }
                }
            },
            new Dictionary<string, object>
            {
                ["holder"] = "Mehmet Kaya",
                ["pan"] = "5500000000000004",
                ["history"] = new List<object>
                {
                    new Dictionary<string, object> { ["ref"] = "hist-ref-2a" }
                }
            }
        };
        target["phones"] = new List<object> { "05321234567", "+905559876543" };

        LogInformation("ItemsMaskSeedMapping: cards and phones seeded");
        return Task.FromResult(new ScriptResponse { Data = result });
    }
}
