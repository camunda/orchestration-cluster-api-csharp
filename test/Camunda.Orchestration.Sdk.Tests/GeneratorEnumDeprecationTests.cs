using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Camunda.Orchestration.Sdk.Generator;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Defect-class guard: a member listed in <c>x-deprecated-enum-members</c> must carry
/// <c>[Obsolete]</c> in every generated enum, whichever way the enum is declared
/// (component schema, inline property, or inline property inherited through <c>allOf</c>).
/// Inline enums used to drop the marker, so callers got no compiler warning.
/// </summary>
public class GeneratorEnumDeprecationTests
{
    private static string Spec(string version) => $$"""
        {
          "openapi": "3.0.3",
          "info": { "title": "Test", "version": "1.0.0" },
          "servers": [ { "url": "http://localhost:8080/v2" } ],
          "paths": {
            "/things": {
              "get": {
                "operationId": "getThings",
                "responses": { "200": { "description": "ok",
                  "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Derived" } } } } }
              }
            }
          },
          "components": {
            "schemas": {
              "ComponentEnum": {{EnumSchema(version)}},
              "Base": {
                "type": "object",
                "properties": {
                  "component": { "$ref": "#/components/schemas/ComponentEnum" },
                  "kind": {{EnumSchema(version)}}
                }
              },
              "Derived": { "type": "object", "allOf": [ { "$ref": "#/components/schemas/Base" } ] }
            }
          }
        }
        """;

    private static string EnumSchema(string version) => new JsonObject
    {
        ["type"] = "string",
        ["enum"] = new JsonArray("KEPT", "OLD"),
        ["x-deprecated-enum-members"] = new JsonArray(
            new JsonObject { ["name"] = "OLD", ["deprecatedInVersion"] = version }),
    }.ToJsonString();

    private static string GenerateModels(string version)
    {
        var root = Directory.CreateTempSubdirectory("csharp-gen-enum-deprecation-").FullName;
        try
        {
            var specPath = Path.Combine(root, "spec.json");
            var metadataPath = Path.Combine(root, "metadata.json");
            var outputDir = Path.Combine(root, "out");
            Directory.CreateDirectory(outputDir);
            File.WriteAllText(specPath, Spec(version));
            File.WriteAllText(metadataPath, MinimalBundledSpec.MinimalMetadata);
            CSharpClientGenerator.Generate(specPath, metadataPath, outputDir);
            return File.ReadAllText(Path.Combine(outputDir, "Models.Generated.cs"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("ComponentEnum")]
    [InlineData("BaseKind")]
    [InlineData("DerivedKind")]
    public void Deprecated_member_is_obsolete_in_every_enum_shape(string enumName)
    {
        var body = Regex.Match(GenerateModels("8.11.0"), $@"public enum {enumName}\s*\{{(.*?)\n\}}", RegexOptions.Singleline);
        Assert.True(body.Success, $"enum {enumName} was not generated");

        Assert.Matches(@"\[Obsolete\(""Deprecated since 8\.11\.0""\)\]\s*\[JsonPropertyName\(""OLD""\)\]", body.Groups[1].Value);
        Assert.Single(Regex.Matches(body.Groups[1].Value, @"\[Obsolete"));
    }

    [Fact]
    public void Deprecation_version_is_escaped_in_the_attribute()
    {
        var source = GenerateModels("1\")] INJECTED");

        Assert.DoesNotContain("since 1\")] INJECTED", source, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Count(source, Regex.Escape("since 1\\\")] INJECTED")));
    }

    [Fact]
    public void Every_deprecated_enum_member_in_the_bundled_spec_is_obsolete_in_the_sdk()
    {
        var schemas = JsonNode.Parse(File.ReadAllText(BundledSpecPath()))!["components"]!["schemas"]!.AsObject();
        var sdk = typeof(CamundaClient).Assembly;
        var failures = new List<string>();
        var checkedMembers = 0;

        void Check(Type? type, string where, JsonObject schema)
        {
            if (schema["x-deprecated-enum-members"] is not JsonArray deprecated)
                return;
            var enumType = type == null ? null : Nullable.GetUnderlyingType(type) ?? type;
            if (enumType is not { IsEnum: true })
            {
                failures.Add($"{where}: no generated enum");
                return;
            }
            foreach (var entry in deprecated)
            {
                var wire = entry!["name"]!.GetValue<string>();
                var field = enumType.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .SingleOrDefault(f => f.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name == wire);
                var expected = $"Deprecated since {entry["deprecatedInVersion"]!.GetValue<string>()}";
                if (field?.GetCustomAttribute<ObsoleteAttribute>()?.Message != expected)
                    failures.Add($"{where}: {enumType.Name} member '{wire}' lacks [Obsolete(\"{expected}\")]");
                checkedMembers++;
            }
        }

        // Follows allOf, so inherited properties are checked on the derived type too.
        IEnumerable<(string Name, JsonObject Schema)> Properties(JsonObject schema)
        {
            if (schema["$ref"]?.GetValue<string>() is { } reference)
                schema = schemas[reference.Split('/')[^1]]!.AsObject();
            foreach (var (name, property) in schema["properties"] as JsonObject ?? [])
                yield return (name, property!.AsObject());
            foreach (var part in schema["allOf"] as JsonArray ?? [])
            {
                foreach (var property in Properties(part!.AsObject()))
                    yield return property;
            }
        }

        foreach (var (name, node) in schemas)
        {
            var schema = node!.AsObject();
            var type = sdk.GetType($"Camunda.Orchestration.Sdk.{CSharpClientGenerator.SanitizeTypeName(name)}");
            Check(type, name, schema);
            foreach (var (propName, property) in Properties(schema))
            {
                Check(type?.GetProperty(CSharpClientGenerator.ToPascalCase(propName))?.PropertyType,
                    $"{name}.{propName}", property);
            }
        }

        Assert.True(checkedMembers > 0, "the bundled spec declares no deprecated enum members");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string BundledSpecPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "external-spec", "bundled", "rest-api.bundle.json");
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException("rest-api.bundle.json not found above the test directory");
    }
}
