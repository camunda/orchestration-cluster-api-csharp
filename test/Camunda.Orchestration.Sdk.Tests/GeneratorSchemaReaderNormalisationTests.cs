using System.Text.Json.Nodes;
using Camunda.Orchestration.Sdk.Generator;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Defect-class guard: Microsoft.OpenApi reader normalisations must not change
/// the types the generator emits. Since 3.11 the reader (a) drops
/// <c>nullable: true</c> on schemas without a <c>type</c> (e.g.
/// <c>nullable</c> + <c>allOf: [$ref]</c>), which turned nullable cursor
/// properties into non-nullable ones, and (b) folds a primitive-only
/// <c>oneOf</c>/<c>anyOf</c> into a multi-flag <c>Type</c>, which narrowed
/// <c>oneOf: [string, number]</c> to <c>string</c>. Both are checked against
/// every schema in the bundled spec, not only the cases that first broke.
/// </summary>
public class GeneratorSchemaReaderNormalisationTests
{
    private const string MiniSpec = """
    {
      "openapi": "3.0.3",
      "info": { "title": "t", "version": "1" },
      "paths": {},
      "components": { "schemas": {
        "Cursor": { "type": "string" },
        "Page": { "type": "object", "properties": {
          "viaAllOf": { "nullable": true, "allOf": [ { "$ref": "#/components/schemas/Cursor" } ] },
          "typed": { "nullable": true, "type": "string" },
          "plain": { "allOf": [ { "$ref": "#/components/schemas/Cursor" } ] },
          "union": { "oneOf": [ { "type": "string" }, { "type": "number" } ] },
          "anyUnion": { "anyOf": [ { "type": "string" }, { "type": "integer" } ] },
          "bag": { "type": "object", "additionalProperties": { "oneOf": [ { "type": "string" }, { "type": "number" } ] } }
        } }
      } }
    }
    """;

    private static async Task<IDictionary<string, IOpenApiSchema>> LoadPage()
    {
        using var stream = CSharpClientGenerator.PreserveTypelessNullable(MiniSpec);
        var doc = (await OpenApiModelFactory.LoadAsync(stream, OpenApiConstants.Json, new OpenApiReaderSettings())).Document!;
        return doc.Components!.Schemas!["Page"].Properties!;
    }

    [Fact]
    public async Task TypelessNullable_IsPreserved()
    {
        var props = await LoadPage();
        Assert.True(CSharpClientGenerator.IsNullable(props["viaAllOf"]));
        Assert.True(CSharpClientGenerator.IsNullable(props["typed"]));
        Assert.False(CSharpClientGenerator.IsNullable(props["plain"]));
    }

    [Theory]
    [InlineData("union")]
    [InlineData("anyUnion")]
    public async Task PrimitiveUnion_IsNotNarrowedToOneBranch(string prop)
    {
        var schema = (await LoadPage())[prop];
        Assert.Null(CSharpClientGenerator.SchemaTypeName(schema));
        Assert.Equal("object", CSharpClientGenerator.MapType(schema));
    }

    [Fact]
    public async Task PrimitiveUnion_AdditionalProperties_MapsToObjectValues()
    {
        Assert.Equal("Dictionary<string, object>", CSharpClientGenerator.MapType((await LoadPage())["bag"]));
    }

    [Fact]
    public async Task BundledSpec_EveryNullableProperty_IsNullableAfterLoad()
    {
        var text = File.ReadAllText(FindBundle());
        var raw = JsonNode.Parse(text)!["components"]!["schemas"]!.AsObject();
        using var stream = CSharpClientGenerator.PreserveTypelessNullable(text);
        var doc = (await OpenApiModelFactory.LoadAsync(stream, OpenApiConstants.Json, new OpenApiReaderSettings())).Document!;

        var missing = new List<string>();
        var checkedCount = 0;
        foreach (var (name, schemaNode) in raw)
        {
            if (schemaNode?["properties"] is not JsonObject rawProps)
                continue;
            var loaded = doc.Components!.Schemas![name].Properties;
            foreach (var (prop, propNode) in rawProps)
            {
                if (propNode?["nullable"]?.GetValue<bool>() != true)
                    continue;
                checkedCount++;
                if (loaded == null || !loaded.TryGetValue(prop, out var s) || !CSharpClientGenerator.IsNullable(s))
                    missing.Add($"{name}.{prop}");
            }
        }

        Assert.True(checkedCount > 0, "expected nullable properties in the bundled spec");
        Assert.True(missing.Count == 0, "nullable lost after load: " + string.Join(", ", missing));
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
