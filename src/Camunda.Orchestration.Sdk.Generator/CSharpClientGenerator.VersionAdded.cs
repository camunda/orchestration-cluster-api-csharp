using System.Text.Json.Nodes;

namespace Camunda.Orchestration.Sdk.Generator;

/// <summary>
/// Response properties an older server may omit.
///
/// <para>A schema lists the properties added after it first shipped in
/// <c>x-properties-added-in-version</c> (<c>addedInVersionOverride</c> wins over
/// <c>addedInVersion</c>). An operation's <c>x-added-in-version</c> is the oldest server
/// that has it. A server of that version answers without every property added later, so a
/// property added after the oldest operation whose success response reaches the schema
/// may be absent from a response the SDK has to read.</para>
///
/// <para>The generator emits such a property as nullable even when the schema marks it
/// required: otherwise System.Text.Json leaves a value-type property (enum, bool, number,
/// key struct) at its default, and the caller sees a value the server never sent
/// (camunda/orchestration-cluster-api-csharp#786). <c>null</c> means "the server did not
/// send it". Reference-type properties are already left <c>null</c> when absent; they
/// become nullable in their declared type too, so the compiler tells the caller.</para>
/// </summary>
internal static partial class CSharpClientGenerator
{
    /// <summary>(component schema name, JSON property name) pairs an older server may omit.</summary>
    internal static HashSet<(string Schema, string Property)> VersionOptionalProperties { get; private set; } = [];

    internal static bool IsVersionOptional(string schemaName, string propName) =>
        VersionOptionalProperties.Contains((schemaName, propName));

    /// <summary>Computes <see cref="VersionOptionalProperties"/> from the raw bundled spec.</summary>
    internal static HashSet<(string Schema, string Property)> ComputeVersionOptionalProperties(string specJson)
    {
        var result = new HashSet<(string, string)>();
        if (JsonNode.Parse(specJson) is not JsonObject root)
            return result;
        var schemas = root["components"]?["schemas"] as JsonObject;
        if (schemas == null)
            return result;

        // Oldest operation version whose success response reaches each component schema.
        var oldest = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (_, pathItem) in root["paths"] as JsonObject ?? [])
        {
            if (pathItem is not JsonObject ops)
                continue;
            foreach (var (_, opNode) in ops)
            {
                if (opNode is not JsonObject op || op["responses"] is not JsonObject responses)
                    continue;
                var opVersion = StringOf(op["x-added-in-version"]);
                if (opVersion == null)
                    continue;
                foreach (var (status, response) in responses)
                {
                    if (!status.StartsWith('2'))
                        continue;
                    foreach (var (_, media) in response?["content"] as JsonObject ?? [])
                        Reach(media?["schema"], opVersion, schemas, oldest, 0);
                }
            }
        }

        foreach (var (name, since) in oldest)
        {
            foreach (var (prop, added) in VersionAddedOf(name, schemas, new HashSet<string>(StringComparer.Ordinal)))
            {
                if (CompareVersions(added, since) > 0)
                    result.Add((name, prop));
            }
        }
        return result;
    }

    private static void Reach(JsonNode? node, string version, JsonObject schemas, Dictionary<string, string> oldest, int depth)
    {
        if (node is not JsonObject s || depth > 64)
            return;
        if (StringOf(s["$ref"]) is { } r)
        {
            const string prefix = "#/components/schemas/";
            if (!r.StartsWith(prefix, StringComparison.Ordinal))
                return;
            var name = r[prefix.Length..];
            if (oldest.TryGetValue(name, out var seen) && CompareVersions(seen, version) <= 0)
                return;
            oldest[name] = version;
            Reach(schemas[name], version, schemas, oldest, depth + 1);
            return;
        }
        foreach (var key in new[] { "allOf", "oneOf", "anyOf" })
            foreach (var sub in s[key] as JsonArray ?? [])
                Reach(sub, version, schemas, oldest, depth + 1);
        Reach(s["items"], version, schemas, oldest, depth + 1);
        Reach(s["additionalProperties"], version, schemas, oldest, depth + 1);
        foreach (var (_, prop) in s["properties"] as JsonObject ?? [])
            Reach(prop, version, schemas, oldest, depth + 1);
    }

    /// <summary>Added versions of a schema's properties, including those of its <c>allOf</c> members
    /// (both <c>$ref</c> and inline members, at any depth).</summary>
    private static Dictionary<string, string> VersionAddedOf(string name, JsonObject schemas, HashSet<string> visited)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!visited.Add(name) || schemas[name] is not JsonObject s)
            return map;
        CollectVersionAdded(s, schemas, visited, map, 0);
        return map;
    }

    private static void CollectVersionAdded(JsonObject s, JsonObject schemas, HashSet<string> visited, Dictionary<string, string> map, int depth)
    {
        if (depth > 64)
            return;
        const string prefix = "#/components/schemas/";
        foreach (var sub in s["allOf"] as JsonArray ?? [])
        {
            if (sub is not JsonObject member)
                continue;
            if (StringOf(member["$ref"]) is { } r)
            {
                if (r.StartsWith(prefix, StringComparison.Ordinal))
                    foreach (var (k, v) in VersionAddedOf(r[prefix.Length..], schemas, visited))
                        map.TryAdd(k, v);
            }
            else
            {
                var inner = new Dictionary<string, string>(StringComparer.Ordinal);
                CollectVersionAdded(member, schemas, visited, inner, depth + 1);
                foreach (var (k, v) in inner)
                    map.TryAdd(k, v);
            }
        }
        foreach (var entry in s["x-properties-added-in-version"] as JsonArray ?? [])
        {
            var prop = StringOf(entry?["propertyName"]);
            var version = StringOf(entry?["addedInVersionOverride"]) ?? StringOf(entry?["addedInVersion"]);
            if (prop != null && version != null)
                map[prop] = version;
        }
    }

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var str) ? str : null;

    /// <summary>Compares dotted numeric versions (<c>8.10</c> &gt; <c>8.9</c>).</summary>
    internal static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length && int.TryParse(pa[i], out var xi) ? xi : 0;
            var y = i < pb.Length && int.TryParse(pb[i], out var yi) ? yi : 0;
            if (x != y)
                return x.CompareTo(y);
        }
        return 0;
    }
}
