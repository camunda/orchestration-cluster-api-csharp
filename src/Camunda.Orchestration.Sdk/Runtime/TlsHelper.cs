using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Camunda.Orchestration.Sdk;

/// <summary>
/// Builds an <see cref="HttpClientHandler"/> configured for custom TLS (self-signed CA and/or mTLS).
///
/// Supports three modes:
/// <list type="number">
///   <item><description><b>CA-only</b> — trust a self-signed server certificate without presenting a client identity.</description></item>
///   <item><description><b>Client cert + key</b> — present a client identity using system CAs.</description></item>
///   <item><description><b>Full mTLS</b> — both a custom CA and a client cert/key pair.</description></item>
/// </list>
/// </summary>
internal static class TlsHelper
{
    /// <summary>
    /// Create an <see cref="HttpClientHandler"/> from the TLS configuration, or <c>null</c> if no TLS config is set.
    /// </summary>
    /// <remarks>
    /// The handler never restricts TLS versions, cipher suites or key-exchange groups, so the
    /// platform can negotiate hybrid post-quantum key exchange (X25519MLKEM768). Weak client
    /// keys (EC P-256 or smaller, RSA under 3072 bits) only produce a warning — they are never rejected.
    /// </remarks>
    public static HttpClientHandler? BuildHandler(TlsConfig? tls, ILogger? logger = null)
    {
        if (tls == null)
            return null;

        var handler = new HttpClientHandler();

        // Load client certificate + key (for mTLS).
        var certPem = tls.Cert ?? ReadPath(tls.CertPath);
        var keyPem = tls.Key ?? ReadPath(tls.KeyPath);

        if (certPem != null && keyPem != null)
        {
            var clientCert = tls.KeyPassphrase != null
                ? X509Certificate2.CreateFromEncryptedPem(certPem, keyPem, tls.KeyPassphrase)
                : X509Certificate2.CreateFromPem(certPem, keyPem);

            // On some platforms (Windows), the ephemeral key needs to be exported to a new cert.
            // CreateFromPem produces an ephemeral key that HttpClientHandler may not accept.
            var exportable = new X509Certificate2(
                clientCert.Export(X509ContentType.Pfx, tls.KeyPassphrase),
                tls.KeyPassphrase,
                X509KeyStorageFlags.Exportable);
            clientCert.Dispose();

            if (logger != null)
                WarnIfWeakKey(exportable, logger);

            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(exportable);
        }

        // Load custom CA (for trusting self-signed server certs).
        // Supports PEM bundles containing multiple certificates.
        var caPem = tls.Ca ?? ReadPath(tls.CaPath);
        var revocationMode = tls.RevocationMode;
        if (revocationMode == X509RevocationMode.Online)
        {
            // Opt-in: also check revocation for chains trusted by the system store.
            handler.CheckCertificateRevocationList = true;
        }

        X509Certificate2Collection? caCerts = null;
        if (caPem != null)
        {
            caCerts = new X509Certificate2Collection();
            caCerts.ImportFromPem(caPem);
            if (logger != null)
            {
                foreach (var caCert in caCerts)
                    WarnIfWeakKey(caCert, logger);
            }
        }

        // A callback is needed for a custom CA, and for Offline mode: the platform only
        // checks revocation online (CheckCertificateRevocationList), so system-trusted chains
        // must be re-validated with the cached revocation data.
        if (caCerts != null || revocationMode == X509RevocationMode.Offline)
        {
            handler.ServerCertificateCustomValidationCallback = (message, cert, chain, errors) =>
                cert != null && ValidateServerCertificate(cert, errors, caCerts, revocationMode, chain);
        }

        return handler;
    }

    /// <summary>
    /// Validate a server certificate. Hostname mismatch or a missing certificate always fails.
    /// A platform-trusted chain is accepted, re-checked with cached revocation data in
    /// <see cref="X509RevocationMode.Offline"/> mode. An untrusted chain is accepted only when
    /// it builds to one of <paramref name="caCerts"/> under <paramref name="revocationMode"/>.
    /// </summary>
    internal static bool ValidateServerCertificate(
        X509Certificate2 cert,
        System.Net.Security.SslPolicyErrors errors,
        X509Certificate2Collection? caCerts,
        X509RevocationMode revocationMode,
        X509Chain? handshakeChain = null)
    {
        // Only chain trust errors may be overridden.
        if ((errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            return false;

        using var leaf = new X509Certificate2(cert);
        if (errors == System.Net.Security.SslPolicyErrors.None)
        {
            if (revocationMode != X509RevocationMode.Offline)
                return true;

            // The platform validated without cached revocation data: rebuild against the system store.
            using var systemChain = new X509Chain();
            systemChain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
            RequireServerAuth(systemChain);
            AddIntermediates(systemChain, handshakeChain, leaf);
            return systemChain.Build(leaf);
        }

        if (caCerts == null || caCerts.Count == 0)
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(caCerts);
        // Default NoCheck: private CAs often have no CRL/OCSP endpoint.
        // Online/Offline are opt-in via TlsConfig.RevocationMode.
        chain.ChainPolicy.RevocationMode = revocationMode;
        RequireServerAuth(chain);
        AddIntermediates(chain, handshakeChain, leaf);
        return chain.Build(leaf);
    }

    private static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1");

    /// <summary>
    /// Keep the handshake's server-authentication EKU requirement on a rebuilt chain, so a
    /// certificate restricted to another purpose (e.g. client auth) cannot pass as a server.
    /// </summary>
    private static void RequireServerAuth(X509Chain target) =>
        target.ChainPolicy.ApplicationPolicy.Add(ServerAuthOid);

    /// <summary>
    /// Seed <paramref name="target"/>'s ExtraStore with the certificates the server sent in the
    /// handshake, so intermediates not present in the local store still build.
    /// </summary>
    private static void AddIntermediates(X509Chain target, X509Chain? handshakeChain, X509Certificate2 leaf)
    {
        if (handshakeChain == null)
            return;
        foreach (var element in handshakeChain.ChainElements)
        {
            if (!element.Certificate.RawData.AsSpan().SequenceEqual(leaf.RawData))
                target.ChainPolicy.ExtraStore.Add(element.Certificate);
        }
        target.ChainPolicy.ExtraStore.AddRange(handshakeChain.ChainPolicy.ExtraStore);
    }

    /// <summary>
    /// Describe a key that is below CNSA 1.0 strength (EC P-256 or smaller, RSA under 3072 bits),
    /// or <c>null</c> when the key is strong enough or of another type.
    /// </summary>
    internal static string? DescribeWeakKey(X509Certificate2 cert)
    {
        using (var ec = cert.GetECDsaPublicKey())
        {
            if (ec != null)
                return ec.KeySize <= 256 ? $"EC P-{ec.KeySize}" : null;
        }
        using (var rsa = cert.GetRSAPublicKey())
        {
            if (rsa != null)
                return rsa.KeySize < 3072 ? $"RSA-{rsa.KeySize}" : null;
        }
        return null;
    }

    private static void WarnIfWeakKey(X509Certificate2 cert, ILogger logger)
    {
        var weak = DescribeWeakKey(cert);
        if (weak != null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "TLS certificate {Subject} uses a {KeyType} key. CNSA 1.0 recommends ECDSA P-384 or RSA-3072 and above "
                + "(Chrome distrusts P-256 CA keys from 2027-03-15). The SDK still uses this certificate.",
                cert.Subject, weak);
        }
    }

    private static string? ReadPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        if (!File.Exists(path))
            throw new FileNotFoundException($"TLS certificate file not found: {path}", path);
        return File.ReadAllText(path);
    }
}
