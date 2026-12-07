using System.Text.Json.Nodes;
using Camunda.Orchestration.Sdk.Generator;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Defect-class guard: a property schema that carries a primitive <c>type</c>
/// overlay next to <c>allOf: [$ref]</c> pointing at a composite (typeless
/// <c>oneOf</c>/<c>anyOf</c>) component must map to the referenced component,
/// not to the overlay primitive. <c>BatchOperationItemFilter.state</c>
/// (<c>type: string</c> + <c>allOf: [BatchOperationItemStateFilterProperty]</c>)
/// was emitted as <c>string?</c>, so advanced filters could not be expressed and
/// the conformance harness sent an empty body (issue 644).
/// </summary>
public class GeneratorTypedAllOfRefTests
{
    [Fact]
    public async Task BundledSpec_TypedPropertyWithAllOfRefToComposite_MapsToRef()
    {
        var text = File.ReadAllText(FindBundle());
        var raw = JsonNode.Parse(text)!["components"]!["schemas"]!.AsObject();
        using var stream = CSharpClientGenerator.PreserveTypelessNullable(text);
        var doc = (await OpenApiModelFactory.LoadAsync(stream, OpenApiConstants.Json, new OpenApiReaderSettings())).Document!;

        var wrong = new List<string>();
        var checkedCount = 0;
        foreach (var (name, schemaNode) in raw)
        {
            if (schemaNode?["properties"] is not JsonObject rawProps)
                continue;
            foreach (var (prop, propNode) in rawProps)
            {
                if (propNode?["type"] == null || propNode["allOf"] is not JsonArray allOf)
                    continue;
                foreach (var frag in allOf)
                {
                    var refId = frag?["$ref"]?.GetValue<string>().Split('/').Last();
                    if (refId == null || raw[refId] is not JsonObject target || target["type"] != null)
                        continue;
                    checkedCount++;
                    var mapped = CSharpClientGenerator.MapType(doc.Components!.Schemas![name].Properties![prop], doc);
                    var expected = CSharpClientGenerator.SanitizeTypeName(refId);
                    if (mapped != expected)
                        wrong.Add($"{name}.{prop}: {mapped} (expected {expected})");
                }
            }
        }

        Assert.True(checkedCount > 0, "expected at least one typed allOf-$ref-to-composite property in the bundled spec");
        Assert.True(wrong.Count == 0, "mapped to overlay type instead of $ref: " + string.Join(", ", wrong));
    }

    private static string FindBundle()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, "external-spec", "bundled", "rest-api.bundle.json");
            if (File.Exists(candidate))
                return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException("Could not locate external-spec/bundled/rest-api.bundle.json");
    }
}
