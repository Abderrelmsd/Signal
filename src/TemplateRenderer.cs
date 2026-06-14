using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Signal;

/// <summary>Minimal, dependency-free renderer: <c>{{a.b.c}}</c> lookups, HTML-encoding for HTML templates, <c>{{{raw}}}</c> for trusted markup. Missing values throw (silently sending "Hello ," is worse). Swap for Kiln later via <see cref="ITemplateRenderer"/>.</summary>
public sealed partial class SimpleTemplateRenderer : ITemplateRenderer
{
    public string Render(string template, JsonObject? data, bool html)
        => Placeholder().Replace(template, m =>
        {
            var raw = m.Groups[1].Success;
            var path = (raw ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            var value = Lookup(data, path) ?? throw new MissingTemplateVariableException(path);
            return html && !raw ? WebUtility.HtmlEncode(value) : value;
        });

    private static string? Lookup(JsonObject? data, string path)
    {
        JsonNode? cur = data;
        foreach (var part in path.Split('.'))
        {
            if (cur is JsonObject o && o.TryGetPropertyValue(part, out var next)) cur = next;
            else if (cur is JsonArray a && int.TryParse(part, out var i) && i >= 0 && i < a.Count) cur = a[i];
            else return null;
        }
        return cur switch { null => null, JsonValue v => v.ToString(), _ => cur.ToJsonString() };
    }

    [GeneratedRegex(@"\{\{\{\s*([^}]+?)\s*\}\}\}|\{\{\s*([^}]+?)\s*\}\}")]
    private static partial Regex Placeholder();
}
