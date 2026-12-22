using System.Net;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Runtime half of issue #356: text/xml responses are returned verbatim as string and
/// root-level JSON arrays deserialize into typed lists.
/// </summary>
public class TypedResponseRuntimeTests : IDisposable
{
    private readonly MockHttpMessageHandler _handler = new();

    private CamundaClient CreateClient() =>
        new(new CamundaOptions
        {
            Config = new Dictionary<string, string> { ["CAMUNDA_REST_ADDRESS"] = "https://mock.local" },
            HttpMessageHandler = _handler,
        });

    [Fact]
    public async Task XmlResponse_IsReturnedVerbatim()
    {
        const string xml = "<?xml version=\"1.0\"?><definitions id=\"d\"/>";
        _handler.Enqueue(HttpStatusCode.OK, xml, "text/xml");
        using var client = CreateClient();

        string result = await client.GetProcessDefinitionXmlAsync(ProcessDefinitionKey.AssumeExists("1"));

        Assert.Equal(xml, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task EmptyXmlResponse_IsReturnedVerbatim(string body)
    {
        _handler.Enqueue(HttpStatusCode.OK, body, "text/xml");
        using var client = CreateClient();

        string result = await client.GetProcessDefinitionXmlAsync(ProcessDefinitionKey.AssumeExists("1"));

        Assert.Equal(body, result);
    }

    [Fact]
    public async Task RootArrayResponse_DeserializesToTypedList()
    {
        _handler.Enqueue(HttpStatusCode.OK, "[{},{}]");
        using var client = CreateClient();

        List<BackupInfo> result = await client.ListRuntimeBackupsAsync();

        Assert.Equal(2, result.Count);
    }

    public void Dispose()
    {
        _handler.Dispose();
        GC.SuppressFinalize(this);
    }
}
