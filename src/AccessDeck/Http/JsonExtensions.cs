using System.Globalization;
using System.Text.Json.Nodes;

namespace AccessDeck.Http;

internal static class JsonExtensions
{
    /// <summary>Navigates a dotted path (e.g. "properties.expandedProperties.scope.id"); null when any segment is missing.</summary>
    public static JsonNode? At(this JsonNode? node, string path)
    {
        foreach (var segment in path.Split('.'))
        {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(segment, out node)) return null;
        }
        return node;
    }

    public static string? Str(this JsonNode? node, string path)
    {
        var v = node.At(path);
        if (v is not JsonValue value) return null;
        var s = value.TryGetValue<string>(out var str) ? str : value.ToJsonString();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static bool? Bool(this JsonNode? node, string path)
        => node.At(path) is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static int? Int(this JsonNode? node, string path)
    {
        if (node.At(path) is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return v.TryGetValue<string>(out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static DateTimeOffset? Date(this JsonNode? node, string path)
        => node.Str(path) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public static IEnumerable<JsonNode> Items(this JsonNode? node, string? path = null)
    {
        var target = path is null ? node : node.At(path);
        return target is JsonArray arr ? arr.Where(n => n is not null).Select(n => n!) : [];
    }

    public static IEnumerable<string> Strings(this JsonNode? node, string path)
        => node.Items(path).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null)!;
}
