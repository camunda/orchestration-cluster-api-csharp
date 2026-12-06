using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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
    private static readonly HashSet<string> s_pinningIdentifiers = new(StringComparer.Ordinal)
    {
        "CipherSuitesPolicy",
        "EnabledSslProtocols",
        "SslProtocols",
        "TlsCipherSuite",
        "SecurityProtocol",
        "SecurityProtocolType",
        "ECCurve",
        "EncryptionPolicy",
    };

    /// <summary>
    /// Reports every identifier token that names a TLS pinning API. Uses the Roslyn
    /// lexer, so comments and literal text are never matched, while code after any
    /// comment/raw/interpolated string and expressions inside interpolation holes are.
    /// </summary>
    internal static IReadOnlyList<string> FindPins(string source) => FindPins(source, 0);

    // Code inside inactive #if/#elif/#else branches is lexed as DisabledTextTrivia (no
    // preprocessor symbols are defined here), so re-lex that text recursively: every
    // branch is scanned, with the same comment/literal filtering.
    private static List<string> FindPins(string source, int lineOffset)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var hits = root.DescendantTokens(descendIntoTrivia: false)
            .Where(t => t.IsKind(SyntaxKind.IdentifierToken) && s_pinningIdentifiers.Contains(t.ValueText))
            .Select(t => $"{t.GetLocation().GetLineSpan().StartLinePosition.Line + 1 + lineOffset}: {t.ValueText}")
            .ToList();
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true).Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            hits.AddRange(FindPins(trivia.ToFullString(), lineOffset + trivia.GetLocation().GetLineSpan().StartLinePosition.Line));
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
    [InlineData("ServicePointManager\n    .SecurityProtocol = configuredProtocols;")]
    [InlineData("using static System.Net.ServicePointManager;\nSecurityProtocol = configuredProtocols;")]
    [InlineData("/* TLS setup\n*/ handler.SslProtocols = protocols;")]
    [InlineData("/* a */ handler.SslProtocols = protocols; // trailing")]
    [InlineData("var u = \"http://x\"; handler.SslProtocols = protocols;")]
    [InlineData("var json = \"\"\"\n{ \"note\": \"/*\" }\n\"\"\";\nhandler.SslProtocols = protocols;")]
    [InlineData("var text = $\"{GetLabel(\"/*\")}\";\nhandler.SslProtocols = protocols;")]
    [InlineData("var s = @$\"x {Get(\"/*\")}\"; handler.SslProtocols = protocols;")]
    [InlineData("var t = $\"{handler.SslProtocols = protocols}\";")]
    [InlineData("handler.SslOptions.EncryptionPolicy = EncryptionPolicy.NoEncryption;")]
    [InlineData("#if NET8_0\nhandler.SslProtocols = protocols;\n#endif")]
    [InlineData("#if NET8_0\nvar x = 1;\n#else\nhandler.SslProtocols = protocols;\n#endif")]
    [InlineData("#if A\nvar x = 1;\n#elif B\nhandler.SslProtocols = protocols;\n#endif")]
    [InlineData("#if A\n#if B\nhandler.SslProtocols = protocols;\n#endif\n#endif")]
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
    [InlineData("logger.LogDebug(\"SslProtocols are left at OS defaults\");")]
    [InlineData("var j = \"\"\"\nSecurityProtocol\n\"\"\";")]
    [InlineData("var c = $\"EnabledSslProtocols {x}\";")]
    [InlineData("#if DEBUG\n// SslProtocols left to OS\nvar s = \"SecurityProtocol\";\n#endif")]
    public void DetectorIgnoresPinningTermsInCommentsAndLiterals(string snippet)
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
