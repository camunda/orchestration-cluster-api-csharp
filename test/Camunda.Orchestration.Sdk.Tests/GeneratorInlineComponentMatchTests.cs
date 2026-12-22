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

    [Fact]
    public void Inline_object_does_not_bind_when_property_nullability_differs()
    {
        var components = $"\"A\": {Sort("\"p\", \"q\"", "\"type\": \"integer\"")}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", "\"type\": \"integer\", \"nullable\": true")));
    }

    [Fact]
    public void Inline_object_does_not_bind_when_dictionary_value_types_differ()
    {
        var components = $"\"A\": {Sort("\"p\", \"q\"", "\"type\": \"object\", \"additionalProperties\": { \"type\": \"integer\" }")}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", "\"type\": \"object\", \"additionalProperties\": { \"type\": \"string\" }")));
    }

    private static string Nest(string leafType, int levels)
    {
        var s = $"{{ \"type\": \"{leafType}\" }}";
        for (var i = 0; i < levels; i++)
            s = $"{{ \"type\": \"object\", \"properties\": {{ \"n\": {s} }} }}";
        return s;
    }

    [Fact]
    public void Inline_object_does_not_bind_when_difference_is_beyond_depth_limit()
    {
        var components = $"\"A\": {Sort("\"p\", \"q\"", Nest("integer", 20)[1..^1])}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", Nest("string", 20)[1..^1])));
    }

    [Fact]
    public void Inline_object_does_not_bind_when_string_constraints_differ()
    {
        foreach (var (ca, cb) in new[]
        {
            ("\"pattern\": \"^[0-9]+$\"", "\"pattern\": \"^[A-Z]+$\""),
            ("\"minLength\": 1", "\"minLength\": 2"),
            ("\"maxLength\": 5", "\"maxLength\": 6"),
        })
        {
            var components = $"\"A\": {Sort("\"p\", \"q\"", "\"type\": \"string\", " + ca)}";
            Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", "\"type\": \"string\", " + cb)));
        }
    }

    [Fact]
    public void Inline_object_does_not_bind_when_referenced_types_differ()
    {
        var components = "\"Digits\": { \"type\": \"string\", \"pattern\": \"^[0-9]+$\" }, "
            + "\"Letters\": { \"type\": \"string\", \"pattern\": \"^[A-Z]+$\" }, "
            + $"\"A\": {Sort("\"p\", \"q\"", "\"$ref\": \"#/components/schemas/Digits\"")}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", "\"$ref\": \"#/components/schemas/Letters\"")));
    }

    [Fact]
    public void Inline_object_does_not_bind_when_clearable_marker_differs()
    {
        var components = $"\"A\": {Sort("\"p\", \"q\"", "\"type\": \"string\", \"format\": \"date-time\"")}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", "\"type\": \"string\", \"format\": \"date-time\", \"x-clearable\": true")));
    }

    [Fact]
    public void Inline_object_does_not_bind_when_discriminator_mapping_differs()
    {
        const string branches = "\"X\": { \"type\": \"object\", \"properties\": { \"kind\": { \"type\": \"string\" } } }, "
            + "\"Y\": { \"type\": \"object\", \"properties\": { \"kind\": { \"type\": \"string\" }, \"y\": { \"type\": \"string\" } } }";
        static string Union(string mx, string my) =>
            "\"oneOf\": [ { \"$ref\": \"#/components/schemas/X\" }, { \"$ref\": \"#/components/schemas/Y\" } ], "
            + $"\"discriminator\": {{ \"propertyName\": \"kind\", \"mapping\": {{ \"{mx}\": \"#/components/schemas/X\", \"{my}\": \"#/components/schemas/Y\" }} }}";
        var components = branches + $", \"A\": {Sort("\"p\", \"q\"", Union("x", "y"))}";
        Assert.NotEqual("A", GenerateSortType(components, Sort("\"p\", \"q\"", Union("ex", "why"))));
    }
}
