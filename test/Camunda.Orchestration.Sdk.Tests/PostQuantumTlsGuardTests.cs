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
        new(@"\bSecurityProtocol\b", RegexOptions.Compiled),
        new(@"\bSecurityProtocolType\b", RegexOptions.Compiled),
        new(@"\bECCurve\b", RegexOptions.Compiled),
    ];

    internal static IReadOnlyList<string> FindPins(string source)
    {
        var hits = new List<string>();
        var code = StripComments(source);
        foreach (var p in s_pinningPatterns)
        {
            foreach (Match m in p.Matches(code))
            {
                var lineNo = 1 + code.AsSpan(0, m.Index).Count('\n');
                hits.Add($"{lineNo}: {m.Value}");
            }
        }

        return hits;
    }

    /// <summary>
    /// Replaces comment text with spaces (keeping newlines, so line numbers stay stable)
    /// while preserving executable code, including code after a block-comment terminator
    /// and string/char literals that merely look like comments.
    /// </summary>
    internal static string StripComments(string source)
    {
        var sb = new System.Text.StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    sb.Append(' ');
                    i++;
                }
            }
            else if (c == '/' && next == '*')
            {
                sb.Append("  ");
                i += 2;
                while (i < source.Length && !(source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/'))
                {
                    sb.Append(source[i] == '\n' ? '\n' : ' ');
                    i++;
                }

                if (i < source.Length)
                {
                    sb.Append("  ");
                    i += 2;
                }
            }
            else if (c == '@' && next == '"')
            {
                sb.Append("@\"");
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '"' && i + 1 < source.Length && source[i + 1] == '"')
                    {
                        sb.Append("\"\"");
                        i += 2;
                        continue;
                    }

                    sb.Append(source[i]);
                    if (source[i++] == '"')
                        break;
                }
            }
            else if (c == '"' || c == '\'')
            {
                sb.Append(c);
                i++;
                while (i < source.Length && source[i] != '\n')
                {
                    if (source[i] == '\\' && i + 1 < source.Length)
                    {
                        sb.Append(source, i, 2);
                        i += 2;
                        continue;
                    }

                    sb.Append(source[i]);
                    if (source[i++] == c)
                        break;
                }
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }

        return sb.ToString();
    }

    [Theory]
    [InlineData("var o = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 };")]
    [InlineData("o.CipherSuitesPolicy = new CipherSuitesPolicy(new[] { TlsCipherSuite.TLS_AES_128_GCM_SHA256 });")]
    [InlineData("handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls13;")]
    [InlineData("ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;")]
    [InlineData("handler.SslProtocols = protocols;")]
    [InlineData("handler.SslProtocols = Tls12;")]
    [InlineData("using static System.Security.Authentication.SslProtocols;")]
    [InlineData("ServicePointManager\n    .SecurityProtocol = configuredProtocols;")]
    [InlineData("using static System.Net.ServicePointManager;\nSecurityProtocol = configuredProtocols;")]
    [InlineData("/* TLS setup\n*/ handler.SslProtocols = protocols;")]
    [InlineData("/* a */ handler.SslProtocols = protocols; // trailing")]
    [InlineData("var u = \"http://x\"; handler.SslProtocols = protocols;")]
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

    [Theory]
    [InlineData("var x = 1; // do not set SslProtocols here")]
    [InlineData("var x = 1; /* SecurityProtocol is left to the OS */")]
    [InlineData("/*\n * EnabledSslProtocols must not be pinned\n */\nvar x = 1;")]
    [InlineData("/// <summary>CipherSuitesPolicy is not set.</summary>")]
    public void DetectorIgnoresPinningTermsInComments(string snippet)
    {
        Assert.Empty(FindPins(snippet));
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
