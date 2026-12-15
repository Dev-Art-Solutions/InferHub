using InferHub.Node.Community;
using InferHub.Node.Configuration;
using InferHub.Shared.Community;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>Phase 175 D3: a community node's account — made once with its key, or named, and never mistyped.</summary>
public sealed class CommunityAccountTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-community-" + Guid.NewGuid().ToString("N"));

    private CommunityAccount Account(bool enabled = true, string? named = null) => new(
        Options.Create(new NodeOptions { DataDirectory = directory, Community = new NodeCommunityOptions { Enabled = enabled, Account = named } }),
        new HostingEnvironment { ContentRootPath = directory },
        NullLogger<CommunityAccount>.Instance);

    [Fact]
    public void TheKeyIsMadeOnceAndTheAccountSurvivesARestart()
    {
        var first = Account();
        var key = File.ReadAllText(first.KeyFile!);
        var second = Account();

        Assert.True(first.Enabled);
        Assert.NotNull(AccountId.Normalize(first.Account));
        Assert.Equal(first.Account, second.Account);
        Assert.Equal(key, File.ReadAllText(second.KeyFile!));
        Assert.Contains("BEGIN PRIVATE KEY", key);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first.KeyFile!));
        }
    }

    [Fact]
    public void ANamedAccountMakesNoKeyAndOffMakesNothing()
    {
        var mine = Account().Account!;
        Directory.Delete(directory, recursive: true);

        var named = Account(named: " " + mine.ToUpperInvariant());
        Assert.Equal(mine, named.Account);
        Assert.Null(named.KeyFile);

        var off = Account(enabled: false);
        Assert.False(off.Enabled);
        Assert.Null(off.Account);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void AMistypedAccountStopsTheStart()
    {
        var validator = new NodeOptionsValidator();
        var good = Account().Account!;
        var typo = good[..^1] + (good[^1] == 'a' ? 'b' : 'a');

        NodeOptions With(string? account, bool enabled = true) => new() { Name = "n", Community = new NodeCommunityOptions { Enabled = enabled, Account = account } };

        Assert.True(validator.Validate(null, With(good)).Succeeded);
        Assert.True(validator.Validate(null, With(null)).Succeeded);
        Assert.Contains("Community:Account", validator.Validate(null, With(typo)).FailureMessage);
        Assert.True(validator.Validate(null, With(typo, enabled: false)).Succeeded);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
