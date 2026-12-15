using System.Security.Cryptography;
using System.Text.Json;
using InferHub.Shared.Community;

namespace InferHub.Tests;

/// <summary>Phase 175 D3, D4: an account is derived from a key and checks itself; an entry fixes everything before it.</summary>
public sealed class CommunityPointsTests
{
    private static string NewAccount()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void AnAccountIsItsKeysAndReadsBack()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var account = AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());

        Assert.StartsWith("ih1", account);
        Assert.Equal(42, account.Length);
        Assert.Equal(account, AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo()));
        Assert.Equal(account, AccountId.Normalize("  " + account.ToUpperInvariant() + " "));
        Assert.NotEqual(account, NewAccount());
    }

    [Fact]
    public void OneWrongCharacterAnywhereIsNotAnAccount()
    {
        var account = NewAccount();

        for (var i = 0; i < account.Length; i++)
        {
            var typo = account.ToCharArray();
            typo[i] = typo[i] == 'a' ? 'b' : 'a';
            Assert.Null(AccountId.Normalize(new string(typo)));
        }

        Assert.Null(AccountId.Normalize(null));
        Assert.Null(AccountId.Normalize(""));
        Assert.Null(AccountId.Normalize(account[..^1]));
        Assert.Null(AccountId.Normalize(AccountId.Issuance));
    }

    [Fact]
    public void AnEntryReadBackFromJsonStillHasItsHash()
    {
        // Sub-millisecond time must not make the written entry differ from the hashed one.
        var at = new DateTimeOffset(2026, 12, 16, 10, 0, 0, 123, TimeSpan.Zero).AddTicks(4567);
        var entry = PointsChain.Seal(1, at, PointsEntry.Earn, AccountId.Issuance, NewAccount(), 1_250_000,
            new PointsWork("llama3.1:8b", "chat", 2, 100, 300), PointsChain.Genesis);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var back = JsonSerializer.Deserialize<PointsEntry>(JsonSerializer.Serialize(entry, web), web)!;

        Assert.Equal(entry, back);
        Assert.Null(PointsChain.Problem(back, 0, PointsChain.Genesis));
    }

    [Fact]
    public void AnyChangedFieldOrMissingEntryIsFound()
    {
        var first = PointsChain.Seal(1, DateTimeOffset.UtcNow, PointsEntry.Earn, AccountId.Issuance, NewAccount(), 500, new PointsWork("m", "chat", 1, 2, 3), PointsChain.Genesis);
        var second = PointsChain.Seal(2, DateTimeOffset.UtcNow, PointsEntry.Earn, AccountId.Issuance, NewAccount(), 700, null, first.Hash);

        Assert.Null(PointsChain.Problem(second, 1, first.Hash));

        PointsEntry[] changed =
        [
            first with { MicroPoints = 501 },
            first with { To = NewAccount() },
            first with { From = NewAccount() },
            first with { At = first.At.AddSeconds(1) },
            first with { Work = first.Work! with { Model = "n" } },
            first with { Work = first.Work! with { GeneratedTokens = 4 } },
            first with { Work = null }
        ];

        Assert.All(changed, entry => Assert.Contains("changed after it was written", PointsChain.Problem(entry, 0, PointsChain.Genesis)));
        Assert.NotNull(PointsChain.Problem(second, 0, PointsChain.Genesis));
        Assert.NotNull(PointsChain.Problem(second with { Previous = PointsChain.Genesis }, 1, first.Hash));

        // Resealed after the change, it is a good entry — that the next one does not follow.
        var rewritten = PointsChain.Seal(1, first.At, first.Type, first.From, first.To, 999, first.Work, first.Previous);
        Assert.Null(PointsChain.Problem(rewritten, 0, PointsChain.Genesis));
        Assert.NotNull(PointsChain.Problem(second, 1, rewritten.Hash));
    }
}
