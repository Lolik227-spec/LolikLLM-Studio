using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using LolikBackend.Storage;

namespace LolikBackend.Proxy;

/// <summary>
/// Owns the public API key: generated locally, 32 random bytes rendered as hex with
/// the sk-lolik- prefix, stored at %LOCALAPPDATA%\LolikLLM\apikey.txt.
/// </summary>
public sealed class ApiKeyStore
{
    private const string Prefix = "sk-lolik-";
    private readonly object _lock = new();
    private readonly Logging.LogHub _log;
    private string _key;

    public ApiKeyStore(SettingsStore settings, Logging.LogHub log)
    {
        _log = log;
        AppPaths.EnsureCreated();
        _key = LoadFromDisk();
        if (_key.Length == 0)
        {
            if (settings.Snapshot().AutoGenerateApiKey) _key = GenerateAndPersist();
            else _key = "";
        }
        else
        {
            // Tighten permissions on a key file created by an older build.
            RestrictToCurrentUser(AppPaths.ApiKeyFile);
        }
    }

    public string? Key
    {
        get { lock (_lock) return _key.Length == 0 ? null : _key; }
    }

    public bool HasKey { get { lock (_lock) return _key.Length > 0; } }

    public string Masked
    {
        get
        {
            lock (_lock)
            {
                if (_key.Length == 0) return "";
                var tail = _key.Length >= 4 ? _key[^4..] : _key;
                return $"{Prefix}…{tail}";
            }
        }
    }

    public string Rotate()
    {
        lock (_lock)
        {
            _key = GenerateAndPersist();
            _log.Info("backend", "Public API key rotated.");
            return _key;
        }
    }

    public void Set(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("API key must not be empty.");
        lock (_lock)
        {
            _key = key.Trim();
            Persist(_key);
        }
        _log.Info("backend", "Public API key updated.");
    }

    public bool Validate(string? provided)
    {
        if (string.IsNullOrEmpty(provided)) return false;
        string expected;
        lock (_lock) expected = _key;
        if (expected.Length == 0) return false;

        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static string NewKey()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Prefix + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private string GenerateAndPersist()
    {
        var key = NewKey();
        Persist(key);
        _log.Info("backend", "Generated a new public API key.");
        return key;
    }

    private static void Persist(string key)
    {
        Directory.CreateDirectory(AppPaths.Root);
        var tmp = AppPaths.ApiKeyFile + ".tmp";
        File.WriteAllText(tmp, key);
        RestrictToCurrentUser(tmp);
        File.Move(tmp, AppPaths.ApiKeyFile, overwrite: true);
        RestrictToCurrentUser(AppPaths.ApiKeyFile);
    }

    /// <summary>
    /// The key file is readable only by the account running the backend (no inherited
    /// Users/Everyone ACEs). Failure to tighten the ACL is non-fatal but leaves the file
    /// under the user-profile directory, which is already per-user.
    /// </summary>
    private static void RestrictToCurrentUser(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var user = WindowsIdentity.GetCurrent().User;
                if (user is null) return;

                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    user,
                    FileSystemRights.FullControl,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // Best effort: not every file system supports ACLs.
        }
    }

    private static string LoadFromDisk()
    {
        try
        {
            if (!File.Exists(AppPaths.ApiKeyFile)) return "";
            return File.ReadAllText(AppPaths.ApiKeyFile).Trim();
        }
        catch
        {
            return "";
        }
    }
}
