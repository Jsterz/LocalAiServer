using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LocalAiServer.Services;

/// <summary>
/// Local certificate authority for network chat HTTPS. A persistent root CA is
/// generated once (private key protected with DPAPI for the current Windows user)
/// and signs short-lived server certificates for this PC's LAN address, localhost
/// and its machine name. Trusting the public CA certificate once (the current
/// user's Root store on this PC, or on another device from the /ca.cer download)
/// makes browsers accept the HTTPS page without a certificate warning.
/// </summary>
public sealed class LocalCertificateAuthority : IDisposable
{
    public const string AuthorityCommonName = "Local AI Server Local CA";
    public const string AuthorityDistinguishedName = "CN=" + AuthorityCommonName;
    private const string AuthorityKeyFile = "local-ca.pfx";
    private const string AuthorityCertificateFile = "local-ca.cer";
    private const string ServerCertificateSubjectPrefix = "CN=";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("LocalAiServer.NetworkChat.LocalCA.v1");
    private static readonly Lazy<LocalCertificateAuthority> DefaultInstance =
        new(() => LoadOrCreate(DefaultStorageDirectory), isThreadSafe: true);

    private readonly object _gate = new();
    private readonly string _storageDirectory;
    private X509Certificate2 _authority;
    private bool _disposed;

