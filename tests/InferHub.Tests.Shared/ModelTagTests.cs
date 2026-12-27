using InferHub.Shared.Models;

namespace InferHub.Tests;

/// <summary>Phase 185: a name with no tag is its <c>:latest</c>, and nothing else is.</summary>
public class ModelTagTests
{
    [Theory]
    [InlineData("nomic-embed-text", "nomic-embed-text:latest")]
    [InlineData("nomic-embed-text:latest", "nomic-embed-text")]
    [InlineData("nomic-embed-text:LATEST", "nomic-embed-text")]
    [InlineData(" llama3 ", "llama3:latest")]
    [InlineData("hf.co/org/model", "hf.co/org/model:latest")]
    [InlineData("localhost:5000/org/model", "localhost:5000/org/model:latest")]
    [InlineData("qwen3:8b", null)]
    [InlineData(":latest", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void TheOtherSpelling(string? name, string? twin) => Assert.Equal(twin, ModelTag.Twin(name));

    [Theory]
    [InlineData("llama3", "LLAMA3:latest", true)]
    [InlineData("llama3:latest", " llama3", true)]
    [InlineData("llama3", "llama3", true)]
    [InlineData("llama3", "llama3:8b", false)]
    [InlineData("llama3:8b", "llama3:latest", false)]
    [InlineData(null, null, false)]
    [InlineData("", ":latest", false)]
    public void OneModelOrTwo(string? a, string? b, bool same)
    {
        Assert.Equal(same, ModelTag.Same(a, b));
        Assert.Equal(same, ModelTag.Same(b, a));
    }
}
