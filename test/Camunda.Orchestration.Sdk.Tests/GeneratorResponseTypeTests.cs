using Camunda.Orchestration.Sdk.Generator;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Defect-class regression guard: every operation in the bundled spec that declares a
/// 2xx response body must resolve to a concrete C# response type. The generator used to
/// collapse unrecognised schema shapes (root-level arrays, text/xml scalars) to
/// <c>object</c>, producing <c>Task&lt;object&gt;</c> public methods.
/// </summary>
public class GeneratorResponseTypeTests
{
    [Fact]
    public void EveryOperationWithResponseBody_ResolvesToConcreteType()
    {
        var doc = LoadBundledSpec();
        var offenders = new List<string>();
        foreach (var (path, item) in doc.Paths)
        {
            foreach (var (verb, op) in item.Operations ?? new Dictionary<HttpMethod, OpenApiOperation>())
            {
                var hasBody = op.Responses?.Any(r => r.Key.StartsWith('2') && r.Value.Content is { Count: > 0 }) == true;
                if (!hasBody)
                    continue;
                string? type;
                try
                {
                    type = CSharpClientGenerator.GetResponseSchemaRef(doc, op);
                }
                catch (InvalidOperationException ex)
                {
                    offenders.Add($"{op.OperationId}: threw {ex.Message}");
                    continue;
                }
                if (type == null || type == "object")
                    offenders.Add($"{op.OperationId} ({verb} {path}) -> {type ?? "null"}");
            }
        }
        Assert.Empty(offenders);
    }

    [Fact]
    public void GeneratedClient_HasNoObjectReturningMethods()
    {
        var file = Path.Combine(FindRepoRoot(), "src", "Camunda.Orchestration.Sdk", "Generated", "CamundaClient.Generated.cs");
        var offenders = File.ReadAllLines(file).Where(l => l.Contains("Task<object>")).ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void ArrayOfRef_ResolvesToList()
    {
        var doc = LoadBundledSpec();
        var op = FindOp(doc, "getProcessInstanceCallHierarchy");
        Assert.Equal("List<ProcessInstanceCallHierarchyEntry>", CSharpClientGenerator.GetResponseSchemaRef(doc, op));
    }

    [Fact]
    public void XmlResponse_ResolvesToString()
    {
        var doc = LoadBundledSpec();
        var op = FindOp(doc, "getProcessDefinitionXML");
        Assert.Equal("string", CSharpClientGenerator.GetResponseSchemaRef(doc, op));
    }

    [Fact]
    public void UnrecognisedResponseShape_Throws()
    {
        var op = new OpenApiOperation
        {
            OperationId = "weird",
            Responses = new OpenApiResponses
            {
                ["200"] = new OpenApiResponse
                {
                    Content = new Dictionary<string, IOpenApiMediaType>
                    {
                        ["application/json"] = new OpenApiMediaType { Schema = new OpenApiSchema() },
                    },
                },
            },
        };
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(new OpenApiDocument(), op));
    }

    private static OpenApiOperation OpWith(string contentType, OpenApiSchema schema) => new()
    {
        OperationId = "shape",
        Responses = new OpenApiResponses
        {
            ["200"] = new OpenApiResponse
            {
                Content = new Dictionary<string, IOpenApiMediaType>
                {
                    [contentType] = new OpenApiMediaType { Schema = schema },
                },
            },
        },
    };

    private static OpenApiSchema InlineObject() => new()
    {
        Type = JsonSchemaType.Object,
        Properties = new Dictionary<string, IOpenApiSchema> { ["a"] = new OpenApiSchema { Type = JsonSchemaType.String } },
    };

