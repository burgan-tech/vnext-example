using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// role-matrix-items-encrypt, <c>drop-first</c> transition mapping (vnext#1261): removes the first element of the STORED
/// <c>ids</c> array and returns the rest.
/// <para>
/// <c>context.Instance.Data</c> is the stored form: every <c>ids[i].ssn</c> is that element's own
/// <c>ENCRYPTED:AES256:</c> token and every <c>ids[i].ref</c> its <c>HASHED:SHA256:</c> digest. The returned array carries
/// them one position earlier. The write funnel accepts a stored token or digest from a mapping under the same rule key
/// (<c>ids.ssn</c> / <c>ids.ref</c>) at another position — tokens are bound to <c>ids[].ssn</c>, not to an index — so the
/// shifted tokens still open for the exempt reader.
/// </para>
/// </summary>
public class ItemsDropFirstIdMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
    {
        // Statically typed on purpose: Data is dynamic, and a dynamic call site here would buy nothing.
        object? data = context.Instance?.Data;

        var rest = new List<object>();
        var dropped = false;
        if (Get(data, "ids") is IEnumerable<object> stored)
        {
            foreach (var element in stored)
            {
                if (!dropped)
                {
                    dropped = true;
                    continue;
                }

                rest.Add(element);
            }
        }

        dynamic result = new ExpandoObject();
        var target = (IDictionary<string, object>)result;
        target["ids"] = rest;

        LogInformation($"ItemsDropFirstIdMapping: ids now {rest.Count} (dropped={dropped})");
        return Task.FromResult<dynamic>(result);
    }

    private static object? Get(object? node, string name)
    {
        if (node is IDictionary<string, object> dict)
            foreach (var kv in dict)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }
}
