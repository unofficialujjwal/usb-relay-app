using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace UUUsbRedirector.Core;

internal static class Storage
{
    public static string Root { get; } = FindRoot();
    private static string UserDirectory => !OperatingSystem.IsWindows() ? Environment.UserName : System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
    public static string Data { get; } = Make(Path.Combine("data", UserDirectory));
    public static string Logs { get; } = Make(Path.Combine("logs", UserDirectory));
    private static string FindRoot()
    {
        var candidates = new List<string>();
        var explicitRoot = Environment.GetEnvironmentVariable("UU_USB_HOME");
        // The installed application is elevated: an environment variable that any program of the user can set
        // must not redirect its files. The override is for development builds and tests.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var installed = programFiles.Length > 0 && AppContext.BaseDirectory.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!installed && !string.IsNullOrWhiteSpace(explicitRoot)) candidates.Add(explicitRoot);
        // Development layout on the build PCs only. Never create this folder on other PCs.
        const string developmentRoot = @"D:\UU USB Redirector";
        if (Directory.Exists(Path.Combine(developmentRoot, "data"))) candidates.Add(developmentRoot);
        candidates.Add(AppContext.BaseDirectory);
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UU USB Redirector"));
        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(candidate, "data"));
                var probe = Path.Combine(candidate, "data", Guid.NewGuid() + ".probe");
                File.WriteAllText(probe, ""); File.Delete(probe);
                return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        throw new IOException("A writable application data directory could not be created.");
    }
    private static string Make(string name) { var path = Path.Combine(Root, name); Directory.CreateDirectory(path); return path; }

    public static (X509Certificate2 Certificate, string Token) LoadIdentity()
    {
        var path = Path.Combine(Data, "identity.dpapi");
        if (File.Exists(path))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Identity>(Dpapi.Transform(File.ReadAllBytes(path), false))
                    ?? throw new CryptographicException("Cannot read the application identity.");
                var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(saved.Pfx), null, X509KeyStorageFlags.UserKeySet);
                if (certificate.NotAfter > DateTime.Now.AddDays(30)) return (certificate, saved.Token);
                certificate.Dispose(); // Nearly expired. Invitations and codes carry the new pin automatically.
            }
            catch (Exception ex) when (ex is CryptographicException or System.ComponentModel.Win32Exception or JsonException or FormatException or ArgumentNullException) { }
            // A Windows password reset or a copied profile makes DPAPI data unreadable. The application must still
            // start: keep the old file for inspection and create a new identity. No long-term trust depends on it.
            File.Move(path, path + ".old", true);
        }
        using var key = RSA.Create(3072);
        var request = new CertificateRequest("CN=UU USB Redirector", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usages = new OidCollection { new("1.3.6.1.5.5.7.3.1") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(3));
        var pfx = generated.Export(X509ContentType.Pfx);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var protectedBytes = Dpapi.Transform(JsonSerializer.SerializeToUtf8Bytes(new Identity(Convert.ToBase64String(pfx), token)), true);
        File.WriteAllBytes(path + ".tmp", protectedBytes); File.Move(path + ".tmp", path, false);
        // Windows Schannel requires a CNG/CSP key handle; an ephemeral PKCS#12 import cannot serve TLS.
        // Omitting PersistKeySet lets Windows remove the temporary user key when the certificate is disposed.
        return (X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet), token);
    }
    // Bindings survive a crash or power loss. Remember the ones this app created so the next start can remove them.
    private static string BindingsFile => Path.Combine(Data, "session-bindings.json");
    public static string[] LoadBindings()
    {
        try
        {
            return File.Exists(BindingsFile)
                ? (JsonSerializer.Deserialize<string[]>(File.ReadAllText(BindingsFile)) ?? []).Where(g => Guid.TryParse(g, out _)).ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
    public static void SaveBindings(IEnumerable<string> guids)
    {
        try { File.WriteAllText(BindingsFile, JsonSerializer.Serialize(guids.ToArray())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private sealed record Identity(string Pfx, string Token);
}

internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    public static byte[] Transform(byte[] bytes, bool protect)
    {
        var input = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            Blob output;
            var ok = protect ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }
}
