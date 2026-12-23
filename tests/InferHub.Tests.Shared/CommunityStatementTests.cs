using System.Security.Cryptography;
using InferHub.Shared.Community;

namespace InferHub.Tests;

/// <summary>Phase 182 D1, D2: a statement is signed over its fields, and every account's line reaches its root and no other.</summary>
public sealed class CommunityStatementTests
{
    private static PointsLeaf[] Leaves(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new PointsLeaf($"account-{i:D2}", i * 1_000 - 500, i % 3 == 0 ? 7 : 0))];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(13)]
    public void EveryLineReachesTheRootAndALineWithAnotherNumberDoesNot(int count)
    {
        var leaves = Leaves(count);
        var root = StatementTree.Root(leaves);

        for (var i = 0; i < count; i++)
        {
            var steps = StatementTree.Proof(leaves, i);
            Assert.True(StatementTree.Verify(root, leaves[i], steps));
            Assert.False(StatementTree.Verify(root, leaves[i] with { MicroPoints = leaves[i].MicroPoints + 1 }, steps));
            Assert.False(StatementTree.Verify(root, leaves[i] with { Withdrawn = leaves[i].Withdrawn + 1 }, steps));

            if (count > 1)
            {
                Assert.False(StatementTree.Verify(root, leaves[(i + 1) % count], steps));
            }
        }
    }

    [Fact]
    public void TheRootIsFixedAcrossLanguagesByItsBytes()
    {
        // The vector the Python verifier in deploy/community checks too: change either and both must change.
        var leaves = new[] { new PointsLeaf("a", 5, 0), new PointsLeaf("b", -5, 2), new PointsLeaf("c", 0, 0) };
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("\0inferhub-statement-leaf-v1|1:a|1:5|1:0"u8)), leaves[0].Hash());

        var ab = Convert.ToHexStringLower(SHA256.HashData([1, .. Convert.FromHexString(leaves[0].Hash()), .. Convert.FromHexString(leaves[1].Hash())]));
        var root = Convert.ToHexStringLower(SHA256.HashData([1, .. Convert.FromHexString(ab), .. Convert.FromHexString(leaves[2].Hash())]));
        Assert.Equal(root, StatementTree.Root(leaves));
        Assert.Equal(PointsChain.Genesis, StatementTree.Root([]));
    }

    [Fact]
    public void TheLeavesAreWhatTheEntriesAddUpToWithdrawalsCounted()
    {
        var a = "ih1aaaa";
        var entries = new List<PointsEntry>();
        var head = PointsChain.Genesis;

        void Add(string type, string from, string to, long micro)
        {
            var entry = PointsChain.Seal(entries.Count + 1, DateTimeOffset.UnixEpoch, type, from, to, micro, null, head);
            entries.Add(entry);
            head = entry.Hash;
        }

        Add(PointsEntry.Grant, AccountId.Issuance, a, 10);
        Add(PointsEntry.Withdraw, a, AccountId.Settled, 4);

        var leaves = StatementTree.Leaves(entries);
        Assert.Equal([a, AccountId.Issuance, AccountId.Settled], leaves.Select(l => l.Account)); // ordinal order, as the tree takes them
        Assert.Equal(new PointsLeaf(a, 6, 4), leaves.Single(l => l.Account == a));
        Assert.Equal(new PointsLeaf(AccountId.Settled, 4, 0), leaves.Single(l => l.Account == AccountId.Settled));
        Assert.Equal(0, leaves.Sum(l => l.MicroPoints));
    }

    [Fact]
    public void AStatementIsItsSignaturesAndAChangedFieldIsNot()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var start = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
        var leaves = new[] { new PointsLeaf(AccountId.Issuance, -9, 0), new PointsLeaf("ih1x", 6, 3), new PointsLeaf(AccountId.Settled, 3, 0) };
        var first = PointsStatement.Sign(key, 1, start, start.AddDays(1), 4, new string('a', 64), leaves, start.AddDays(1).AddMinutes(1));

        Assert.True(first.IsSigned());
        Assert.Equal(9, first.Issued);
        Assert.Equal(3, first.Withdrawn);
        Assert.Equal(3, first.Accounts);
        Assert.False((first with { Root = new string('0', 64) }).IsSigned());
        Assert.False((first with { Seq = 5 }).IsSigned());
        Assert.False((first with { End = first.End.AddHours(1) }).IsSigned());

        var second = PointsStatement.Sign(key, 2, first.End, first.End.AddDays(1), 4, first.BookHash, leaves, first.End.AddDays(1));
        Assert.Null(first.Gap(second));
        Assert.Contains("follows statement 1", first.Gap(second with { Number = 3 }));
        Assert.Contains("not where statement 1 ended", first.Gap(second with { Start = first.End.AddHours(1) }));

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Contains("another key", first.Gap(PointsStatement.Sign(other, 2, first.End, first.End.AddDays(1), 4, first.BookHash, leaves, first.End)));
    }
}
