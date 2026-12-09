using System.Text.Json;
using InferHub.Shared.Anthropic;
using InferHub.Shared.Ollama;

namespace InferHub.Tests;

/// <summary>
/// Phase 168. Anthropic's Messages API as a dialect this fleet <b>answers</b>: a request in that shape becomes the
/// Ollama chat the mesh carries (rule 6), and the answer goes back as a message or as its named events.
/// </summary>
/// <remarks>
/// Phase 63's file, <c>AnthropicDialectTests</c>, is the other direction: this fleet asking Anthropic. The two share
/// a wire format and nothing else, which is why they are two files.
/// </remarks>
public class MessagesDialectTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonElement Ollama(string request) => JsonDocument.Parse(MessagesTranslator.ToOllamaChat(request).OllamaJson).RootElement;

    private static ChatResponse Answer(string json) => JsonSerializer.Deserialize<ChatResponse>(json, Web)!;

    [Fact]
    public void ARequestBecomesAnOllamaChatWithItsLimitAsNumPredict()
    {
        var call = MessagesTranslator.ToOllamaChat("""
            {"model":"llama3","max_tokens":64,"temperature":0.2,"top_p":0.9,"top_k":40,"stop_sequences":["END"],
             "system":"Be terse.","messages":[{"role":"user","content":"hi"}]}
            """);

        var root = JsonDocument.Parse(call.OllamaJson).RootElement;

        Assert.Equal("llama3", call.Model);
        Assert.False(call.Stream);
        Assert.False(call.Thinking);
        Assert.Equal("llama3", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal(64, root.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal(0.2, root.GetProperty("options").GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, root.GetProperty("options").GetProperty("top_p").GetDouble());
        Assert.Equal(40, root.GetProperty("options").GetProperty("top_k").GetInt32());
        Assert.Equal("END", root.GetProperty("options").GetProperty("stop")[0].GetString());

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("Be terse.", messages[0].GetProperty("content").GetString());
        Assert.Equal("hi", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public void ASystemPromptWrittenAsBlocksIsOneSystemMessage()
    {
        // Claude Code sends three blocks, the last two with cache_control. Caching is the vendor's; the text is the prompt.
        var root = Ollama("""
            {"model":"m","max_tokens":8,"system":[{"type":"text","text":"One."},{"type":"text","text":"Two.","cache_control":{"type":"ephemeral"}}],
             "messages":[{"role":"user","content":[{"type":"text","text":"a"},{"type":"text","text":"b","cache_control":{"type":"ephemeral"}}]}]}
            """);

        Assert.Equal("One.\n\nTwo.", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("a\nb", root.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("""{"max_tokens":8,"messages":[{"role":"user","content":"hi"}]}""", "model")]
    [InlineData("""{"model":"m","messages":[{"role":"user","content":"hi"}]}""", "max_tokens")]
    [InlineData("""{"model":"m","max_tokens":0,"messages":[{"role":"user","content":"hi"}]}""", "max_tokens")]
    [InlineData("""{"model":"m","max_tokens":8}""", "messages")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[]}""", "messages")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"system","content":"hi"}]}""", "role")]
    [InlineData("""not json""", "invalid JSON")]
    [InlineData("", "required")]
    public void ARequestMissingWhatTheApiRequiresIsA400NamingIt(string body, string names)
    {
        var refusal = Assert.Throws<AnthropicRequestException>(() => MessagesTranslator.ToOllamaChat(body));

        Assert.Equal(400, refusal.StatusCode);
        Assert.Contains(names, refusal.Message);
    }

    [Fact]
    public void ToolsBecomeFunctionsAndAToolUseRoundTripBecomesOllamasToolMessages()
    {
        var root = Ollama("""
            {"model":"m","max_tokens":64,
             "tools":[{"name":"get_weather","description":"Weather for a city","input_schema":{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}}],
             "messages":[
               {"role":"user","content":"Weather in Plovdiv?"},
               {"role":"assistant","content":[{"type":"thinking","thinking":"I should call it.","signature":""},{"type":"text","text":"Let me look."},{"type":"tool_use","id":"toolu_1","name":"get_weather","input":{"city":"Plovdiv"}}]},
               {"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":[{"type":"text","text":"18C, sunny"}]},{"type":"text","text":"And tomorrow?"}]}
             ]}
            """);

        var function = root.GetProperty("tools")[0].GetProperty("function");
        Assert.Equal("function", root.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal("get_weather", function.GetProperty("name").GetString());
        Assert.Equal("city", function.GetProperty("parameters").GetProperty("required")[0].GetString());

        var messages = root.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());

        var assistant = messages[1];
        Assert.Equal("Let me look.", assistant.GetProperty("content").GetString());
        Assert.DoesNotContain("I should call it", assistant.GetRawText());
        var call = assistant.GetProperty("tool_calls")[0];
        Assert.Equal("toolu_1", call.GetProperty("id").GetString());
        Assert.Equal("get_weather", call.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("Plovdiv", call.GetProperty("function").GetProperty("arguments").GetProperty("city").GetString());

        var result = messages[2];
        Assert.Equal("tool", result.GetProperty("role").GetString());
        Assert.Equal("18C, sunny", result.GetProperty("content").GetString());
        Assert.Equal("toolu_1", result.GetProperty("tool_call_id").GetString());
        Assert.Equal("get_weather", result.GetProperty("tool_name").GetString());

        Assert.Equal("user", messages[3].GetProperty("role").GetString());
        Assert.Equal("And tomorrow?", messages[3].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("""{"type":"any"}""", "\"required\"")]
    [InlineData("""{"type":"tool","name":"get_weather"}""", """{"type":"function","function":{"name":"get_weather"}}""")]
    public void AToolChoiceIsPassedOn(string choice, string expected)
    {
        var root = Ollama($$$"""
            {"model":"m","max_tokens":8,"tool_choice":{{{choice}}},"tools":[{"name":"get_weather","input_schema":{"type":"object"}}],
             "messages":[{"role":"user","content":"hi"}]}
            """);

        Assert.Equal(expected, root.GetProperty("tool_choice").GetRawText());
    }

    [Fact]
    public void AToolChoiceOfNoneWithholdsTheTools()
    {
        var root = Ollama("""
            {"model":"m","max_tokens":8,"tool_choice":{"type":"none"},"tools":[{"name":"get_weather","input_schema":{"type":"object"}}],
             "messages":[{"role":"user","content":"hi"}]}
            """);

        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.TryGetProperty("tool_choice", out _));
    }

    [Fact]
    public void AServerToolIsRefusedBecauseNothingHereRunsIt()
    {
        var refusal = Assert.Throws<AnthropicRequestException>(() => MessagesTranslator.ToOllamaChat("""
            {"model":"m","max_tokens":8,"tools":[{"type":"web_search_20250305","name":"web_search"}],"messages":[{"role":"user","content":"hi"}]}
            """));

        Assert.Contains("web_search_20250305", refusal.Message);
    }

    [Fact]
    public void ABase64ImageRidesOnItsMessageAndARemoteOneIsRefused()
    {
        var root = Ollama("""
            {"model":"m","max_tokens":8,"messages":[{"role":"user","content":[
              {"type":"image","source":{"type":"base64","media_type":"image/png","data":"aGVsbG8="}},{"type":"text","text":"What is this?"}]}]}
            """);

        Assert.Equal("aGVsbG8=", root.GetProperty("messages")[0].GetProperty("images")[0].GetString());
        Assert.Equal("What is this?", root.GetProperty("messages")[0].GetProperty("content").GetString());

        // 29 D2: a hub that fetched a caller's URL would be an SSRF proxy.
        var refusal = Assert.Throws<AnthropicRequestException>(() => MessagesTranslator.ToOllamaChat("""
            {"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"image","source":{"type":"url","url":"https://example.com/a.png"}}]}]}
            """));

        Assert.Contains("does not fetch", refusal.Message);
    }

    [Theory]
    [InlineData("""{"output_config":{"effort":"medium","format":{"type":"json_schema","schema":{"type":"object","required":["title"]}}}}""")]
    [InlineData("""{"output_format":{"type":"json_schema","schema":{"type":"object","required":["title"]}}}""")]
    public void AJsonSchemaBecomesOllamasFormat(string extra)
    {
        var root = Ollama($$$"""
            {"model":"m","max_tokens":8,"messages":[{"role":"user","content":"hi"}],{{{extra[1..]}}}
            """);

        Assert.Equal("title", root.GetProperty("format").GetProperty("required")[0].GetString());
    }

    [Theory]
    [InlineData("""{"type":"enabled","budget_tokens":1024}""", true)]
    [InlineData("""{"type":"adaptive"}""", true)]
    [InlineData("""{"type":"disabled"}""", false)]
    public void ThinkingIsShownOnlyToACallerWhoAskedAndIsNeverSwitchedOnTheModel(string thinking, bool asked)
    {
        var call = MessagesTranslator.ToOllamaChat($$$"""
            {"model":"m","max_tokens":8,"thinking":{{{thinking}}},"messages":[{"role":"user","content":"hi"}]}
            """);

        Assert.Equal(asked, call.Thinking);
        Assert.DoesNotContain("\"think\"", call.OllamaJson);
    }

    [Fact]
    public void AnAnswerIsOneMessageWithItsCounts()
    {
        var message = JsonDocument.Parse(MessagesTranslator.ToMessage(
            Answer("""{"model":"llama3","message":{"role":"assistant","content":"Hello.","thinking":"They said hi."},"done":true,"done_reason":"stop","prompt_eval_count":12,"eval_count":3}"""),
            "msg_abc", "llama3", thinking: false)).RootElement;

        Assert.Equal("msg_abc", message.GetProperty("id").GetString());
        Assert.Equal("message", message.GetProperty("type").GetString());
        Assert.Equal("assistant", message.GetProperty("role").GetString());
        Assert.Equal("llama3", message.GetProperty("model").GetString());
        Assert.Equal("end_turn", message.GetProperty("stop_reason").GetString());
        Assert.Equal(JsonValueKind.Null, message.GetProperty("stop_sequence").ValueKind);
        Assert.Equal(12, message.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(3, message.GetProperty("usage").GetProperty("output_tokens").GetInt32());

        // Nobody asked for the reasoning, so it is not in the answer.
        var block = Assert.Single(message.GetProperty("content").EnumerateArray());
        Assert.Equal("text", block.GetProperty("type").GetString());
        Assert.Equal("Hello.", block.GetProperty("text").GetString());
    }

    [Fact]
    public void AnAnswerCutByItsLimitSaysMaxTokensAndOneWithACallSaysToolUse()
    {
        var cut = JsonDocument.Parse(MessagesTranslator.ToMessage(
            Answer("""{"message":{"role":"assistant","content":"One, two"},"done":true,"done_reason":"length"}"""), "msg_1", "m", false)).RootElement;

        Assert.Equal("max_tokens", cut.GetProperty("stop_reason").GetString());
        Assert.Equal(0, cut.GetProperty("usage").GetProperty("input_tokens").GetInt32());

        var called = JsonDocument.Parse(MessagesTranslator.ToMessage(
            Answer("""{"message":{"role":"assistant","content":"","thinking":"Call it.","tool_calls":[{"id":"call_7","function":{"name":"get_weather","arguments":{"city":"Plovdiv"}}}]},"done":true,"done_reason":"stop"}"""),
            "msg_2", "m", thinking: true)).RootElement;

        Assert.Equal("tool_use", called.GetProperty("stop_reason").GetString());
        Assert.Equal(2, called.GetProperty("content").GetArrayLength());
        Assert.Equal("thinking", called.GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("Call it.", called.GetProperty("content")[0].GetProperty("thinking").GetString());
        Assert.Equal("", called.GetProperty("content")[0].GetProperty("signature").GetString());

        var use = called.GetProperty("content")[1];
        Assert.Equal("tool_use", use.GetProperty("type").GetString());
        Assert.Equal("call_7", use.GetProperty("id").GetString());
        Assert.Equal("Plovdiv", use.GetProperty("input").GetProperty("city").GetString());
    }

    [Fact]
    public void AToolCallWithNoIdGetsOneAndArgumentsWrittenAsAStringAreStillAnObject()
    {
        // An older Ollama mints no id; an OpenAI-shaped upstream behind a node writes the arguments as a string.
        var message = JsonDocument.Parse(MessagesTranslator.ToMessage(
            Answer("""{"message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"f","arguments":"{\"a\":1}"}}]},"done":true}"""),
            "msg_1", "m", false)).RootElement;

        var use = message.GetProperty("content")[0];
        Assert.StartsWith("toolu_", use.GetProperty("id").GetString());
        Assert.Equal(1, use.GetProperty("input").GetProperty("a").GetInt32());
    }

    [Fact]
    public void AStreamIsAnthropicsNamedEventsInTheirOrder()
    {
        var stream = new MessagesStream("msg_abc", "llama3", thinking: true);
        var frames = new List<string>();

        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"","thinking":"Hmm"},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"","thinking":"."},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"Hel"},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"lo"},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":12,"eval_count":3}"""));

        var events = frames.Select(Parse).ToList();

        Assert.Equal(
            [
                "message_start",
                "content_block_start", "content_block_delta", "content_block_delta", "content_block_stop",
                "content_block_start", "content_block_delta", "content_block_delta", "content_block_stop",
                "message_delta", "message_stop"
            ],
            events.Select(e => e.Name));

        // Every frame is `event:` then `data:` then a blank line, and the data's own type repeats the event's.
        Assert.All(frames, frame => Assert.EndsWith("\n\n", frame));
        Assert.All(events, e => Assert.Equal(e.Name, e.Data.GetProperty("type").GetString()));

        var start = events[0].Data.GetProperty("message");
        Assert.Equal("msg_abc", start.GetProperty("id").GetString());
        Assert.Equal(0, start.GetProperty("content").GetArrayLength());
        Assert.Equal(0, start.GetProperty("usage").GetProperty("input_tokens").GetInt32());

        Assert.Equal("thinking", events[1].Data.GetProperty("content_block").GetProperty("type").GetString());
        Assert.Equal(0, events[1].Data.GetProperty("index").GetInt32());
        Assert.Equal("thinking_delta", events[2].Data.GetProperty("delta").GetProperty("type").GetString());
        Assert.Equal("Hmm", events[2].Data.GetProperty("delta").GetProperty("thinking").GetString());

        Assert.Equal("text", events[5].Data.GetProperty("content_block").GetProperty("type").GetString());
        Assert.Equal(1, events[5].Data.GetProperty("index").GetInt32());
        Assert.Equal("Hel", events[6].Data.GetProperty("delta").GetProperty("text").GetString());
        Assert.Equal(1, events[8].Data.GetProperty("index").GetInt32());

        var end = events[9].Data;
        Assert.Equal("end_turn", end.GetProperty("delta").GetProperty("stop_reason").GetString());
        Assert.Equal(12, end.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(3, end.GetProperty("usage").GetProperty("output_tokens").GetInt32());

        // This dialect has no `[DONE]`: message_stop is the end.
        Assert.DoesNotContain(frames, frame => frame.Contains("[DONE]"));
    }

    [Fact]
    public void AStreamDropsTheReasoningNobodyAskedFor()
    {
        var stream = new MessagesStream("msg_abc", "m", thinking: false);
        var frames = new List<string>();

        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"","thinking":"Hmm"},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"Hi"},"done":true,"done_reason":"length"}"""));

        var events = frames.Select(Parse).ToList();

        Assert.Equal(["message_start", "content_block_start", "content_block_delta", "content_block_stop", "message_delta", "message_stop"],
            events.Select(e => e.Name));
        Assert.DoesNotContain(frames, frame => frame.Contains("Hmm"));
        Assert.Equal("max_tokens", events[4].Data.GetProperty("delta").GetProperty("stop_reason").GetString());
    }

    [Fact]
    public void AStreamedToolCallGoesOutWholeAfterTheTextBeforeIt()
    {
        var stream = new MessagesStream("msg_abc", "m", thinking: false);
        var frames = new List<string>();

        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"Looking."},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call_7","function":{"name":"get_weather","arguments":{"city":"Plovdiv"}}}]},"done":false}"""));
        frames.AddRange(stream.Frames("""{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}"""));

        var events = frames.Select(Parse).ToList();

        Assert.Equal(
            [
                "message_start",
                "content_block_start", "content_block_delta", "content_block_stop",
                "content_block_start", "content_block_delta", "content_block_stop",
                "message_delta", "message_stop"
            ],
            events.Select(e => e.Name));

        var block = events[4].Data.GetProperty("content_block");
        Assert.Equal(1, events[4].Data.GetProperty("index").GetInt32());
        Assert.Equal("tool_use", block.GetProperty("type").GetString());
        Assert.Equal("call_7", block.GetProperty("id").GetString());
        Assert.Equal("get_weather", block.GetProperty("name").GetString());
        Assert.Equal("{}", block.GetProperty("input").GetRawText());

        var delta = events[5].Data.GetProperty("delta");
        Assert.Equal("input_json_delta", delta.GetProperty("type").GetString());
        Assert.Equal("Plovdiv", JsonDocument.Parse(delta.GetProperty("partial_json").GetString()!).RootElement.GetProperty("city").GetString());

        // The last chunk carries no call of its own; the stream remembers that it saw one.
        Assert.Equal("tool_use", events[7].Data.GetProperty("delta").GetProperty("stop_reason").GetString());
    }

    [Fact]
    public void AStreamThatFailsEndsInAnErrorEventAndNeverInAStop()
    {
        var frame = MessagesStream.ErrorFrame("the node left", 502);
        var (name, data) = Parse(frame);

        Assert.Equal("error", name);
        Assert.Equal("error", data.GetProperty("type").GetString());
        Assert.Equal("api_error", data.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("the node left", data.GetProperty("error").GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(400, "invalid_request_error")]
    [InlineData(401, "authentication_error")]
    [InlineData(402, "billing_error")]
    [InlineData(403, "permission_error")]
    [InlineData(404, "not_found_error")]
    [InlineData(413, "request_too_large")]
    [InlineData(429, "rate_limit_error")]
    [InlineData(503, "overloaded_error")]
    [InlineData(504, "timeout_error")]
    [InlineData(500, "api_error")]
    [InlineData(501, "api_error")]
    [InlineData(502, "api_error")]
    public void AnErrorsTypeFollowsItsStatus(int status, string type)
    {
        var envelope = JsonDocument.Parse(AnthropicErrors.Envelope("why", status)).RootElement;

        Assert.Equal("error", envelope.GetProperty("type").GetString());
        Assert.Equal(type, envelope.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("why", envelope.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void TheModelListIsAnthropicsShape()
    {
        var list = JsonDocument.Parse(MessagesTranslator.ToModelList(["llama3", "qwen"])).RootElement;

        Assert.Equal(2, list.GetProperty("data").GetArrayLength());
        Assert.Equal("model", list.GetProperty("data")[0].GetProperty("type").GetString());
        Assert.Equal("llama3", list.GetProperty("data")[0].GetProperty("id").GetString());
        Assert.Equal("llama3", list.GetProperty("data")[0].GetProperty("display_name").GetString());
        Assert.False(list.GetProperty("has_more").GetBoolean());
        Assert.Equal("llama3", list.GetProperty("first_id").GetString());
        Assert.Equal("qwen", list.GetProperty("last_id").GetString());

        var empty = JsonDocument.Parse(MessagesTranslator.ToModelList([])).RootElement;
        Assert.Equal(0, empty.GetProperty("data").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("first_id").ValueKind);
    }

    private static (string Name, JsonElement Data) Parse(string frame)
    {
        var lines = frame.TrimEnd('\n').Split('\n');

        Assert.Equal(2, lines.Length);
        Assert.StartsWith("event: ", lines[0]);
        Assert.StartsWith("data: ", lines[1]);

        return (lines[0]["event: ".Length..], JsonDocument.Parse(lines[1]["data: ".Length..]).RootElement);
    }
}
