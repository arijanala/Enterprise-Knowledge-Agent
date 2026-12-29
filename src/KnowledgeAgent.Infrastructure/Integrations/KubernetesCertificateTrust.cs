using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Trusts a Kubernetes API certificate through an explicit cluster CA. This is how a local cluster
/// with its own self-signed CA is verified without disabling certificate validation: the hostname
/// must still match, and the chain must build against the configured roots only.
/// </summary>
public static class KubernetesCertificateTrust
{
    public static bool IsValid(string? certificateAuthorityData)
    {
        if (string.IsNullOrWhiteSpace(certificateAuthorityData)) return true;
        try
        {
            return LoadRoots(certificateAuthorityData).Count > 0;
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    public static X509Certificate2Collection LoadRoots(string certificateAuthorityData)
    {
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(certificateAuthorityData.Trim());
        }
        catch (FormatException)
        {
            throw new FormatException("Kubernetes certificate authority data is not valid base64.");
        }

        var pem = System.Text.Encoding.UTF8.GetString(raw);
        var roots = new X509Certificate2Collection();
        roots.ImportFromPem(pem);
        if (roots.Count == 0)
            throw new FormatException("Kubernetes certificate authority data contains no PEM certificate.");
        return roots;
    }

    public static void Configure(SocketsHttpHandler handler, string? certificateAuthorityData)
    {
        if (string.IsNullOrWhiteSpace(certificateAuthorityData)) return;
        var roots = LoadRoots(certificateAuthorityData);
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null) return false;
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
            try
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(roots);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                return chain.Build(leaf);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return false;
            }
        };
    }
}
