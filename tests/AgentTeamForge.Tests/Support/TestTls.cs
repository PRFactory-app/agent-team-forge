using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AgentTeamForge.Tests.Support;

/// <summary>A private test CA and a server certificate that it signed.</summary>
public static class TestTls
{
    public static (X509Certificate2 Ca, X509Certificate2 Leaf) Issue(string host = "localhost", bool expired = false, string eku = "1.3.6.1.5.5.7.3.1")
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(30));

        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest($"CN={host}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        leafRequest.CertificateExtensions.Add(san.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(eku)], false));
        var from = expired ? DateTimeOffset.UtcNow.AddDays(-20) : DateTimeOffset.UtcNow.AddDays(-1);
        var to = expired ? DateTimeOffset.UtcNow.AddDays(-10) : DateTimeOffset.UtcNow.AddDays(10);
        using var signed = leafRequest.Create(ca, from, to, RandomNumberGenerator.GetBytes(8));
        var leaf = signed.CopyWithPrivateKey(leafKey);
        return (ca, X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pfx), null));
    }

    public static string WritePem(string dir, X509Certificate2 ca)
    {
        var path = Path.Combine(dir, "ca.pem");
        File.WriteAllText(path, ca.ExportCertificatePem());
        return path;
    }
}