    public static string DefaultStorageDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalAiServer",
            "NetworkChat");

    public static LocalCertificateAuthority Default => DefaultInstance.Value;

    public string StorageDirectory => _storageDirectory;

    public string AuthorityCertificatePath => Path.Combine(_storageDirectory, AuthorityCertificateFile);

    public string AuthorityThumbprint => _authority.Thumbprint;

    public string AuthoritySubject => _authority.Subject;

    public byte[] AuthorityCertificateDer => _authority.RawData;

    public string AuthorityCertificatePem => _authority.ExportCertificatePem();

    private LocalCertificateAuthority(string storageDirectory, X509Certificate2 authority)
    {
        _storageDirectory = storageDirectory;
        _authority = authority;
    }

    /// <summary>
    /// Loads the persisted local CA from <paramref name="storageDirectory"/> or creates
    /// one on first use. The public CA certificate is also written next to the protected
    /// private key so it can be copied/trusted on other devices.
    /// </summary>
    public static LocalCertificateAuthority LoadOrCreate(string? storageDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(storageDirectory)
            ? DefaultStorageDirectory
            : Path.GetFullPath(storageDirectory);
        Directory.CreateDirectory(directory);

        var keyPath = Path.Combine(directory, AuthorityKeyFile);
        var certPath = Path.Combine(directory, AuthorityCertificateFile);

        X509Certificate2? authority = null;
        if (File.Exists(keyPath))
        {
            try
            {
                var protectedBytes = File.ReadAllBytes(keyPath);
                var pfx = ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
                authority = X509CertificateLoader.LoadPkcs12(
                    pfx,
                    (string?)null,
                    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
                if (!IsUsableAuthority(authority))
                {
                    authority.Dispose();
                    authority = null;
                }
            }
            catch
            {
                authority?.Dispose();
                authority = null;
            }
        }

        if (authority is null)
        {
            authority = CreateAuthority();
            var pfx = authority.Export(X509ContentType.Pfx, (string?)null);
            var protectedBytes = ProtectedData.Protect(pfx, DpapiEntropy, DataProtectionScope.CurrentUser);
            WriteFileAtomically(keyPath, protectedBytes);
        }

        WriteFileAtomically(certPath, authority.RawData);
        return new LocalCertificateAuthority(directory, authority);
    }

    private static bool IsUsableAuthority(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey) return false;
        var basic = certificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .FirstOrDefault();
        return basic is { CertificateAuthority: true };
    }

    private static X509Certificate2 CreateAuthority()
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest(
            AuthorityDistinguishedName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: true,
            pathLengthConstraint: 0,
            critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
            critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        // Re-import through PKCS#12 so the returned certificate has an exportable key.
        var pfx = created.Export(X509ContentType.Pfx, (string?)null);
        return X509CertificateLoader.LoadPkcs12(
            pfx,
            (string?)null,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
    }

    /// <summary>
    /// Creates a server certificate for <paramref name="lanAddress"/> signed by this local CA,
    /// with SAN entries for localhost, 127.0.0.1, ::1, this PC's DNS name and the LAN IP.
    /// The private key is persisted in the current-user key store because Schannel rejects
    /// ephemeral server keys; the WebChatServer removes the certificate again on Stop.
    /// </summary>
    public X509Certificate2 CreateServerCertificate(string? lanAddress)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            using var rsa = RSA.Create(2048);
            var commonName = string.IsNullOrWhiteSpace(lanAddress)
                ? "Local AI Server Network Chat"
                : lanAddress.Trim();
            var request = new CertificateRequest(
                ServerCertificateSubjectPrefix + commonName,
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") },
                critical: false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
                _authority, true, true));

            var san = new SubjectAlternativeNameBuilder();
            var dnsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost" };
            if (!string.IsNullOrWhiteSpace(Environment.MachineName)) dnsNames.Add(Environment.MachineName);
            try
            {
                var hostName = Dns.GetHostName();
                if (!string.IsNullOrWhiteSpace(hostName)) dnsNames.Add(hostName);
            }
            catch
            {
                // Best effort only.
            }

            foreach (var dnsName in dnsNames) san.AddDnsName(dnsName);
            san.AddIpAddress(IPAddress.Loopback);
            san.AddIpAddress(IPAddress.IPv6Loopback);
            if (IPAddress.TryParse(lanAddress, out var lanIp)) san.AddIpAddress(lanIp);
            request.CertificateExtensions.Add(san.Build());

            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F;
            if (serial.All(b => b == 0)) serial[^1] = 1;

            var now = DateTimeOffset.UtcNow;
            using var signed = request.Create(_authority, now.AddDays(-1), now.AddYears(1), serial);
            using var withKey = signed.CopyWithPrivateKey(rsa);
            var pfx = withKey.Export(X509ContentType.Pfx, (string?)null);
            return X509CertificateLoader.LoadPkcs12(
                pfx,
                (string?)null,
                X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.UserKeySet);
        }
    }

    /// <summary>Returns a fresh public-only certificate instance for the local CA.</summary>
    public X509Certificate2 GetAuthorityCertificate() =>
        X509CertificateLoader.LoadCertificate(_authority.RawData);

    /// <summary>
    /// Installs the public local CA certificate into the current user's Root store so
    /// browsers on this PC trust network chat HTTPS without a warning. Windows may show
    /// a one-time confirmation dialog for the Root store; other devices trust the CA by
    /// downloading it from the network chat /ca.cer endpoint.
    /// </summary>
    public bool EnsureTrustedForCurrentUser(out string error)
    {
        error = "";
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var existing = store.Certificates.Find(X509FindType.FindByThumbprint, _authority.Thumbprint, false);
            if (existing.Count == 0)
            {
                using var publicCertificate = GetAuthorityCertificate();
                store.Add(publicCertificate);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>True when the local CA certificate is already in the current user's Root store.</summary>
    public bool IsTrustedForCurrentUser()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates
                .Find(X509FindType.FindByThumbprint, _authority.Thumbprint, false)
                .Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Undoes <see cref="EnsureTrustedForCurrentUser"/>: removes this CA from the current
    /// user's Root store and deletes its persisted key and public certificate files, so
    /// the CA is no longer trusted and a fresh one is generated and must be trusted again
    /// on the next startup.
    /// </summary>
    public bool ClearForCurrentUser(out string error)
    {
        var trustRemoved = RemoveTrustedCertificates(
            X509FindType.FindByThumbprint, _authority.Thumbprint, out var trustError);
        var filesDeleted = DeleteStoredAuthorityFiles(_storageDirectory, out var fileError);
        error = CombineErrors(trustError, fileError);
        return trustRemoved && filesDeleted;
    }

    /// <summary>
    /// Clears the app's default local CA: removes any Local AI Server local CA certificate
    /// from the current user's Root store and deletes the persisted key/certificate files
    /// under <see cref="DefaultStorageDirectory"/>.
    /// </summary>
    public static bool ClearDefaultForCurrentUser(out string error)
    {
        var trustRemoved = RemoveTrustedCertificates(
            X509FindType.FindBySubjectDistinguishedName, AuthorityDistinguishedName, out var trustError);
        var filesDeleted = DeleteStoredAuthorityFiles(DefaultStorageDirectory, out var fileError);
        error = CombineErrors(trustError, fileError);
        return trustRemoved && filesDeleted;
    }

    private static bool RemoveTrustedCertificates(
        X509FindType findType, string findValue, out string error)
    {
        error = "";
        var success = true;
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var matches = store.Certificates.Find(findType, findValue, validOnly: false);
            foreach (var certificate in matches)
            {
                try
                {
                    store.Remove(certificate);
                }
                catch (Exception ex)
                {
                    error = CombineErrors(error, ex.Message);
                    success = false;
                }
                finally
                {
                    certificate.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            error = CombineErrors(error, ex.Message);
            success = false;
        }

        return success;
    }

    private static bool DeleteStoredAuthorityFiles(string storageDirectory, out string error)
    {
        error = "";
        var success = true;
        foreach (var fileName in new[]
                 {
                     AuthorityKeyFile, AuthorityKeyFile + ".tmp",
                     AuthorityCertificateFile, AuthorityCertificateFile + ".tmp"
                 })
        {
            var path = Path.Combine(storageDirectory, fileName);
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                error = CombineErrors(error, $"{fileName}: {ex.Message}");
                success = false;
            }
        }

        try
        {
            if (Directory.Exists(storageDirectory) &&
                !Directory.EnumerateFileSystemEntries(storageDirectory).Any())
            {
                Directory.Delete(storageDirectory);
            }
        }
        catch (Exception ex)
        {
            error = CombineErrors(error, $"storage folder: {ex.Message}");
            success = false;
        }

        return success;
    }

    private static string CombineErrors(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first)) return second ?? "";
        if (string.IsNullOrWhiteSpace(second)) return first;
        return first + "; " + second;
    }

    public static bool IsTrustedForCurrentUser(string? storageDirectory)
    {
        try
        {
            return LoadOrCreate(storageDirectory).IsTrustedForCurrentUser();
        }
        catch
        {
            return false;
        }
    }

    private static void WriteFileAtomically(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _authority.Dispose();
    }
}
