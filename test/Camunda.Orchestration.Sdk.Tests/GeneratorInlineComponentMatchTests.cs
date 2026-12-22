using System.Text.RegularExpressions;
using Camunda.Orchestration.Sdk.Generator;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Defect-class regression guard for issue #257: when an inline object schema
/// is mapped to a named component, the match must be structural (property
/// types, enum values, format, required set) and unambiguous. Matching by
/// property-name set alone silently binds to the first doc-order component
/// that shares the names, even when its enums/types differ.
/// </summary>
public class GeneratorInlineComponentMatchTests
{
    private static string Spec(string components, string inlineSort) => $$"""
        {
          "openapi": "3.0.3",
          "info": { "title": "Test", "version": "1.0.0" },
          "paths": {
            "/things/search": {
              "post": {
                "operationId": "searchThings",
                "requestBody": {
                  "required": true,
                  "content": {
                    "application/json": {
                      "schema": {
                        "type": "object",
                        "properties": { "sort": {{inlineSort}} }
                      }
                    }
                  }
                },
                "responses": { "204": { "description": "done" } }
              }
            }
          },
          "components": { "schemas": { {{components}} } }
        }
        """;

    private static string Sort(string fieldEnum, string orderType = "\"type\": \"string\", \"enum\": [\"ASC\", \"DESC\"]") =>
        $$"""{ "type": "object", "properties": { "field": { "type": "string", "enum": [{{fieldEnum}}] }, "order": { {{orderType}} } } }""";

    private static string GenerateSortType(string components, string inlineSort)
    {
        var root = Path.Combine(Path.GetTempPath(), "csharp-gen-match-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var spec = Path.Combine(root, "spec.json");
            var meta = Path.Combine(root, "metadata.json");
            File.WriteAllText(spec, Spec(components, inlineSort));
            File.WriteAllText(meta, MinimalBundledSpec.MinimalMetadata);
            CSharpClientGenerator.Generate(spec, meta, outDir);
            var all = string.Join("\n", Directory.GetFiles(outDir, "*.cs").Select(File.ReadAllText));
            var m = Regex.Match(all, @"public\s+(\S+?)\??\s+Sort\s*\{");
            Assert.True(m.Success, "Expected a generated Sort property.");
            return m.Groups[1].Value;
        }
        finally
        {
            try
            { Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void Inline_object_binds_to_structurally_matching_component_not_first_name_match()
    {
        var components = $"\"A\": {Sort("\"x\", \"y\"")}, \"B\": {Sort("\"p\", \"q\"")}";
        Assert.Equal("B", GenerateSortType(components, Sort("\"p\", \"q\"")));
    }

    [Fact]
    public void Inline_object_does_not_bind_when_property_types_differ()
    {
        var components = $"\"A\": {Sort("\"p\", \"q\"", "\"type\": \"integer\"")}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"")));
    }

    [Fact]
    public void Inline_object_does_not_bind_when_match_is_ambiguous()
    {
        var components = $"\"A\": {Sort("\"p\", \"q\"")}, \"B\": {Sort("\"p\", \"q\"")}";
        var type = GenerateSortType(components, Sort("\"p\", \"q\""));
        Assert.NotEqual("A", type);
        Assert.NotEqual("B", type);
    }
}
