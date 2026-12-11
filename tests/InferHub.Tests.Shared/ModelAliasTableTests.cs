using InferHub.Shared.Models;

namespace InferHub.Tests;

public class ModelAliasTableTests
{
    private static ModelAliasTable Table(params (string Name, string Model)[] aliases) =>
        ModelAliasTable.From(new ModelAliasOptions { Aliases = [.. aliases.Select(a => new ModelAlias { Name = a.Name, Models = [a.Model] })] });

    [Theory]
    [InlineData("claude-haiku-4-5", "small")]
    [InlineData("claude-haiku-4-6", "haiku")]
    [InlineData("CLAUDE-opus", "any-claude")]
    [InlineData("gpt-5", null)]
    public void AnExactNameWinsThenTheLongestPattern(string asked, string? expected)
    {
        var table = Table(("claude-*", "any-claude"), ("claude-haiku-*", "haiku"), ("claude-haiku-4-5", "small"));

        Assert.Equal(expected, table.Match(asked)?.Single());
    }

    [Fact]
    public void AStarAloneIsEveryName() => Assert.Equal("m", Table(("*", "m")).Match("anything:at-all")!.Single());

    [Fact]
    public void NothingConfiguredMatchesNothing()
    {
        Assert.True(ModelAliasTable.From(new ModelAliasOptions()).IsEmpty);
        Assert.Null(ModelAliasTable.Empty.Match("x"));
    }

    [Fact]
    public void EachMistakeIsNamedByItsKey()
    {
        var problems = new ModelAliasOptions
        {
            Aliases =
            [
                new ModelAlias { Name = " ", Models = ["m"] },
                new ModelAlias { Name = "a*b", Models = ["m"] },
                new ModelAlias { Name = "x", Models = [] },
                new ModelAlias { Name = "X", Models = ["m*"] }
            ]
        }.Problems();

        Assert.Equal(5, problems.Count);
        Assert.Contains(problems, p => p.StartsWith("Models:Aliases:0:Name is empty"));
        Assert.Contains(problems, p => p.Contains("'a*b'"));
        Assert.Contains(problems, p => p.Contains("for 'x' must name at least one model"));
        Assert.Contains(problems, p => p.Contains("'X' is listed twice"));
        Assert.Contains(problems, p => p.Contains("holds 'm*'"));
    }

    [Fact]
    public void AnAnswerThatNamesNoModelIsNotGivenOne()
    {
        Assert.Equal("""{"error":"x"}""", ModelNameJson.SetIfPresent("""{"error":"x"}""", "smart"));
        Assert.Equal("""{"model":"smart","done":true}""", ModelNameJson.SetIfPresent("""{"model":"real","done":true}""", "smart"));
        Assert.Equal("not json", ModelNameJson.Set("not json", "smart"));
    }
}
