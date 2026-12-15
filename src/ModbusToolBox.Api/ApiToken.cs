using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ModbusToolBox.Api;

/// <summary>
/// The bearer token every API call needs. Made at first start and kept in a file only the user can read,
/// so another account on the PC (or a web page, which can't set the header) can't drive the tool.
/// </summary>
public static class ApiToken
{
    /// <summary>Tokens shorter than this are refused, so a typo or an empty file can't become the token.</summary>
    public const int MinimumLength = 32;

    /// <summary><c>%LOCALAPPDATA%\ModbusToolBox\api-token</c>.</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModbusToolBox", "api-token");

    /// <summary>
    /// Reads the token from <paramref name="path"/> (default <see cref="DefaultPath"/>), or makes one there if
    /// the file doesn't exist. Throws <see cref="FormatException"/> for a file that holds no usable token.
    /// </summary>
    public static string LoadOrCreate(string? path = null)
    {
        path = Path.GetFullPath(path ?? DefaultPath);
        if (!File.Exists(path))
        {
            try { return Create(path); }
            catch (IOException) when (File.Exists(path)) { } // another process made it first: use theirs
        }
        var token = File.ReadAllText(path).Trim();
        if (token.Length < MinimumLength || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new FormatException($"API token file '{path}' must hold one token of at least {MinimumLength} characters, without spaces.");
        return token;
    }

    /// <summary>Whether a token sent by a client is this one, in time that doesn't depend on where they differ.</summary>
    public static bool Matches(string expected, string? given) =>
        given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));

    /// <summary>32 random bytes, base64url (43 characters).</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Create(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var token = NewToken();
        var bytes = Encoding.ASCII.GetBytes(token + Environment.NewLine);
        if (OperatingSystem.IsWindows())
        {
            // Owner-only from the start, not inherited from the folder, so there is no moment others could read it.
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            using var f = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData | FileSystemRights.ReadPermissions,
                FileShare.None, 4096, FileOptions.None, security);
            f.Write(bytes);
        }
        else
        {
            using var f = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            f.Write(bytes);
        }
        return token;
    }
}
