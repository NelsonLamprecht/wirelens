using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Wirelens.Core;

/// <summary>
/// A per-user root certificate authority used to issue on-the-fly certificates for
/// HTTPS decryption. The root is generated once per machine/user and stored on disk
/// (encrypted with DPAPI on Windows), never shared or bundled.
/// </summary>
public sealed class CertificateAuthority : IDisposable
{
    private const string RootFileName = "root-ca.bin";
    public const string RootCommonName = "wirelens Root CA";

    private readonly ConcurrentDictionary<string, Lazy<X509Certificate2>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ECDsa _leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly RSA _rootKey;
    private readonly X509SignatureGenerator _signer;

    private CertificateAuthority(X509Certificate2 root, string directory)
    {
        RootCertificate = root;
        Directory = directory;
        _rootKey = root.GetRSAPrivateKey() ?? throw new CryptographicException("Root certificate has no RSA private key.");
        // The leaf key is ECDSA (fast) while the root is RSA (most compatible), so sign explicitly.
        _signer = X509SignatureGenerator.CreateForRSA(_rootKey, RSASignaturePadding.Pkcs1);
    }

    public X509Certificate2 RootCertificate { get; }

    /// <summary>Folder that holds the root key and the exported public certificate.</summary>
    public string Directory { get; }

    /// <summary>Path of the exported public root certificate (DER), for installing on other devices or browsers.</summary>
    public string PublicCertificatePath => Path.Combine(Directory, "wirelensRoot.cer");

    public static CertificateAuthority LoadOrCreate(string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, RootFileName);
        var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;

        X509Certificate2? root = null;
        if (File.Exists(path))
        {
            try
            {
                var pfx = Unprotect(File.ReadAllBytes(path));
                var loaded = X509CertificateLoader.LoadPkcs12(pfx, null, flags);
                if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.Now.AddDays(30))
                {
                    root = loaded;
                }
                else
                {
                    loaded.Dispose();
                }
            }
            catch (CryptographicException)
            {
                // Corrupt or unreadable (e.g. copied from another user); generate a new root below.
            }
        }

        if (root is null)
        {
            var pfx = CreateRootPfx();
            File.WriteAllBytes(path, Protect(pfx));
            root = X509CertificateLoader.LoadPkcs12(pfx, null, flags);
        }

        var ca = new CertificateAuthority(root, directory);
        File.WriteAllBytes(ca.PublicCertificatePath, root.Export(X509ContentType.Cert));
        File.WriteAllText(Path.Combine(directory, "wirelensRoot.pem"), root.ExportCertificatePem());
        return ca;
    }

    private static byte[] CreateRootPfx()
    {
        using var rsa = RSA.Create(2048);
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName(RootCommonName);
        name.AddOrganizationName("wirelens local debugging proxy");

        var request = new CertificateRequest(name.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return cert.Export(X509ContentType.Pkcs12);
    }

    /// <summary>Returns a cached certificate for the host, signed by the root.</summary>
    public X509Certificate2 GetCertificateFor(string host)
    {
        host = host.TrimEnd('.');
        var entry = _cache.GetOrAdd(host, h => new Lazy<X509Certificate2>(() => CreateLeaf(h)));
        try
        {
            return entry.Value;
        }
        catch
        {
            _cache.TryRemove(new KeyValuePair<string, Lazy<X509Certificate2>>(host, entry)); // don't cache failures
            throw;
        }
    }

    private X509Certificate2 CreateLeaf(string host)
    {
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName(host.Length <= 64 ? host : host[..64]);
        var request = new CertificateRequest(name.Build(), _leafKey, HashAlgorithmName.SHA256);

        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            san.AddIpAddress(ip);
        }
        else
        {
            san.AddDnsName(host);
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") /* serverAuth */ }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(RootCertificate, true, false));

        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(397); // browsers reject leaf certificates valid longer than 398 days
        if (notAfter > RootCertificate.NotAfter)
        {
            notAfter = RootCertificate.NotAfter;
        }

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;

        using var signed = request.Create(RootCertificate.SubjectName, _signer, notBefore, notAfter, serial);
        using var withKey = signed.CopyWithPrivateKey(_leafKey);
        // Round-trip through PKCS#12: Windows SChannel cannot use ephemeral in-memory keys for TLS.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>True if the root is in the current user's trusted root store.</summary>
    public bool IsRootTrusted()
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, RootCertificate.Thumbprint, false).Count > 0;
    }

    /// <summary>
    /// Adds the root (public part only) to the current user's trusted roots.
    /// On Windows this shows a system confirmation dialog and throws if the user declines.
    /// </summary>
    public void TrustRoot()
    {
        using var publicOnly = X509CertificateLoader.LoadCertificate(RootCertificate.RawData);
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(publicOnly);
    }

    /// <summary>Removes this and any older wirelens roots from the current user's trusted roots.</summary>
    public int UntrustRoots()
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        int removed = 0;
        foreach (var cert in store.Certificates)
        {
            if (cert.Thumbprint == RootCertificate.Thumbprint ||
                cert.GetNameInfo(X509NameType.SimpleName, false) == RootCommonName)
            {
                store.Remove(cert);
                removed++;
            }
        }
        return removed;
    }

    public void Dispose()
    {
        foreach (var entry in _cache.Values)
        {
            if (entry.IsValueCreated)
            {
                entry.Value.Dispose();
            }
        }
        _cache.Clear();
        _leafKey.Dispose();
        _rootKey.Dispose();
        RootCertificate.Dispose();
    }

    // File format: 1 byte marker (1 = DPAPI-protected, 0 = plain) followed by the PKCS#12 bytes.
    private static byte[] Protect(byte[] data)
    {
        if (OperatingSystem.IsWindows())
        {
            return [1, .. Dpapi.Protect(data)];
        }

        return [0, .. data];
    }

    private static byte[] Unprotect(byte[] file)
    {
        if (file.Length < 2)
        {
            throw new CryptographicException("Root certificate file is empty.");
        }

        if (file[0] == 1)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new CryptographicException("Root certificate was protected on Windows.");
            }

            return Dpapi.Unprotect(file[1..]);
        }
        return file[1..];
    }
}

/// <summary>Windows Data Protection API (per-user encryption) via P/Invoke.</summary>
[SupportedOSPlatform("windows")]
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] data) => Transform(data, protect: true);
    public static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = data.Length, pbData = handle.AddrOfPinnedObject() };
            var output = new DataBlob();
            bool ok = protect
                ? CryptProtectData(ref input, "wirelens Root CA", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output);
            if (!ok)
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            handle.Free();
        }
    }
}
