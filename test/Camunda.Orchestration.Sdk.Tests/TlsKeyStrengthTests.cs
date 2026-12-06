using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// TLS hardening without a default behaviour change (camunda/orchestration-cluster-api-csharp#636):
/// the default configuration keeps connecting to P-256 chains, weak key material only logs a warning,
/// and revocation checking is opt-in.
/// </summary>
public class TlsKeyStrengthTests
{
    public enum KeyKind
    {
        EcP256,
        EcP384,
        Rsa2048,
        Rsa3072,
    }

    private static (X509Certificate2 Cert, string KeyPem) CreateSelfSigned(KeyKind kind, string cn, bool isCa = true)
    {
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        CertificateRequest req;
        AsymmetricAlgorithm key;
        switch (kind)
        {
            case KeyKind.EcP256:
            case KeyKind.EcP384:
                var ec = ECDsa.Create(kind == KeyKind.EcP256 ? ECCurve.NamedCurves.nistP256 : ECCurve.NamedCurves.nistP384);
                req = new CertificateRequest(cn, ec, kind == KeyKind.EcP256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384);
                key = ec;
                break;
            default:
                var rsa = RSA.Create(kind == KeyKind.Rsa2048 ? 2048 : 3072);
                req = new CertificateRequest(cn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                key = rsa;
                break;
        }
        if (isCa)
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var cert = req.CreateSelfSigned(notBefore, notBefore.AddYears(1));
        var keyPem = key.ExportPkcs8PrivateKeyPem();
        key.Dispose();
        return (cert, keyPem);
    }

    // ---------------------------------------------------------------------
    // Weak-key classification covers the whole class: every key type/size.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(KeyKind.EcP256, "EC P-256")]
    [InlineData(KeyKind.Rsa2048, "RSA-2048")]
    [InlineData(KeyKind.EcP384, null)]
    [InlineData(KeyKind.Rsa3072, null)]
    public void DescribeWeakKey_FlagsOnlyBelowCnsa10(KeyKind kind, string? expected)
    {
        var (cert, _) = CreateSelfSigned(kind, "CN=k");
        using (cert)
        {
            Assert.Equal(expected, TlsHelper.DescribeWeakKey(cert));
        }
    }

    [Theory]
    [InlineData(KeyKind.EcP256, 1)]
    [InlineData(KeyKind.Rsa2048, 1)]
    [InlineData(KeyKind.EcP384, 0)]
    [InlineData(KeyKind.Rsa3072, 0)]
    public void BuildHandler_WeakClientKey_WarnsOnceAndNeverRejects(KeyKind kind, int expectedWarnings)
    {
        var (cert, keyPem) = CreateSelfSigned(kind, "CN=client", isCa: false);
        using (cert)
        {
            var logger = new CapturingLogger();
            var handler = TlsHelper.BuildHandler(new TlsConfig { Cert = cert.ExportCertificatePem(), Key = keyPem }, logger);
            Assert.NotNull(handler);
            Assert.Single(handler!.ClientCertificates);
            Assert.Equal(expectedWarnings, logger.Warnings.Count);
            handler.Dispose();
        }
    }

    [Fact]
    public void BuildHandler_WeakCa_WarnsAndStillBuilds()
    {
        var (ca, _) = CreateSelfSigned(KeyKind.EcP256, "CN=ca");
        using (ca)
        {
            var logger = new CapturingLogger();
            using var handler = TlsHelper.BuildHandler(new TlsConfig { Ca = ca.ExportCertificatePem() }, logger);
            Assert.NotNull(handler!.ServerCertificateCustomValidationCallback);
            Assert.Contains(logger.Warnings, w => w.Contains("EC P-256", StringComparison.Ordinal));
        }
    }

    // ---------------------------------------------------------------------
    // Revocation: opt-in, default NoCheck.
    // ---------------------------------------------------------------------

    [Fact]
    public void RevocationMode_DefaultsToNoCheck()
    {
        Assert.Equal(X509RevocationMode.NoCheck, new TlsConfig().RevocationMode);
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?> { ["CAMUNDA_MTLS_CA"] = "x" });
        Assert.Equal(X509RevocationMode.NoCheck, config.Tls!.RevocationMode);
    }

