using System.Text.RegularExpressions;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Guard for post-quantum TLS readiness (camunda/orchestration-cluster-api-csharp#630).
///
/// The hybrid key exchange X25519MLKEM768 is negotiated by the platform TLS stack
/// (OpenSSL / SChannel / Apple). If SDK code pins TLS protocol versions, cipher suites,
/// curves or key-exchange groups, it can silently disable the hybrid. This test fails if
/// any SDK source file (hand-written or generated) does so. Users may still pass their
/// own HttpClient / handler; that is documented in the README.
/// </summary>
public class PostQuantumTlsGuardTests
{
    private static readonly Regex[] s_pinningPatterns =
    [
        new(@"\bCipherSuitesPolicy\b", RegexOptions.Compiled),
        new(@"\bEnabledSslProtocols\b", RegexOptions.Compiled),
        new(@"\bSslProtocols\b", RegexOptions.Compiled),
        new(@"\bTlsCipherSuite\b", RegexOptions.Compiled),
        new(@"\bServicePointManager\s*\.\s*SecurityProtocol\b", RegexOptions.Compiled),
        new(@"\bSecurityProtocolType\b", RegexOptions.Compiled),
        new(@"\bECCurve\b", RegexOptions.Compiled),
    ];

    internal static IReadOnlyList<string> FindPins(string source)
    {
        var hits = new List<string>();
        var lineNo = 0;
        foreach (var raw in source.Split('\n'))
        {
            lineNo++;
            var line = raw.TrimStart();
            if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("*", StringComparison.Ordinal))
                continue;
            foreach (var p in s_pinningPatterns)
            {
                if (p.IsMatch(raw))
                    hits.Add($"{lineNo}: {raw.Trim()}");
            }
        }

        return hits;
    }

    [Theory]
    [InlineData("var o = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 };")]
    [InlineData("o.CipherSuitesPolicy = new CipherSuitesPolicy(new[] { TlsCipherSuite.TLS_AES_128_GCM_SHA256 });")]
    [InlineData("handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls13;")]
    [InlineData("ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;")]
    [InlineData("handler.SslProtocols = protocols;")]
    [InlineData("handler.SslProtocols = Tls12;")]
    [InlineData("using static System.Security.Authentication.SslProtocols;")]
    public void DetectorFlagsTlsPinning(string snippet)
    {
        Assert.NotEmpty(FindPins(snippet));
    }

    [Fact]
    public void DetectorIgnoresUnrelatedTlsConfiguration()
    {
        const string ok = "handler.SslOptions.RemoteCertificateValidationCallback = Validate;\n"
            + "handler.SslOptions.ClientCertificates = certs;";
        Assert.Empty(FindPins(ok));
    }

    [Fact]
    public void SdkSourcesDoNotPinTlsVersionsCipherSuitesOrGroups()
    {
        var sdkDir = Path.Combine(FindRepoRoot(), "src", "Camunda.Orchestration.Sdk");
        var files = Directory.EnumerateFiles(sdkDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);

        var violations = files
            .SelectMany(f => FindPins(File.ReadAllText(f)).Select(h => $"{Path.GetRelativePath(sdkDir, f)}:{h}"))
            .ToList();

        Assert.True(violations.Count == 0,
            "SDK code must not pin TLS versions, cipher suites or key-exchange groups "
            + "(it would disable post-quantum hybrid key exchange). Found:\n"
            + string.Join("\n", violations));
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
