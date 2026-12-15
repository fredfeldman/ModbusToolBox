using System.Security.AccessControl;
using System.Security.Principal;
using ModbusToolBox.Api;

namespace ModbusToolBox.Api.Tests;

public sealed class ApiTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbtb-api-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Makes_a_token_once_and_then_reuses_it()
    {
        var path = Path.Combine(_dir, "sub", "api-token");
        var first = ApiToken.LoadOrCreate(path);
        Assert.Equal(43, first.Length);
        Assert.Matches("^[A-Za-z0-9_-]+$", first);
        Assert.Equal(first, ApiToken.LoadOrCreate(path));
        Assert.NotEqual(first, ApiToken.NewToken());
    }

    [Fact]
    public void Takes_a_token_written_by_hand_and_refuses_a_short_one()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "token.txt");
        var token = new string('k', 40);
        File.WriteAllText(path, "  " + token + "\r\n");
        Assert.Equal(token, ApiToken.LoadOrCreate(path));

        File.WriteAllText(path, "short");
        Assert.Throws<FormatException>(() => ApiToken.LoadOrCreate(path));
        File.WriteAllText(path, "");
        Assert.Throws<FormatException>(() => ApiToken.LoadOrCreate(path));
        File.WriteAllText(path, new string('a', 20) + " " + new string('b', 20));
        Assert.Throws<FormatException>(() => ApiToken.LoadOrCreate(path));
    }

    [Fact]
    public void Compares_tokens_exactly()
    {
        var token = ApiToken.NewToken();
        Assert.True(ApiToken.Matches(token, token));
        Assert.False(ApiToken.Matches(token, token[..^1]));
        Assert.False(ApiToken.Matches(token, token.ToUpperInvariant() == token ? token + "x" : token.ToUpperInvariant()));
        Assert.False(ApiToken.Matches(token, null));
        Assert.False(ApiToken.Matches(token, ""));
    }

    [Fact]
    public void Token_file_is_readable_only_by_its_owner()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "api-token");
        ApiToken.LoadOrCreate(path);

        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var me = WindowsIdentity.GetCurrent().User!;
        Assert.NotEmpty(rules);
        foreach (var rule in rules) Assert.Equal(me, rule.IdentityReference);
    }
}
