using System.Security.Cryptography;
using System.Text;
using Gruby.Core.Platform;

namespace Gruby.Windows.Security;

/// <summary>Secrets encrypted with Windows DPAPI (current user scope). Only this Windows account can decrypt them.</summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Gruby.v1.secret-store");
    private readonly string _dir;

    public DpapiSecretStore(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
    }

    private string PathFor(string name) => Path.Combine(_dir, string.Concat(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)) + ".bin");

    public string? Get(string name)
    {
        var p = PathFor(name);
        if (!File.Exists(p)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; }
    }

    public void Set(string name, string? value)
    {
        var p = PathFor(name);
        if (value is null) { if (File.Exists(p)) File.Delete(p); return; }
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser);
        var tmp = p + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, p, true);
    }
}
