using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Camunda.Orchestration.Sdk.Generator;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Defect-class guard (issue 786): a response property listed in
/// <c>x-properties-added-in-version</c> with a version later than the oldest operation
/// returning its schema is absent from an older server's response. The SDK must let the
/// caller see that it is missing, not fill in a default (<c>false</c>, the first enum
/// member, an empty key). Every such property must therefore be nullable in the
/// generated model, and read as <c>null</c> when absent.
/// </summary>
public class VersionAddedPropertyTests
{
    private static readonly HashSet<(string Schema, string Property)> s_optional =
        CSharpClientGenerator.ComputeVersionOptionalProperties(File.ReadAllText(FindBundle()));

    [Fact]
    public void EveryVersionAddedResponseProperty_IsNullable()
    {
        var asm = typeof(CamundaClient).Assembly;
        var ctx = new NullabilityInfoContext();
        var wrong = new List<string>();
        var found = new HashSet<string>();

        foreach (var (schema, prop) in s_optional)
        {
            var type = asm.GetType("Camunda.Orchestration.Sdk." + CSharpClientGenerator.SanitizeTypeName(schema));
            var pi = type?.GetProperties().FirstOrDefault(p =>
                p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name == prop);
            if (pi == null)
                continue;
            found.Add($"{schema}.{prop}");
            if (ctx.Create(pi).ReadState != NullabilityState.Nullable)
                wrong.Add($"{schema}.{prop} ({pi.PropertyType.Name})");
        }

        Assert.Contains("CamundaUserResult.isAnonymous", found);
        Assert.Contains("ClusterVariableResultBase.kind", found);
        Assert.Empty(wrong);
    }

    [Fact]
    public void AbsentVersionAddedProperties_DeserializeAsNull()
    {
        var user = JsonSerializer.Deserialize<CamundaUserResult>("{}")!;
        Assert.Null(user.IsAnonymous);

        var variable = JsonSerializer.Deserialize<ClusterVariableResult>("{}")!;
        Assert.Null(variable.Kind);
    }

    [Theory]
    [InlineData("""{"allOf":[{"type":"object","properties":{"flag":{"type":"boolean"}},"x-properties-added-in-version":[{"propertyName":"flag","addedInVersion":"8.9"}]}]}""")]
    [InlineData("""{"allOf":[{"allOf":[{"type":"object","x-properties-added-in-version":[{"propertyName":"flag","addedInVersion":"8.9"}]}]}]}""")]
    [InlineData("""{"allOf":[{"$ref":"#/components/schemas/Base"}]}""")]
    [InlineData("""{"x-properties-added-in-version":[{"propertyName":"flag","addedInVersion":"8.9"}]}""")]
    public void VersionMetadata_IsCollectedFromEveryAllOfMemberForm(string resultSchema)
    {
        var spec =
            """{"paths":{"/x":{"get":{"x-added-in-version":"8.8","responses":{"200":{"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Result"}}}}}}}},"components":{"schemas":{"Base":{"type":"object","x-properties-added-in-version":[{"propertyName":"flag","addedInVersion":"8.9"}]},"Result":"""
            + resultSchema + "}}}";
        Assert.Contains(("Result", "flag"), CSharpClientGenerator.ComputeVersionOptionalProperties(spec));
    }

    [Fact]
    public void PropertiesAsOldAsTheirOperation_AreNotVersionOptional()
    {
        // createProcessInstance (8.6) gained processName in 8.11; processInstanceKey shipped with it.
        Assert.Contains(("CreateProcessInstanceResult", "processName"), s_optional);
        Assert.DoesNotContain(("CreateProcessInstanceResult", "processInstanceKey"), s_optional);
    }

    [Theory]
    [InlineData("8.10", "8.9", 1)]
    [InlineData("8.9", "8.10", -1)]
    [InlineData("8.8", "8.8", 0)]
    public void CompareVersions_IsNumeric(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(CSharpClientGenerator.CompareVersions(a, b)));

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