    [Theory]
    [InlineData("online", X509RevocationMode.Online)]
    [InlineData("Offline", X509RevocationMode.Offline)]
    [InlineData("nocheck", X509RevocationMode.NoCheck)]
    public void RevocationMode_FromEnv(string raw, X509RevocationMode expected)
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_MTLS_CA"] = "x",
            ["CAMUNDA_MTLS_REVOCATION_MODE"] = raw,
        });
        Assert.Equal(expected, config.Tls!.RevocationMode);
    }

    [Fact]
    public void RevocationMode_Invalid_Throws()
    {
        var ex = Assert.Throws<CamundaConfigurationException>(() => ConfigurationHydrator.Hydrate(
            env: new Dictionary<string, string?> { ["CAMUNDA_MTLS_REVOCATION_MODE"] = "always" }));
        Assert.Contains("CAMUNDA_MTLS_REVOCATION_MODE", ex.Message);
    }

    [Theory]
    [InlineData("online", X509RevocationMode.Online)]
    [InlineData("offline", X509RevocationMode.Offline)]
    public void RevocationMode_AloneStillCreatesTlsConfig(string raw, X509RevocationMode expected)
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_MTLS_REVOCATION_MODE"] = raw,
        });
        Assert.NotNull(config.Tls);
        Assert.Equal(expected, config.Tls!.RevocationMode);
        using var handler = TlsHelper.BuildHandler(config.Tls);
        Assert.NotNull(handler);
    }

    [Fact]
    public void RevocationMode_NoCheckWithoutCertificates_HasNoTlsConfig()
    {
        var config = ConfigurationHydrator.Hydrate(env: new Dictionary<string, string?>
        {
            ["CAMUNDA_MTLS_REVOCATION_MODE"] = "nocheck",
        });
        Assert.Null(config.Tls);
    }

    [Theory]
    [InlineData(X509RevocationMode.NoCheck, false)]
    [InlineData(X509RevocationMode.Online, true)]
    [InlineData(X509RevocationMode.Offline, false)]
    public void BuildHandler_EnablesPlatformRevocationOnlyForOnline(X509RevocationMode mode, bool expected)
    {
        var (ca, _) = CreateSelfSigned(KeyKind.EcP384, "CN=Rev CA");
        using (ca)
        {
            foreach (var tls in new[]
            {
                new TlsConfig { Ca = ca.ExportCertificatePem(), RevocationMode = mode },
                new TlsConfig { RevocationMode = mode },
            })
            {
                using var handler = TlsHelper.BuildHandler(tls)!;
                Assert.Equal(expected, handler.CheckCertificateRevocationList);
            }
        }
    }

    [Theory]
    [InlineData(X509RevocationMode.NoCheck, true)]
    [InlineData(X509RevocationMode.Online, false)]
    [InlineData(X509RevocationMode.Offline, false)]
    public void ValidateServerCertificate_CustomCaChainWithoutRevocationData(X509RevocationMode mode, bool expected)
    {
        // The leaf has no CRL/OCSP endpoint, so any revocation check must fail closed.
        var (ca, _) = CreateSelfSigned(KeyKind.EcP384, "CN=Rev CA");
        using (ca)
        using (var leaf = IssueServerCert(ca, KeyKind.EcP384))
        {
            var cas = new X509Certificate2Collection { ca };
            Assert.Equal(expected, TlsHelper.ValidateServerCertificate(
                leaf, SslPolicyErrors.RemoteCertificateChainErrors, cas, mode));
        }
    }

    [Theory]
    [InlineData(X509RevocationMode.NoCheck)]
    [InlineData(X509RevocationMode.Online)]
    [InlineData(X509RevocationMode.Offline)]
    public void ValidateServerCertificate_NonChainErrorsAlwaysFail(X509RevocationMode mode)
    {
        var (ca, _) = CreateSelfSigned(KeyKind.EcP384, "CN=Rev CA");
        using (ca)
        using (var leaf = IssueServerCert(ca, KeyKind.EcP384))
        {
            var cas = new X509Certificate2Collection { ca };
            Assert.False(TlsHelper.ValidateServerCertificate(
                leaf, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, cas, mode));
        }
    }

    [Fact]
    public void ValidateServerCertificate_CustomCa_UsesHandshakeIntermediates()
    {
        // leaf -> intermediate -> root, only the root is trusted. The intermediate comes only
        // from the handshake chain, as when a server sends leaf + intermediate.
        var (root, _) = CreateSelfSigned(KeyKind.EcP384, "CN=Root CA");
        using (root)
        using (var intermediate = IssueIntermediate(root))
        using (var leaf = IssueServerCert(intermediate, KeyKind.EcP384))
        using (var handshake = new X509Chain())
        {
            handshake.ChainPolicy.ExtraStore.Add(intermediate);
            var cas = new X509Certificate2Collection { root };
            Assert.False(TlsHelper.ValidateServerCertificate(
                leaf, SslPolicyErrors.RemoteCertificateChainErrors, cas, X509RevocationMode.NoCheck));
            Assert.True(TlsHelper.ValidateServerCertificate(
                leaf, SslPolicyErrors.RemoteCertificateChainErrors, cas, X509RevocationMode.NoCheck, handshake));
        }
    }

    [Theory]
    [InlineData(X509RevocationMode.NoCheck)]
    [InlineData(X509RevocationMode.Offline)]
    public void ValidateServerCertificate_CustomCaRebuildRequiresServerAuthEku(X509RevocationMode mode)
    {
        // Every chain rebuild must keep the handshake's server-authentication EKU requirement:
        // a client-auth-only certificate from the trusted CA must not pass as a server.
        var (ca, _) = CreateSelfSigned(KeyKind.EcP384, "CN=Eku CA");
        using (ca)
        using (var clientOnly = IssueServerCert(ca, KeyKind.EcP384, "1.3.6.1.5.5.7.3.2"))
        {
            var cas = new X509Certificate2Collection { ca };
            Assert.False(TlsHelper.ValidateServerCertificate(
                clientOnly, SslPolicyErrors.RemoteCertificateChainErrors, cas, mode));
        }
    }

    private static X509Certificate2 IssueIntermediate(X509Certificate2 root)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var req = new CertificateRequest("CN=Intermediate CA", key, HashAlgorithmName.SHA384);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var issued = req.Create(root, notBefore, notBefore.AddMonths(6), new byte[] { 1, 2, 3, 4 });
        return issued.CopyWithPrivateKey(key);
    }

    [Fact]
    public void ValidateServerCertificate_PlatformTrusted_OfflineRebuildsChain()
    {
        // A chain the platform accepted (errors None) is re-validated under Offline. This leaf is
        // not in the system store, so the rebuild fails: proof the Offline policy is applied.
        var (ca, _) = CreateSelfSigned(KeyKind.EcP384, "CN=Rev CA");
        using (ca)
        using (var leaf = IssueServerCert(ca, KeyKind.EcP384))
        {
            var cas = new X509Certificate2Collection { ca };
            Assert.True(TlsHelper.ValidateServerCertificate(leaf, SslPolicyErrors.None, cas, X509RevocationMode.NoCheck));
            Assert.True(TlsHelper.ValidateServerCertificate(leaf, SslPolicyErrors.None, cas, X509RevocationMode.Online));
            Assert.False(TlsHelper.ValidateServerCertificate(leaf, SslPolicyErrors.None, cas, X509RevocationMode.Offline));
        }
    }

    // ---------------------------------------------------------------------
    // Regression: the default configuration still connects to P-256 chains.
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(KeyKind.EcP256)]
    [InlineData(KeyKind.EcP384)]
    public async Task DefaultConfig_ConnectsToServerWithCaOfKeyKind(KeyKind caKind)
    {
        // CreateSelfSigned returns the CA with its private key attached, ready to issue.
        using var caWithKey = CreateSelfSigned(caKind, "CN=test-server-ca").Cert;
        using var serverCert = IssueServerCert(caWithKey, caKind);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = ServeOnceAsync(listener, serverCert);

        // Default configuration: only the CA, no revocation / group / version settings.
        using var handler = TlsHelper.BuildHandler(new TlsConfig { Ca = caWithKey.ExportCertificatePem() })!;
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var body = await http.GetStringAsync(new Uri($"https://localhost:{port}/"));

        Assert.Equal("ok", body);
        await serverTask;
    }

    private static X509Certificate2 IssueServerCert(X509Certificate2 ca, KeyKind kind, string ekuOid = "1.3.6.1.5.5.7.3.1")
    {
        // Leaf key matches the CA family; the chain is what this test varies.
        using var leafKey = ECDsa.Create(kind == KeyKind.EcP256 ? ECCurve.NamedCurves.nistP256 : ECCurve.NamedCurves.nistP384);
        var req = new CertificateRequest("CN=localhost", leafKey, kind == KeyKind.EcP256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(ekuOid) }, false));
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var issued = req.Create(ca, notBefore, notBefore.AddMonths(1), new byte[] { 9, 8, 7, 6 });
        using var withKey = issued.CopyWithPrivateKey(leafKey);
        // Round-trip through PFX: SslStream on some platforms rejects ephemeral keys.
#pragma warning disable SYSLIB0057
        return new X509Certificate2(withKey.Export(X509ContentType.Pfx));
#pragma warning restore SYSLIB0057
    }

    private static async Task ServeOnceAsync(TcpListener listener, X509Certificate2 serverCert)
    {
        using var tcp = await listener.AcceptTcpClientAsync();
        await using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsServerAsync(serverCert, clientCertificateRequired: false, checkCertificateRevocation: false);

        // Read the request head, then answer once and close.
        var buffer = new byte[4096];
        var received = new StringBuilder();
        while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var n = await ssl.ReadAsync(buffer);
            if (n == 0)
                break;
            received.Append(Encoding.ASCII.GetString(buffer, 0, n));
        }
        var response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(response));
        await ssl.FlushAsync();
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
