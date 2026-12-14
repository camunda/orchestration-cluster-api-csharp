using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Camunda.Orchestration.Sdk.Tests.Internals;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Every value of every <c>discriminator.mapping</c> in the bundled spec must
/// deserialize through the union's base type to the schema it maps to, and
/// serializing the result must emit the same value again.
/// </summary>
/// <remarks>
/// A mapping may send several values to one schema (for example
/// <c>ClusterRestoreOperation</c>, where <c>UpdateIncarnationNumberOperation</c>,
/// <c>SchemaInitializationOperation</c> and <c>UpdateRoutingState</c> all map to
/// <c>ClusterRestoreBrokerOperation</c>). <c>[JsonDerivedType]</c> registers a type
/// under one value only, so the remaining values failed to deserialize, and a
/// round-trip rewrote them to the first one. Driving the cases from the spec
/// covers values added upstream later.
/// </remarks>
public class DiscriminatorMappingRoundTripTests
{
    private static readonly JsonSerializerOptions s_options = SdkJsonOptions.Create();
    private static readonly JsonSerializerOptions s_strictOptions = CreateStrictOptions();
    private static readonly string[] s_brokerIds = ["0", "1", "2"];
    private static readonly string[] s_operationValues =
        ["UpdateIncarnationNumberOperation", "SchemaInitializationOperation", "UpdateRoutingState", "PartitionRestoreOperation"];
    private static readonly long[] s_backupIds = [7];

    public static IEnumerable<object[]> MappingEntries()
    {
        var schemas = LoadBundledSpec()["components"]!["schemas"]!.AsObject();
        foreach (var (name, schema) in schemas)
        {
            if (schema?["oneOf"] is not JsonArray || schema["discriminator"] is not JsonObject disc)
                continue;
            if (disc["mapping"] is not JsonObject mapping)
                continue;
            var propertyName = disc["propertyName"]!.GetValue<string>();
            foreach (var (value, target) in mapping)
            {
                var targetSchema = target!.GetValue<string>().Split('/')[^1];
                yield return new object[] { name, propertyName, value, targetSchema };
            }
        }
    }

    /// <summary>One case per mapped schema, with the first value the mapping lists for it.</summary>
    public static IEnumerable<object[]> FirstValuePerSchema() =>
        MappingEntries().DistinctBy(e => ((string)e[0], (string)e[3]));

    [Fact]
    public void Spec_DeclaresDiscriminatorMappings()
    {
        Assert.NotEmpty(MappingEntries());
    }

    [Theory]
    [MemberData(nameof(MappingEntries))]
    public void EveryMappedValue_DeserializesToItsSchema_AndRoundTripsUnchanged(
        string unionSchema, string propertyName, string value, string targetSchema)
    {
        var baseType = ResolveModelType(unionSchema);
        var targetType = ResolveModelType(targetSchema);
        var json = $"{{\"{propertyName}\":\"{value}\"}}";

        object? read;
        try
        {
            read = JsonSerializer.Deserialize(json, baseType, s_options);
        }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException(
                $"Deserializing {json} as {baseType.Name} threw {ex.GetType().Name}: {ex.Message}");
        }

        Assert.IsType(targetType, read);

        var written = JsonNode.Parse(JsonSerializer.Serialize(read, baseType, s_options))!;
        Assert.Equal(value, written[propertyName]?.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(MappingEntries))]
    public void EveryMappedValue_Deserializes_WhenUnmappedMembersAreDisallowed(
        string unionSchema, string propertyName, string value, string targetSchema)
    {
        var json = $"{{\"{propertyName}\":\"{value}\"}}";

        var read = JsonSerializer.Deserialize(json, ResolveModelType(unionSchema), s_strictOptions);

        Assert.IsType(ResolveModelType(targetSchema), read);
    }

    [Theory]
    [MemberData(nameof(FirstValuePerSchema))]
    public void ConstructedVariant_SerializesFirstMappedValue(
        string unionSchema, string propertyName, string value, string targetSchema)
    {
        var instance = Activator.CreateInstance(ResolveModelType(targetSchema))!;

        var written = JsonNode.Parse(JsonSerializer.Serialize(instance, ResolveModelType(unionSchema), s_options))!;

        Assert.Equal(value, written[propertyName]?.GetValue<string>());
    }

    [Theory]
    [InlineData("PartitionRestoreOperation")]
    [InlineData("NotAnOperation")]
    public void BrokerOperation_WithDiscriminatorNotMappedToIt_FailsToSerialize(string operation)
    {
        ClusterRestoreOperation instance = new ClusterRestoreBrokerOperation { BrokerId = "0", Operation = operation };

        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(instance, s_options));
    }

    [Fact]
    public void ClusterRestoreResponse_WithEveryBrokerOperation_RoundTrips()
    {
        const string json = """
            {
              "changeId": "1",
              "plannedChanges": [
                {
                  "physicalTenantId": null,
                  "operations": [
                    { "operation": "UpdateIncarnationNumberOperation", "brokerId": "0" },
                    { "operation": "SchemaInitializationOperation", "brokerId": "1" },
                    { "operation": "UpdateRoutingState", "brokerId": "2" },
                    { "operation": "PartitionRestoreOperation", "brokerId": "0", "partitionId": 3, "backupIds": [7] }
                  ]
                }
              ]
            }
            """;

        var response = JsonSerializer.Deserialize<ClusterRestoreResponse>(json, s_options)!;
        var operations = response.PlannedChanges.Single().Operations;

        Assert.Equal(s_brokerIds,
            operations.OfType<ClusterRestoreBrokerOperation>().Select(o => o.BrokerId));
        var restore = Assert.IsType<ClusterRestorePartitionRestoreOperation>(operations[3]);
        Assert.Equal(3, restore.PartitionId);
        Assert.Equal(s_backupIds, restore.BackupIds);

        var written = JsonNode.Parse(JsonSerializer.Serialize(response, s_options))!;
        var writtenOperations = written["plannedChanges"]![0]!["operations"]!.AsArray()
            .Select(o => o!["operation"]!.GetValue<string>());
        Assert.Equal(s_operationValues, writtenOperations);
    }

    private static JsonSerializerOptions CreateStrictOptions()
    {
        var options = SdkJsonOptions.Create();
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        return options;
    }

    private static Type ResolveModelType(string schemaName)
    {
        var type = typeof(CamundaClient).Assembly.GetType($"Camunda.Orchestration.Sdk.{schemaName}");
        Assert.True(type != null, $"No generated model type for schema {schemaName}");
        return type!;
    }

    private static JsonNode LoadBundledSpec()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, "external-spec", "bundled", "rest-api.bundle.json");
            if (File.Exists(candidate))
                return JsonNode.Parse(File.ReadAllText(candidate))!;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException("Could not locate external-spec/bundled/rest-api.bundle.json");
    }
}
