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
    public void TheHashIsTheDocumentedOneSoABookCanBeReadInAnyLanguage()
    {
        // Computed outside .NET: SHA-256 of "inferhub-points-v1" and each field as |bytes:value.
        var entry = PointsChain.Seal(1, DateTimeOffset.FromUnixTimeMilliseconds(1765879200123), PointsEntry.Earn, AccountId.Issuance,
            "ih1" + new string('a', 39), 1_250_000, new PointsWork("модел:8b", "chat", 2, 100, 300), PointsChain.Genesis);

        Assert.Equal("3d02e2ccfacf27edc37ababa47c73d59146a04ff49af169c3438c1f7b3911e7d", entry.Hash);
    }

    [Fact]
    public void AReceiptIsGoodOnlyAsItWasSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var hash = new string('a', 64);
        var receipt = PointsReceipt.Sign(key, NewAccount(), 5_000, 7, hash, DateTimeOffset.UtcNow.AddTicks(1234), 3, hash);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var back = JsonSerializer.Deserialize<PointsReceipt>(JsonSerializer.Serialize(receipt, web), web)!;

        Assert.Equal(receipt, back);
        Assert.True(back.IsSigned());

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        PointsReceipt[] changed =
        [
            receipt with { MicroPoints = 5_001 },
            receipt with { Account = NewAccount() },
            receipt with { Seq = 8 },
            receipt with { Hash = new string('b', 64) },
            receipt with { At = receipt.At.AddSeconds(1) },
            receipt with { KnownSeq = 4 },
            receipt with { KnownHash = null },
            receipt with { Key = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo()) },
            receipt with { Key = "not a key" },
            receipt with { Key = null! },
            receipt with { Signature = "" }
        ];

        Assert.All(changed, r => Assert.False(r.IsSigned()));
    }

    [Fact]
    public void TheNextReceiptRepeatsWhatTheLastOneFixedOrContradictsIt()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var account = NewAccount();
        string Hash(char c) => new(c, 64);
        PointsReceipt Sign(long points, long seq, char hash, long known, char? at, ECDsa? by = null) =>
            PointsReceipt.Sign(by ?? key, account, points, seq, Hash(hash), DateTimeOffset.UtcNow, known, at is { } c ? Hash(c) : null);

        var held = Sign(5_000, 7, 'a', 0, '0');

        Assert.Null(held.Contradiction(Sign(9_000, 12, 'b', 7, 'a')));
        Assert.Null(held.Contradiction(Sign(5_000, 7, 'a', 7, 'a')));
        Assert.Null(held.Contradiction(Sign(1_000, 12, 'b', 7, 'a'))); // points can be spent one day; the book is what must hold

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Contains("another key", held.Contradiction(Sign(9_000, 12, 'b', 7, 'a', other)));
        Assert.Contains("no longer has entry 7", held.Contradiction(Sign(0, 2, 'b', 7, null)));
        Assert.Contains("changed at or before entry 7", held.Contradiction(Sign(9_000, 12, 'b', 7, 'c')));
        Assert.Contains("asked about entry 7", held.Contradiction(Sign(9_000, 12, 'b', 3, 'a')));
        Assert.Contains("another balance", held.Contradiction(Sign(4_000, 7, 'a', 7, 'a')));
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