    [Fact]
    public void ArrayOfInlineObjects_Throws() =>
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(new OpenApiDocument(),
            OpWith("application/json", new OpenApiSchema { Type = JsonSchemaType.Array, Items = InlineObject() })));

    [Fact]
    public void MapOfInlineObjects_Throws() =>
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(new OpenApiDocument(),
            OpWith("application/json", new OpenApiSchema { Type = JsonSchemaType.Object, AdditionalProperties = InlineObject() })));

    [Theory]
    [InlineData(JsonSchemaType.Array | JsonSchemaType.String)]
    [InlineData(JsonSchemaType.Object | JsonSchemaType.String)]
    public void MixedTypeUnion_IsNotNarrowedToContainer(JsonSchemaType type) =>
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(new OpenApiDocument(),
            OpWith("application/json", new OpenApiSchema { Type = type, Items = new OpenApiSchema { Type = JsonSchemaType.String } })));

    private static OpenApiDocument DocWithArrayComponent()
    {
        var doc = new OpenApiDocument { Components = new OpenApiComponents() };
        doc.Components.Schemas = new Dictionary<string, IOpenApiSchema>
        {
            ["Item"] = InlineObject(),
            ["ItemList"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchemaReference("Item", doc) },
        };
        return doc;
    }

    // Array components are never emitted as types (GenerateModels skips them), so no
    // response type may name one, whether referenced at the root or as array items.
    [Fact]
    public void RootRefToArrayComponent_ExpandsToList()
    {
        var doc = DocWithArrayComponent();
        Assert.Equal("List<Item>", CSharpClientGenerator.GetResponseSchemaRef(doc, OpWithRef(doc, "ItemList")));
    }

    [Fact]
    public void ArrayOfArrayComponent_ExpandsToNestedList()
    {
        var doc = DocWithArrayComponent();
        Assert.Equal("List<List<Item>>", CSharpClientGenerator.GetResponseSchemaRef(doc,
            OpWith("application/json", new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchemaReference("ItemList", doc) })));
    }

    [Fact]
    public void AllOfWrappedArrayComponent_ExpandsToList()
    {
        var doc = DocWithArrayComponent();
        Assert.Equal("List<Item>", CSharpClientGenerator.GetResponseSchemaRef(doc,
            OpWith("application/json", new OpenApiSchema { AllOf = [new OpenApiSchemaReference("ItemList", doc)] })));
    }

    private static OpenApiDocument DocWithInlineArrayComponent()
    {
        var doc = new OpenApiDocument { Components = new OpenApiComponents() };
        doc.Components.Schemas = new Dictionary<string, IOpenApiSchema>
        {
            ["InlineList"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = InlineObject() },
        };
        return doc;
    }

    // Array components whose items are inline objects would map to List<object>,
    // whatever reference form reaches them.
    [Fact]
    public void RootRefToInlineArrayComponent_Throws()
    {
        var doc = DocWithInlineArrayComponent();
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(doc, OpWithRef(doc, "InlineList")));
    }

    [Fact]
    public void ArrayOfInlineArrayComponent_Throws()
    {
        var doc = DocWithInlineArrayComponent();
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(doc,
            OpWith("application/json", new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchemaReference("InlineList", doc) })));
    }

    [Fact]
    public void AllOfWrappedInlineArrayComponent_Throws()
    {
        var doc = DocWithInlineArrayComponent();
        Assert.Throws<InvalidOperationException>(() => CSharpClientGenerator.GetResponseSchemaRef(doc,
            OpWith("application/json", new OpenApiSchema { AllOf = [new OpenApiSchemaReference("InlineList", doc)] })));
    }

    private static OpenApiOperation OpWithRef(OpenApiDocument doc, string id) => new()
    {
        OperationId = "shape",
        Responses = new OpenApiResponses
        {
            ["200"] = new OpenApiResponse
            {
                Content = new Dictionary<string, IOpenApiMediaType>
                {
                    ["application/json"] = new OpenApiMediaType { Schema = new OpenApiSchemaReference(id, doc) },
                },
            },
        },
    };

    private static OpenApiOperation FindOp(OpenApiDocument doc, string id) =>
        doc.Paths.SelectMany(p => p.Value.Operations ?? new Dictionary<HttpMethod, OpenApiOperation>())
            .Select(o => o.Value).First(o => o.OperationId == id);

    private static OpenApiDocument LoadBundledSpec()
    {
        var specPath = Path.Combine(FindRepoRoot(), "external-spec", "bundled", "rest-api.bundle.json");
        using var stream = File.OpenRead(specPath);
        var result = OpenApiModelFactory.LoadAsync(stream, OpenApiConstants.Json, new OpenApiReaderSettings()).GetAwaiter().GetResult();
        return result.Document!;
    }

    private static string FindRepoRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "Camunda.Orchestration.Sdk.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Cannot find repo root");
    }
}
