using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Contracts;
using InferHub.Shared.Jobs;

namespace InferHub.Tests;

/// <summary>
/// Phase 159. What a caller sees of a job, written once for the hub and a solo node: the submit body, the answer in both
/// dialects, the error shape. The hosts' routes are tested where they run (<c>TextJobMeshTests</c>, <c>SoloTextJobTests</c>).
/// </summary>
public class TextJobWireTests
{
    [Fact]
    public void AnOllamaSubmitIsTakenAsWrittenWithStreamOn()
    {
        var (submission, error) = TextJobWire.ParseSubmit(
            Body("""{"request":{"model":"llama3","messages":[{"role":"user","content":"hi"}],"stream":false}}"""), null);

        Assert.Null(error);
        Assert.Equal(("chat", "ollama", "llama3"), (submission!.Kind, submission.Dialect, submission.Model));
        Assert.True(JsonNode.Parse(submission.RawJson)!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public void AnOpenAiSubmitIsTranslatedOnceAtTheEdge()
    {
        var (submission, error) = TextJobWire.ParseSubmit(
            Body("""{"kind":"chat.completions","request":{"model":"llama3","messages":[{"role":"user","content":"hi"}],"max_tokens":7}}"""),
            TextJobDialect.OpenAi);

        Assert.Null(error);
        Assert.Equal("chat", submission!.Kind);
        Assert.Equal(7, JsonNode.Parse(submission.RawJson)!["options"]!["num_predict"]!.GetValue<int>());

        var (completion, _) = TextJobWire.ParseSubmit(Body("""{"dialect":"openai","request":{"model":"llama3","prompt":"x"}}"""), null);
        Assert.Equal(("generate", "openai"), (completion!.Kind, completion.Dialect));
    }

    [Theory]
    [InlineData("""{"model":"llama3"}""", 400, null)]
    [InlineData("""{"kind":"embed","request":{"model":"llama3"}}""", 400, null)]
    [InlineData("""{"request":{"messages":[]}}""", 400, "model_required")]
    [InlineData("""{"dialect":"anthropic","request":{"model":"llama3"}}""", 400, null)]
    public void WhatIsNotAJobIsRefusedWithAReason(string body, int status, string? code)
    {
        var (submission, error) = TextJobWire.ParseSubmit(Body(body), null);

        Assert.Null(submission);
        Assert.Equal(status, error!.Status);
        Assert.Equal(code, error.Code);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void AnOpenAiAnswerIsAChatCompletionWithNoReasonUntilItIsDone()
    {
        var job = new TextJob(Guid.NewGuid(), "c", "chat", "llama3", DateTimeOffset.UtcNow, TextJobDialect.OpenAi);
        job.Dispatched("n", "node", DateTimeOffset.UtcNow);
        job.Accept(new InferenceChunk(job.Id, """{"message":{"role":"assistant","content":"Hel"},"done":false}""", false), DateTimeOffset.UtcNow);

        using (var partial = JsonDocument.Parse(TextJobWire.Answer(job, finished: false)))
        {
            Assert.Equal("chat.completion", partial.RootElement.GetProperty("object").GetString());
            Assert.Equal("Hel", partial.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
            Assert.Equal(JsonValueKind.Null, partial.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").ValueKind);
        }

        job.Accept(new InferenceChunk(job.Id, """{"message":{"role":"assistant","content":"lo"},"done":true,"done_reason":"stop"}""", true), DateTimeOffset.UtcNow);
        job.Finish(TextJobStatus.Succeeded, DateTimeOffset.UtcNow);

        using var done = JsonDocument.Parse(TextJobWire.Answer(job, finished: true));
        Assert.Equal("chatcmpl-" + job.Id.ToString("N"), done.RootElement.GetProperty("id").GetString());
        Assert.Equal("Hello", done.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("stop", done.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
    }

    [Fact]
    public void AnErrorIsTheRoutesShape()
    {
        Assert.Equal("""{"error":"gone"}""", JsonSerializer.Serialize(TextJobWire.ErrorBody(404, "gone", null)));

        using var openAi = JsonDocument.Parse(JsonSerializer.Serialize(
            TextJobWire.ErrorBody(429, "slow down", TextJobDialect.OpenAi), TextJobWire.OpenAiJson));
        var error = openAi.RootElement.GetProperty("error");
        Assert.Equal("rate_limit_error", error.GetProperty("type").GetString());
        Assert.Equal("rate_limit_exceeded", error.GetProperty("code").GetString());
    }

    [Fact]
    public void TheStatusNeverCarriesTheRequestOrTheAnswer()
    {
        var job = new TextJob(Guid.NewGuid(), "c", "chat", "llama3", DateTimeOffset.UtcNow);
        job.Accept(new InferenceChunk(job.Id, """{"message":{"role":"assistant","content":"the secret answer"},"done":true}""", true), DateTimeOffset.UtcNow);
        job.Finish(TextJobStatus.Succeeded, DateTimeOffset.UtcNow);

        Assert.DoesNotContain("secret answer", JsonSerializer.Serialize(TextJobWire.Describe(job, withClient: true)));
    }

    private static JsonObject Body(string json) => (JsonObject)JsonNode.Parse(json)!;
}
