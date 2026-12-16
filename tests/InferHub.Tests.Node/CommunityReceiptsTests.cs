using System.Security.Cryptography;
using InferHub.Node.Community;
using InferHub.Node.Configuration;
using InferHub.Shared.Community;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>Phase 176 D5: a node keeps its coordinator's last receipt, and both sides of every contradiction.</summary>
public sealed class CommunityReceiptsTests : IDisposable
{
    private const string Hub = "https://hub.example/";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-receipts-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string account = NewAccount();

    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    private CommunityReceipts Receipts() => new(
        Options.Create(new NodeOptions { DataDirectory = directory, Community = new NodeCommunityOptions { Enabled = true } }),
        new HostingEnvironment { ContentRootPath = directory },
        NullLogger<CommunityReceipts>.Instance);

    private PointsReceipt Sign(long points, long seq, char hash, long known = 0, char at = '0', string? whose = null) =>
        PointsReceipt.Sign(key, whose ?? account, points, seq, new string(hash, 64), DateTimeOffset.UtcNow, known, new string(at, 64));

    [Fact]
    public void TheLastOneIsKeptAcrossARestartAndAContradictionWithBothItsSides()
    {
        var receipts = Receipts();
        Assert.Null(receipts.Of(Hub, account));
        Assert.True(receipts.Take(Hub, account, Sign(1_000, 4, 'a')));
        Assert.True(receipts.Take(Hub, account, Sign(2_000, 9, 'b', known: 4, at: 'a')));
        Assert.Empty(receipts.Of(Hub, account)!.Disputes);

        var again = Receipts();
        Assert.Equal((2_000L, 9L), (again.Of(Hub, account)!.Receipt.MicroPoints, again.Of(Hub, account)!.Receipt.Seq));

        var other = Sign(500, 11, 'd', known: 9, at: 'c');
        Assert.True(again.Take(Hub, account, other));
        // It goes on from the new one, so one rewritten book is one dispute.
        Assert.True(again.Take(Hub, account, Sign(700, 12, 'e', known: 11, at: 'd')));

        var held = Receipts().Of(Hub, account)!;
        var dispute = Assert.Single(held.Disputes);
        Assert.Equal(700, held.Receipt.MicroPoints);
        Assert.Contains("changed at or before entry 9", dispute.Problem);
        Assert.Equal(2_000, dispute.Held.MicroPoints);
        Assert.Equal(other, dispute.Got);
        Assert.True(dispute.Held.IsSigned() && dispute.Got.IsSigned());
    }

    [Fact]
    public void CoordinatorsAndAccountsAreKeptApartAndWhatIsNotSignedIsNotAReceipt()
    {
        var receipts = Receipts();
        var second = NewAccount();
        receipts.Take(Hub, account, Sign(1_000, 4, 'a'));
        receipts.Take("https://other.example/", account, Sign(3_000, 2, 'x'));
        receipts.Take(Hub, second, Sign(7_000, 5, 'y', whose: second));

        Assert.Equal(1_000, receipts.Of(Hub, account)!.Receipt.MicroPoints);
        Assert.Equal(7_000, receipts.Of(Hub, second)!.Receipt.MicroPoints);

        Assert.False(receipts.Take(Hub, account, Sign(9_000, 6, 'b', known: 4, at: 'a') with { MicroPoints = 9_001 }));
        Assert.False(receipts.Take(Hub, account, Sign(9_000, 6, 'b', whose: second)));
        Assert.Equal(1_000, receipts.Of(Hub, account)!.Receipt.MicroPoints);
    }

    [Fact]
    public void AFileThatCannotBeReadIsSetAsideAndNotLost()
    {
        Receipts().Take(Hub, account, Sign(1_000, 4, 'a'));
        var file = Path.Combine(directory, "community", CommunityReceipts.FileName);
        File.WriteAllText(file, File.ReadAllText(file)[..50]);

        var receipts = Receipts();
        Assert.Null(receipts.Of(Hub, account));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.unreadable-*"));
        Assert.True(receipts.Take(Hub, account, Sign(1_000, 4, 'a')));
    }

    public void Dispose()
    {
        key.Dispose();

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
