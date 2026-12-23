using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LocalAiServer.Models;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

/// <summary>
/// Real HTTPS for network chat: a persistent local CA signs the server certificate,
/// the certificate chains to that CA, the CA certificate can be downloaded from the
/// HTTPS server for other devices to trust, and HTTPS is on by default.
/// </summary>
public sealed class LocalCertificateAuthorityTests
{
    [Fact]
    public void AppSettings_WebChatUseHttps_DefaultsToTrue()
    {
        Assert.True(new AppSettings().WebChatUseHttps);
    }

    [Fact]
    public void LocalCa_IsPersisted_AndReusedAcrossLoads()
    {
        using var temp = new TestDirectory();
        var caDirectory = Path.Combine(temp.Path, "ca");

        string firstThumbprint;
        using (var first = LocalCertificateAuthority.LoadOrCreate(caDirectory))
        {
            firstThumbprint = first.AuthorityThumbprint;
            Assert.True(File.Exists(first.AuthorityCertificatePath));
            Assert.True(File.Exists(Path.Combine(caDirectory, "local-ca.pfx")));

            var basic = first.GetAuthorityCertificate().Extensions
                .OfType<X509BasicConstraintsExtension>()
                .Single();
            Assert.True(basic.CertificateAuthority);
            var keyUsage = first.GetAuthorityCertificate().Extensions
                .OfType<X509KeyUsageExtension>()
                .Single();
            Assert.True((keyUsage.KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0);
        }

        using var second = LocalCertificateAuthority.LoadOrCreate(caDirectory);
        Assert.Equal(firstThumbprint, second.AuthorityThumbprint);
        Assert.Equal(LocalCertificateAuthority.AuthorityCommonName, second.GetAuthorityCertificate().GetNameInfo(X509NameType.SimpleName, false));
    }

    [Fact]
    public void ClearForCurrentUser_RemovesPersistedCa_AndNextLoadCreatesFreshCa()
    {
        using var temp = new TestDirectory();
        var caDirectory = Path.Combine(temp.Path, "ca");

        string firstThumbprint;
        using (var first = LocalCertificateAuthority.LoadOrCreate(caDirectory))
        {
            firstThumbprint = first.AuthorityThumbprint;
            Assert.True(File.Exists(first.AuthorityCertificatePath));
            Assert.True(File.Exists(Path.Combine(caDirectory, "local-ca.pfx")));

            Assert.True(first.ClearForCurrentUser(out var error), error);
            Assert.Equal("", error);
            Assert.False(File.Exists(first.AuthorityCertificatePath));
            Assert.False(File.Exists(Path.Combine(caDirectory, "local-ca.pfx")));
            Assert.False(Directory.Exists(caDirectory));
        }

        using var second = LocalCertificateAuthority.LoadOrCreate(caDirectory);
        Assert.NotEqual(firstThumbprint, second.AuthorityThumbprint);
    }

    [Fact]
    public void ServerCertificate_IsSignedByCa_AndHasLanAndLocalhostSans()
    {
        using var temp = new TestDirectory();
        using var ca = LocalCertificateAuthority.LoadOrCreate(Path.Combine(temp.Path, "ca"));
        using var serverCertificate = ca.CreateServerCertificate("192.168.10.25");
        using var authority = ca.GetAuthorityCertificate();

        Assert.True(serverCertificate.HasPrivateKey);
        Assert.Equal(authority.Subject, serverCertificate.Issuer);
        Assert.NotEqual(authority.Thumbprint, serverCertificate.Thumbprint);

        var san = serverCertificate.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .Single();
        Assert.Contains("localhost", san.EnumerateDnsNames());
        Assert.Contains(Environment.MachineName, san.EnumerateDnsNames(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains(IPAddress.Parse("192.168.10.25"), san.EnumerateIPAddresses());
        Assert.Contains(IPAddress.Loopback, san.EnumerateIPAddresses());

        var eku = serverCertificate.Extensions
            .OfType<X509EnhancedKeyUsageExtension>()
            .Single();
        Assert.Contains(eku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>(),
            oid => oid.Value == "1.3.6.1.5.5.7.3.1");

        // The server certificate chains to the trusted local CA.
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Assert.True(chain.Build(serverCertificate),
            string.Join("; ", chain.ChainStatus.Select(status => status.StatusInformation)));
    }

    [Fact]
    public async Task WebChatServer_UsesRealHttpsWithLocalCa_AndServesCaCertificate()
    {
        using var temp = new TestDirectory();
        using var ca = LocalCertificateAuthority.LoadOrCreate(Path.Combine(temp.Path, "ca"));
        using var server = new WebChatServer(
            settingsProvider: () => new AppSettings { AiSource = "Remote", WebChatUseHttps = true },
            stateProvider: () => ServerState.Stopped,
            chatTargetProvider: () => new ChatTarget("http://127.0.0.1:0/v1", null, "local", false, "Local"),
            resources: new ResourceStore(),
            log: _ => { },
            certificateAuthority: ca);

        var port = GetFreePort();
        Assert.True(server.TryStart(port, out var error));
        Assert.Equal("", error);
        Assert.True(server.IsRunning);
        Assert.StartsWith("https://", server.Url ?? "");

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        using var authority = ca.GetAuthorityCertificate();
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                using var leaf = new X509Certificate2(certificate);
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(authority);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(leaf);
            }
        });

        var request = Encoding.ASCII.GetBytes(
            $"GET /ca.cer HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
        await ssl.WriteAsync(request);
        await ssl.FlushAsync();

        using var response = new MemoryStream();
        await ssl.CopyToAsync(response);
        var bytes = response.ToArray();
        var headerEnd = IndexOf(bytes, "\r\n\r\n"u8.ToArray());
        Assert.True(headerEnd > 0);
        var headers = Encoding.ASCII.GetString(bytes, 0, headerEnd);
        Assert.Contains("200 OK", headers);
        Assert.Contains("application/pkix-cert", headers);
        var body = bytes[(headerEnd + 4)..];
        Assert.Equal(ca.AuthorityCertificateDer, body);

        server.Stop();
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] == needle[j]) continue;
                match = false;
                break;
            }
            if (match) return i;
        }
        return -1;
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}
