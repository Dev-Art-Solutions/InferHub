using InferHub.Shared.Fit;

namespace InferHub.Tests;

/// <summary>
/// Phase 137 D4: how llama.cpp divides layers over devices for a tensor split with every layer offloaded — the cumulative,
/// normalized split, layer <c>il</c> of <c>n</c> (the output layer is <c>il = n</c>) on the first device whose share exceeds
/// <c>il / (n + 1)</c>.
/// </summary>
public sealed class ShardLayersTests
{
    [Fact]
    public void ThreeEqualWorkersTakeElevenElevenAndTenLayersAndTheLastTakesTheOutput()
    {
        // Llama 3.1 8B: 32 blocks. Shares 1/3, 2/3, 1 against il/33.
        var split = ShardLayers.Split(32, [3072, 3072, 3072]);

        Assert.Equal([(0, 11, false), (11, 11, false), (22, 10, true)], split);
        Assert.Equal(32, split.Sum(s => s.Count));
    }

    [Fact]
    public void LayersFollowTheWeights()
    {
        // Shares 0.25, 0.5, 1: il/33 < 0.25 → 0–8, < 0.5 → 9–16, the rest and the output on the third.
        Assert.Equal([(0, 9, false), (9, 8, false), (17, 15, true)], ShardLayers.Split(32, [3072, 3072, 6144]));
    }

    [Fact]
    public void ATinyShareCanHoldNoLayerAtAllAndNothingIsSplitWithoutLayersOrWorkers()
    {
        var split = ShardLayers.Split(4, [1000, 1, 1000]);

        Assert.Equal(0, split[1].Count);
        Assert.Equal(4, split.Sum(s => s.Count));
        Assert.Empty(ShardLayers.Split(0, [1, 1]));
        Assert.Empty(ShardLayers.Split(32, []));
    }
    /// <summary>llama.cpp's loader, written out independently: layers below <c>n + 1 - ngl</c> on the host, the rest by
    /// <c>upper_bound</c> over the normalized cumulative split of <c>(il - start) / act</c>.</summary>
    private static int[] Loader(int layers, int ngl, IReadOnlyList<long> split)
    {
        var start = Math.Max(layers + 1 - ngl, 0);
        var act = Math.Min(ngl, layers + 1);
        var total = (double)split.Sum();
        var cumulative = split.Select((_, i) => (float)(split.Take(i + 1).Sum() / total)).ToArray();
        return Enumerable.Range(0, layers + 1)
            .Select(il => il < start ? -1 : Array.FindIndex(cumulative, c => c > (float)(il - start) / act) is var d and >= 0 ? d : split.Count - 1)
            .ToArray();
    }

    [Theory]
    [InlineData(24, 2, new long[] { 4096, 2048 })]
    [InlineData(32, 1, new long[] { 3072, 3072, 3072 })]
    [InlineData(32, 4, new long[] { 8192, 1024 })]
    [InlineData(80, 3, new long[] { 18000, 18000, 18000 })]
    public void WithTheEndsAtHomeTheLoaderPutsTheFirstLayersOnTheHostTheMiddleOnTheMembersAndTheLastOnTheHeadsWorker(int layers, int ends, long[] members)
    {
        // Phase 181 D1: what the head tells llama.cpp, checked against llama.cpp's own rule — not against HomeEnds itself.
        var home = ShardLayers.HomeEnds(layers, ends, members)!;
        var placed = Loader(layers, home.GpuLayers, home.TensorSplit);
        var own = members.Length;

        Assert.All(placed.Take(ends), d => Assert.Equal(-1, d));                         // the head's CPU
        Assert.All(placed.Skip(layers - ends), d => Assert.Equal(own, d));                // the head's worker, the output included
        Assert.All(placed.Skip(ends).Take(layers - 2 * ends), d => Assert.InRange(d, 0, own - 1));
        for (var m = 0; m < members.Length; m++)
        {
            Assert.Equal(home.Members[m].Count, placed.Count(d => d == m));
            Assert.Equal(home.Members[m].First, Array.IndexOf(placed, m));
        }

        Assert.Equal(layers - ends, home.LastFirst);
    }

    [Fact]
    public void TheMiddleFollowsTheMembersWeightsAndAModelTooSmallForBothEndsIsNoSplit()
    {
        var home = ShardLayers.HomeEnds(24, 2, [4096, 2048])!;
        Assert.Equal([(2, 13), (15, 7)], home.Members);
        Assert.Equal(23, home.GpuLayers);
        Assert.Equal([13L, 7L, 3L], home.TensorSplit);

        Assert.Null(ShardLayers.HomeEnds(4, 2, [1]));          // nothing left in the middle
        Assert.Null(ShardLayers.HomeEnds(6, 2, [1, 1, 1]));    // two middle layers, three members
        Assert.Null(ShardLayers.HomeEnds(32, 0, [1]));
        Assert.Equal([(1, 1), (2, 1), (3, 1)], ShardLayers.HomeEnds(5, 1, [1, 1000, 1])!.Members);   // one each, always
    }
}
