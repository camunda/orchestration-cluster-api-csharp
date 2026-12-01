using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Options for constructing a <see cref="CamundaClient"/>.
/// Mirrors the JS SDK's CamundaOptions with idiomatic C# conventions.
/// </summary>
public sealed class CamundaOptions
{
    /// <summary>
    /// Strongly typed env-style overrides (CAMUNDA_* keys).
    /// </summary>
    public Dictionary<string, string>? Config { get; set; }

    /// <summary>
    /// An <see cref="IConfiguration"/> section (typically <c>configuration.GetSection("Camunda")</c>)
    /// to bind settings from <c>appsettings.json</c> or any other configuration provider.
    /// <para>
    /// Keys use PascalCase property names (e.g. <c>RestAddress</c>, <c>Auth:Strategy</c>)
    /// and are mapped to the canonical <c>CAMUNDA_*</c> env-var names internally.
    /// </para>
    /// <para>
    /// Precedence (highest wins): <see cref="Config"/> &gt; <see cref="Configuration"/> &gt; environment variables &gt; defaults.
    /// </para>
    /// </summary>
    public IConfiguration? Configuration { get; set; }

    /// <summary>
    /// Custom HttpClient factory. If not provided, a default HttpClient is created.
    /// </summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// Custom HttpMessageHandler for the internal HttpClient (ignored if HttpClient is set).
    /// Useful for tests (e.g., MockHttpMessageHandler).
    /// </summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }

    /// <summary>
    /// Provide a custom env map (mainly for tests). Defaults to Environment.GetEnvironmentVariable.
    /// </summary>
    public Dictionary<string, string?>? Env { get; set; }

    /// <summary>
    /// Logger factory for SDK logging.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; set; }

    /// <summary>
    /// Clock used for all SDK runtime cadence: worker poll loops, eventual consistency
    /// polling, retry backoff, backpressure decay, and OAuth refresh.
    ///
    /// <para>Defaults to <see cref="CamundaTimeProvider.Live"/> — the system clock,
    /// clamped so it cannot move backwards. Passing <c>TimeProvider.System</c> also gets
    /// this live clock. A custom live clock you supply is used as-is, so it should be
    /// non-decreasing too (wrap it in <see cref="CamundaTimeProvider"/>).</para>
    ///
    /// <para>Supply a <c>FakeTimeProvider</c> to make the client's own timing virtual in
    /// tests. Note that this pins the <em>client</em> clock only; pinning the engine clock
    /// is a separate, explicit step via <c>PinClockAsync</c>.</para>
    /// </summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>
    /// Randomness used for all SDK runtime jitter: HTTP retry backoff, OAuth retry backoff,
    /// and worker startup staggering.
    ///
    /// <para>Defaults to <see cref="CamundaRandomSource.Live"/>, so production jitter stays
    /// random.</para>
    ///
    /// <para>Supply a <see cref="SeededRandomSource"/> alongside a fake
    /// <see cref="TimeProvider"/> to make the client's timing reproducible as well as
    /// virtual.</para>
    /// </summary>
    public IRandomSource? RandomSource { get; set; }
}
