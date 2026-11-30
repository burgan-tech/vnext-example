using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Threading.Tasks;
using BBT.Workflow.Scripting;

/// <summary>
/// role-matrix-items, <c>append-document</c> transition mapping (vnext#1261): appends the request's <c>newDocument</c> to
/// the STORED <c>documents</c> array and returns the whole array.
/// <para>
/// A transition mapping reads <c>context.Instance.Data</c> unfiltered — every element still carries the fields the caller
/// cannot see (<c>addedBy</c>, <c>pages[].reviewer</c>) — so writing the full array back loses nothing, whoever drives it.
/// That is why the write guard (a direct client merge of an array above a hidden item path → 400) does not apply to a
/// mapped transition: the mapping's output, not the caller's body, is what gets written.
/// </para>
/// </summary>
public class ItemsAppendDocumentMapping : ScriptBase, ITransitionMapping
{
    public Task<dynamic> Handler(ScriptContext context)
    {
        // Statically typed on purpose: Data and Body are dynamic, and a dynamic call site here would buy nothing.
        object? data = context.Instance?.Data;
        object? body = context.Body;

        var documents = new List<object>();
        if (Get(data, "documents") is IEnumerable<object> stored)
        {
            foreach (var element in stored)
                documents.Add(element);
        }

        object? appended = Get(body, "newDocument");
        if (appended != null)
            documents.Add(appended);

        dynamic result = new ExpandoObject();
        var target = (IDictionary<string, object>)result;
        target["documents"] = documents;

        LogInformation($"ItemsAppendDocumentMapping: documents now {documents.Count} (appended={(appended != null)})");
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
