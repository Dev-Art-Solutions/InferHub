using System.Text.Json;
using InferHub.Shared.Gemini;
using InferHub.Shared.Ollama;

namespace InferHub.Tests;

/// <summary>Phase 170: Google's Gemini API in, Ollama's chat out, and back — the pure half both hosts share.</summary>
public class GenerateContentDialectTests
{
    private static JsonElement Ollama(string body, string model = "llama3", bool stream = false)
        => JsonDocument.Parse(GenerateContentTranslator.ToOllamaChat(body, model, stream).OllamaJson).RootElement;

    private static ChatResponse Chat(string json) => JsonSerializer.Deserialize<ChatResponse>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Theory]
    [InlineData("qwen2.5:0.5b:generateContent", "qwen2.5:0.5b", "generateContent")]
    [InlineData("llama3:streamGenerateContent", "llama3", "streamGenerateContent")]
    [InlineData("hf.co/org/repo:Q4_K_M:embedContent", "hf.co/org/repo:Q4_K_M", "embedContent")]
    // D1: a colon whose tail is not a method is part of an Ollama name, so a GET reads the model.
    [InlineData("qwen2.5:0.5b", "qwen2.5:0.5b", null)]
    [InlineData("qwen2.5%3A0.5b%3AgenerateContent", "qwen2.5:0.5b", "generateContent")]
    public void ThePathSplitsAtTheLastColonOnlyWhenItNamesAMethod(string rest, string model, string? method)
        => Assert.Equal((model, method), GenerateContentTranslator.SplitPath(rest));

    [Fact]
    public void ContentsBecomeOllamaMessagesWithTheSystemInstructionFirst()
    {
        var root = Ollama("""
            {"systemInstruction":{"parts":[{"text":"Be terse."}]},
             "contents":[{"role":"user","parts":[{"text":"2+2?"}]},{"role":"model","parts":[{"text":"4"}]},{"parts":[{"text":"3+3?"}]}]}
            """);

        var messages = root.GetProperty("messages");
        Assert.Equal(["system", "user", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("Be terse.", messages[0].GetProperty("content").GetString());
        Assert.Equal("3+3?", messages[3].GetProperty("content").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public void GenerationConfigBecomesOllamaOptions()
    {
        var options = Ollama("""
            {"contents":[{"parts":[{"text":"x"}]}],
             "generationConfig":{"temperature":0.2,"topP":0.9,"topK":40,"seed":7,"maxOutputTokens":128,"stopSequences":["END"],
                                 "presencePenalty":0.1,"frequencyPenalty":0.3}}
            """).GetProperty("options");

        Assert.Equal(0.2, options.GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, options.GetProperty("top_p").GetDouble());
        Assert.Equal(40, options.GetProperty("top_k").GetInt32());
        Assert.Equal(7, options.GetProperty("seed").GetInt32());
        Assert.Equal(128, options.GetProperty("num_predict").GetInt32());
        Assert.Equal("END", options.GetProperty("stop")[0].GetString());
        Assert.Equal(0.1, options.GetProperty("presence_penalty").GetDouble());
        Assert.Equal(0.3, options.GetProperty("frequency_penalty").GetDouble());
    }

    /// <summary>
    /// D1, found live: google-genai 3.9 sends <c>inline_data.mime_type</c> inside a part it otherwise camel-cases, and
    /// Google's proto3 JSON takes either spelling. Reading only one refused a picture the SDK sent correctly.
    /// </summary>
    [Fact]
    public void EitherSpellingOfAFieldIsRead()
    {
        var root = Ollama("""
            {"contents":[{"role":"user","parts":[{"inline_data":{"mime_type":"image/png","data":"iVBORw0KGgo="}},{"text":"What is this?"}]}],
             "generation_config":{"max_output_tokens":9},"system_instruction":{"parts":[{"text":"S"}]}}
            """);

        var user = root.GetProperty("messages")[1];
        Assert.Equal("iVBORw0KGgo=", user.GetProperty("images")[0].GetString());
        Assert.Equal(9, root.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal("S", root.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public void AFunctionCallAndItsResponseBecomeAnOllamaToolRoundTrip()
    {
        var messages = Ollama("""
            {"contents":[
              {"role":"user","parts":[{"text":"Weather in Sofia?"}]},
              {"role":"model","parts":[{"functionCall":{"id":"c1","name":"get_weather","args":{"city":"Sofia"}}}]},
              {"role":"user","parts":[{"functionResponse":{"id":"c1","name":"get_weather","response":{"result":"sunny"}}}]}]}
            """).GetProperty("messages");

        var call = messages[1].GetProperty("tool_calls")[0];
        Assert.Equal("c1", call.GetProperty("id").GetString());
        Assert.Equal("get_weather", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("Sofia", call.GetProperty("function").GetProperty("arguments").GetProperty("city").GetString());

        var result = messages[2];
        Assert.Equal("tool", result.GetProperty("role").GetString());
        Assert.Equal("get_weather", result.GetProperty("tool_name").GetString());
        Assert.Equal("c1", result.GetProperty("tool_call_id").GetString());
        Assert.Equal("sunny", JsonDocument.Parse(result.GetProperty("content").GetString()!).RootElement.GetProperty("result").GetString());
    }

    [Fact]
    public void AnEarlierThoughtIsNotTextTheModelSaid()
    {
        var messages = Ollama("""
            {"contents":[{"role":"user","parts":[{"text":"Q"}]},{"role":"model","parts":[{"text":"hmm","thought":true},{"text":"A"}]},{"parts":[{"text":"Q2"}]}]}
            """).GetProperty("messages");

        Assert.Equal("A", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public void AnOpenApiSchemaBecomesJsonSchema()
    {
        var root = Ollama("""
            {"contents":[{"parts":[{"text":"x"}]}],
             "generationConfig":{"responseMimeType":"application/json","responseSchema":{"type":"OBJECT","propertyOrdering":["a"],
               "properties":{"a":{"type":"STRING","nullable":true},"b":{"type":"ARRAY","items":{"type":"INTEGER"},"max_items":3}},"required":["a"]}}}
            """);

        var format = root.GetProperty("format");
        Assert.Equal("object", format.GetProperty("type").GetString());
        Assert.False(format.TryGetProperty("propertyOrdering", out _));
        Assert.Equal(["string", "null"], format.GetProperty("properties").GetProperty("a").GetProperty("type").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("integer", format.GetProperty("properties").GetProperty("b").GetProperty("items").GetProperty("type").GetString());
        Assert.Equal(3, format.GetProperty("properties").GetProperty("b").GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public void AJsonMimeTypeWithoutASchemaAsksForJson()
        => Assert.Equal("json", Ollama("""{"contents":[{"parts":[{"text":"x"}]}],"generationConfig":{"responseMimeType":"application/json"}}""")
            .GetProperty("format").GetString());

    [Fact]
    public void AnyWithOneAllowedFunctionDemandsThatFunction()
    {
        var root = Ollama("""
            {"contents":[{"parts":[{"text":"x"}]}],
             "tools":[{"functionDeclarations":[{"name":"a"},{"name":"b","parametersJsonSchema":{"type":"object"}}]}],
             "toolConfig":{"functionCallingConfig":{"mode":"ANY","allowedFunctionNames":["b"]}}}
            """);

        Assert.Equal("b", Assert.Single(root.GetProperty("tools").EnumerateArray()).GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("b", root.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public void AnyWithoutNamesRequiresACallAndNoneShowsNoFunctions()
    {
        const string head = """{"contents":[{"parts":[{"text":"x"}]}],"tools":[{"functionDeclarations":[{"name":"a"}]}],""";

        Assert.Equal("required", Ollama(head + "\"toolConfig\":{\"functionCallingConfig\":{\"mode\":\"ANY\"}}}")
            .GetProperty("tool_choice").GetString());
        Assert.False(Ollama(head + "\"toolConfig\":{\"functionCallingConfig\":{\"mode\":\"NONE\"}}}")
            .TryGetProperty("tools", out _));
    }

    [Fact]
    public void AHostedToolIsWithheldByItsName()
    {
        var call = GenerateContentTranslator.ToOllamaChat(
            """{"contents":[{"parts":[{"text":"x"}]}],"tools":[{"google_search":{}},{"urlContext":{}},{"googleSearch":{}}]}""", "llama3", false);

        Assert.Equal(["googleSearch", "urlContext"], call.Withheld);
        Assert.False(JsonDocument.Parse(call.OllamaJson).RootElement.TryGetProperty("tools", out _));
    }

    [Theory]
    [InlineData("""{"contents":[]}""", "contents")]
    [InlineData("""{"cachedContent":"cachedContents/x","contents":[{"parts":[{"text":"x"}]}]}""", "keeps nothing")]
    [InlineData("""{"contents":[{"parts":[{"fileData":{"fileUri":"https://x/y.pdf"}}]}]}""", "fileData")]
    [InlineData("""{"contents":[{"parts":[{"inlineData":{"mimeType":"audio/wav","data":"AAAA"}}]}]}""", "audio/wav")]
    [InlineData("""{"contents":[{"parts":[{"text":"x"}]}],"generationConfig":{"candidateCount":2}}""", "candidateCount")]
    [InlineData("""{"contents":[{"parts":[{"text":"x"}]}],"generationConfig":{"responseModalities":["IMAGE"]}}""", "responseModalities")]
    [InlineData("""{"contents":[{"parts":[{"text":"x"}]}],"generationConfig":{"responseMimeType":"text/x.enum"}}""", "text/x.enum")]
    [InlineData("""{"contents":[{"role":"system","parts":[{"text":"x"}]}]}""", "role")]
    [InlineData("""{"contents":[{"parts":[{"text":"x"}]}],"tools":[{"somethingNew":{}}]}""", "somethingNew")]
    public void ARequestThisServerCannotHonourIsRefusedByName(string body, string named)
    {
        var refused = Assert.Throws<GeminiRequestException>(() => GenerateContentTranslator.ToOllamaChat(body, "llama3", false));

        Assert.Equal(400, refused.StatusCode);
        Assert.Contains(named, refused.Message);
    }

    [Fact]
    public void AnAnswerIsOneCandidateWithUsage()
    {
        var json = GenerateContentTranslator.ToResponse(
            Chat("""{"model":"llama3","message":{"role":"assistant","content":"Hi."},"done":true,"done_reason":"length","prompt_eval_count":3,"eval_count":2}"""),
            "rid", "llama3", thinking: false);

        var root = JsonDocument.Parse(json).RootElement;
        Assert.Equal("MAX_TOKENS", root.GetProperty("candidates")[0].GetProperty("finishReason").GetString());
        Assert.Equal(5, root.GetProperty("usageMetadata").GetProperty("totalTokenCount").GetInt32());
        Assert.Equal("rid", root.GetProperty("responseId").GetString());
    }

    [Fact]
    public void ThinkingIsAThoughtPartOnlyWhenAskedFor()
    {
        var chat = Chat("""{"model":"m","message":{"role":"assistant","content":"51","thinking":"17*3"},"done":true}""");

        var asked = JsonDocument.Parse(GenerateContentTranslator.ToResponse(chat, "r", "m", thinking: true)).RootElement
            .GetProperty("candidates")[0].GetProperty("content").GetProperty("parts");
        Assert.True(asked[0].GetProperty("thought").GetBoolean());
        Assert.Equal("51", asked[1].GetProperty("text").GetString());

        var plain = JsonDocument.Parse(GenerateContentTranslator.ToResponse(chat, "r", "m", thinking: false)).RootElement
            .GetProperty("candidates")[0].GetProperty("content").GetProperty("parts");
        Assert.Equal("51", Assert.Single(plain.EnumerateArray()).GetProperty("text").GetString());
    }

    [Fact]
    public void AnEmptyAnswerStillCarriesAPart()
        => Assert.Equal("", JsonDocument.Parse(GenerateContentTranslator.ToResponse(Chat("""{"model":"m","message":{"role":"assistant","content":""},"done":true}"""), "r", "m", false))
            .RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());

    [Fact]
    public void AStreamThatFailsEndsWithAnErrorPieceTheSdksRaiseOn()
    {
        var sse = new GenerateContentStream("r", "m", thinking: false, sse: true);
        sse.Frames("""{"model":"m","message":{"role":"assistant","content":"He"},"done":false}""");
        var frame = Assert.Single(sse.Fail("the node left", 502));

        // google-genai checks for exactly this prefix on each piece.
        Assert.StartsWith("data: {\"error\":", frame);

        var array = new GenerateContentStream("r", "m", thinking: false, sse: false);
        var first = string.Concat(array.Frames("""{"model":"m","message":{"role":"assistant","content":"He"},"done":false}"""));
        var body = first + string.Concat(array.Fail("the node left", 502));
        var pieces = JsonDocument.Parse(body).RootElement;
        Assert.Equal(2, pieces.GetArrayLength());
        Assert.Equal("INTERNAL", pieces[1].GetProperty("error").GetProperty("status").GetString());
    }

    [Fact]
    public void EmbeddingsAreOneOllamaEmbedOfEveryText()
    {
        var single = GenerateContentTranslator.ToOllamaEmbed("""{"content":{"parts":[{"text":"a"},{"text":"b"}]},"taskType":"RETRIEVAL_QUERY"}""", "e", batch: false);
        Assert.Equal(1, single.Count);
        Assert.Equal("a\nb", JsonDocument.Parse(single.OllamaJson).RootElement.GetProperty("input")[0].GetString());

        var batch = GenerateContentTranslator.ToOllamaEmbed(
            """{"requests":[{"model":"models/e","content":{"parts":[{"text":"x"}]}},{"content":{"parts":[{"text":"y"}]}}]}""", "e", batch: true);
        Assert.Equal(2, batch.Count);

        var response = new EmbedResponse { Embeddings = [[0.1f, 0.2f], [0.3f, 0.4f]] };
        Assert.Equal(2, JsonDocument.Parse(GenerateContentTranslator.ToEmbedResponse(response, batch: true)).RootElement.GetProperty("embeddings").GetArrayLength());
        Assert.Equal(2, JsonDocument.Parse(GenerateContentTranslator.ToEmbedResponse(response, batch: false)).RootElement
            .GetProperty("embedding").GetProperty("values").GetArrayLength());
    }

    [Theory]
    [InlineData("""{"content":{"parts":[{"text":"x"}]},"outputDimensionality":256}""", false, "outputDimensionality")]
    [InlineData("""{"requests":[{"model":"models/other","content":{"parts":[{"text":"x"}]}}]}""", true, "other")]
    [InlineData("""{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AAAA"}}]}}""", false, "text parts")]
    public void AnEmbeddingThisServerCannotMakeIsRefused(string body, bool batch, string named)
        => Assert.Contains(named, Assert.Throws<GeminiRequestException>(() => GenerateContentTranslator.ToOllamaEmbed(body, "e", batch)).Message);

    [Fact]
    public void TheModelListNamesTheMethodsTheFleetDeclaresAndLeavesOutTheRest()
    {
        var list = JsonDocument.Parse(GenerateContentTranslator.ToModelList(
        [
            ("chatty", ["chat"]),
            ("vectors", ["embed"]),
            ("painter", ["image"]),
            ("old", null)
        ])).RootElement.GetProperty("models");

        Assert.Equal(["models/chatty", "models/vectors", "models/old"], list.EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        Assert.Equal(["embedContent", "batchEmbedContents"], list[1].GetProperty("supportedGenerationMethods").EnumerateArray().Select(m => m.GetString()));
    }

    [Theory]
    [InlineData(400, "INVALID_ARGUMENT")]
    [InlineData(401, "UNAUTHENTICATED")]
    [InlineData(404, "NOT_FOUND")]
    [InlineData(429, "RESOURCE_EXHAUSTED")]
    [InlineData(501, "UNIMPLEMENTED")]
    [InlineData(503, "UNAVAILABLE")]
    [InlineData(504, "DEADLINE_EXCEEDED")]
    [InlineData(502, "INTERNAL")]
    public void TheEnvelopeCarriesTheNumberAndTheCanonicalName(int code, string status)
    {
        var error = JsonDocument.Parse(GoogleErrors.Envelope("m", code)).RootElement.GetProperty("error");

        Assert.Equal(code, error.GetProperty("code").GetInt32());
        Assert.Equal(status, error.GetProperty("status").GetString());
    }
}
