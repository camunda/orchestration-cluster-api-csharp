using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Camunda.Orchestration.Sdk.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Generator-level guard for discriminator mappings that send several values to one
/// schema. A synthetic spec, with braces and quotes in the discriminator property and
/// values, is generated, compiled and exercised: every value must read back as an
/// instance of the mapped schema's class and write the same value. <c>ThingA</c>
/// also has an inline enum property whose generated type, <c>ThingAAgainEvent</c>,
/// takes the name the <c>a-again</c> subclass would otherwise get.
/// </summary>
public class GeneratorMultiValueDiscriminatorTests
{
    private const string DiscriminatorProperty = "kind{x}\"";

    private static readonly string[] s_values = ["a", "b", "a-again", "other{y}"];

    private const string Spec = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Test", "version": "1.0.0" },
          "paths": {
            "/thing": {
              "get": {
                "operationId": "getThing",
                "responses": {
                  "200": {
                    "description": "ok",
                    "content": { "application/json": { "schema": { "$ref": "#/components/schemas/ThingEvent" } } }
                  }
                }
              }
            }
          },
          "components": {
            "schemas": {
              "ThingA": {
                "type": "object",
                "required": ["kind{x}\""],
                "properties": {
                  "kind{x}\"": { "type": "string" },
                  "name": { "type": "string" },
                  "againEvent": { "type": "string", "enum": ["ON", "OFF"] }
                }
              },
              "ThingB": {
                "type": "object",
                "required": ["kind{x}\""],
                "properties": { "kind{x}\"": { "type": "string" }, "size": { "type": "integer" } }
              },
              "ThingEvent": {
                "discriminator": {
                  "propertyName": "kind{x}\"",
                  "mapping": {
                    "a": "#/components/schemas/ThingA",
                    "b": "#/components/schemas/ThingB",
                    "a-again": "#/components/schemas/ThingA",
                    "other{y}": "#/components/schemas/ThingA"
                  }
                },
                "oneOf": [
                  { "$ref": "#/components/schemas/ThingA" },
                  { "$ref": "#/components/schemas/ThingB" }
                ]
              }
            }
          }
        }
        """;

    [Fact]
    public void Every_mapped_value_round_trips_through_the_generated_union()
    {
        var assembly = CompileGeneratedModels();
        var baseType = assembly.GetType("Camunda.Orchestration.Sdk.ThingEvent")!;
        var thingA = assembly.GetType("Camunda.Orchestration.Sdk.ThingA")!;
        var thingB = assembly.GetType("Camunda.Orchestration.Sdk.ThingB")!;
        Assert.False(thingA.IsSealed, "ThingA has subclasses for its extra values, so it cannot be sealed.");
        Assert.True(thingB.IsSealed);

        var runtimeTypes = new HashSet<Type>();
        foreach (var value in s_values)
        {
            var json = new JsonObject { [DiscriminatorProperty] = value }.ToJsonString();
            var read = JsonSerializer.Deserialize(json, baseType)!;
            Assert.IsAssignableFrom(value == "b" ? thingB : thingA, read);
            runtimeTypes.Add(read.GetType());

            var written = JsonNode.Parse(JsonSerializer.Serialize(read, baseType))!;
            Assert.Equal(value, written[DiscriminatorProperty]?.GetValue<string>());
        }
        Assert.Equal(s_values.Length, runtimeTypes.Count);
        Assert.True(assembly.GetType("Camunda.Orchestration.Sdk.ThingAAgainEvent")!.IsEnum);
        Assert.Equal(thingA, assembly.GetType("Camunda.Orchestration.Sdk.ThingAAAgain")!.BaseType);
    }

    private static Assembly CompileGeneratedModels()
    {
        var root = Path.Combine(Path.GetTempPath(), "csharp-gen-multidisc-" + Guid.NewGuid().ToString("N"));
        var outputDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outputDir);
        try
        {
            var specPath = Path.Combine(root, "spec.json");
            var metadataPath = Path.Combine(root, "metadata.json");
            File.WriteAllText(specPath, Spec);
            File.WriteAllText(metadataPath, MinimalBundledSpec.MinimalMetadata);
            CSharpClientGenerator.Generate(specPath, metadataPath, outputDir);
            var models = File.ReadAllText(Path.Combine(outputDir, "Models.Generated.cs"));

            const string implicitUsings = """
                using System;
                using System.Collections.Generic;
                using System.Linq;

                """;
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create(
                "MultiValueDiscriminatorModels",
                [CSharpSyntaxTree.ParseText(implicitUsings + models)],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using var stream = new MemoryStream();
            var result = compilation.Emit(stream);
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => $"{d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
            Assert.True(result.Success, "Generated models failed to compile: " + string.Join("; ", errors));
            return Assembly.Load(stream.ToArray());
        }
        finally
        {
            try
            { Directory.Delete(root, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }
}
