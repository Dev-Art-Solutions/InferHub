using System.Text.Json;
using InferHub.Shared.Ollama;
using InferHub.Shared.OpenAi;

namespace InferHub.Tests;

/// <summary>
/// Phase 169. OpenAI's Responses API as a dialect this fleet <b>answers</b>: a request in that shape becomes the
/// Ollama chat the mesh carries (rule 6), and the answer goes back as a <c>response</c> object or its typed events.
/// </summary>
/// <remarks>
/// The other direction — this fleet asking ChatGPT in the same API — is <c>ChatGptResponsesDialectTests</c> (103).
/// </remarks>
public class ResponsesDialectTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonElement Ollama(string request) => JsonDocument.Parse(ResponsesTranslator.ToOllamaChat(request).OllamaJson).RootElement;

    private static ChatResponse Answer(string json) => JsonSerializer.Deserialize<ChatResponse>(json, Web)!;

    private static JsonElement Respond(string request, string answer)
        => JsonDocument.Parse(ResponsesTranslator.ToResponse(Answer(answer), "resp_1", 1700000000, ResponsesTranslator.ToOllamaChat(request))).RootElement;

    private static OpenAiRequestException Refused(string request)
        => Assert.Throws<OpenAiRequestException>(() => ResponsesTranslator.ToOllamaChat(request));

    [Fact]
    public void AStringInputWithInstructionsBecomesASystemAndAUserMessage()
    {
        var call = ResponsesTranslator.ToOllamaChat("""
            {"model":"llama3","instructions":"Be terse.","input":"hi","max_output_tokens":64,"temperature":0.2,"top_p":0.9}
            """);

        var root = JsonDocument.Parse(call.OllamaJson).RootElement;

        Assert.Equal("llama3", call.Model);
        Assert.False(call.Stream);
        Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("Be terse.", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("user", root.GetProperty("messages")[1].GetProperty("role").GetString());
        Assert.Equal("hi", root.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Equal(64, root.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal(0.2, root.GetProperty("options").GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, root.GetProperty("options").GetProperty("top_p").GetDouble());
    }

    [Fact]
    public void NoLimitMeansNoNumPredictBecauseThisApiRequiresNone()
    {
        Assert.False(Ollama("""{"model":"llama3","input":"hi"}""").TryGetProperty("options", out _));
    }

    [Fact]
    public void ADeveloperMessageIsTheSystemsAndContentPartsAreJoined()
    {
        var messages = Ollama("""
            {"model":"llama3","input":[
              {"role":"developer","content":"Answer in Bulgarian."},
              {"type":"message","role":"user","content":[{"type":"input_text","text":"one"},{"type":"input_text","text":"two"}]},
              {"role":"assistant","content":[{"type":"output_text","text":"done"}]}]}
            """).GetProperty("messages");

        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("one\ntwo", messages[1].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
        Assert.Equal("done", messages[2].GetProperty("content").GetString());
    }

    [Fact]
    public void AFunctionCallRoundTripBecomesAnAssistantCallAndANamedToolMessage()
    {
        var messages = Ollama("""
            {"model":"llama3","input":[
              {"role":"user","content":"Weather in Sofia and Plovdiv?"},
              {"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque"},
              {"type":"function_call","call_id":"call_1","name":"get_weather","arguments":"{\"city\":\"Sofia\"}"},
              {"type":"function_call","call_id":"call_2","name":"get_weather","arguments":"{\"city\":\"Plovdiv\"}"},
              {"type":"function_call_output","call_id":"call_1","output":"12C"},
              {"type":"function_call_output","call_id":"call_2","output":[{"type":"input_text","text":"9C"}]}]}
            """).GetProperty("messages");

        // The reasoning item is read past; the two calls join one assistant message, as Ollama carries them.
        Assert.Equal(4, messages.GetArrayLength());

        var calls = messages[1].GetProperty("tool_calls");
        Assert.Equal(2, calls.GetArrayLength());
        Assert.Equal("call_1", calls[0].GetProperty("id").GetString());
        Assert.Equal("Sofia", calls[0].GetProperty("function").GetProperty("arguments").GetProperty("city").GetString());

        Assert.Equal("tool", messages[2].GetProperty("role").GetString());
        Assert.Equal("12C", messages[2].GetProperty("content").GetString());
        Assert.Equal("call_1", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("get_weather", messages[2].GetProperty("tool_name").GetString());
        Assert.Equal("9C", messages[3].GetProperty("content").GetString());
    }

    [Fact]
    public void FunctionToolsBecomeOllamasAndTheChoiceIsPassedOn()
    {
        var root = Ollama("""
            {"model":"llama3","input":"hi","tool_choice":{"type":"function","name":"get_weather"},
             "tools":[{"type":"function","name":"get_weather","description":"Weather.","parameters":{"type":"object","properties":{"city":{"type":"string"}}},"strict":true}]}
            """);

        var function = root.GetProperty("tools")[0].GetProperty("function");
        Assert.Equal("get_weather", function.GetProperty("name").GetString());
        Assert.Equal("Weather.", function.GetProperty("description").GetString());
        Assert.Equal("object", function.GetProperty("parameters").GetProperty("type").GetString());
        Assert.Equal("get_weather", root.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());

        Assert.Equal("required", Ollama("""{"model":"m","input":"hi","tool_choice":"required","tools":[{"type":"function","name":"f"}]}""")
            .GetProperty("tool_choice").GetString());

        // None withholds the tools, which a model cannot ignore.
        Assert.False(Ollama("""{"model":"m","input":"hi","tool_choice":"none","tools":[{"type":"function","name":"f"}]}""")
            .TryGetProperty("tools", out _));
    }

    [Theory]
    [InlineData("web_search")]
    [InlineData("file_search")]
    [InlineData("code_interpreter")]
    [InlineData("mcp")]
    public void AHostedToolOfferedIsWithheldFromTheModelAndNamed(string type)
    {
        var call = ResponsesTranslator.ToOllamaChat($$"""{"model":"m","input":"hi","tools":[{"type":"function","name":"f"},{"type":"{{type}}"}]}""");

        var tools = JsonDocument.Parse(call.OllamaJson).RootElement.GetProperty("tools");
        Assert.Equal("f", Assert.Single(tools.EnumerateArray()).GetProperty("function").GetProperty("name").GetString());
        Assert.Equal([type], call.Withheld);
    }

    [Fact]
    public void AHostedToolDemandedIsRefused()
    {
        var refused = Refused("""{"model":"m","input":"hi","tools":[{"type":"web_search"}],"tool_choice":{"type":"web_search"}}""");

        Assert.Equal("tool_choice", refused.Param);
        Assert.Contains("web_search", refused.Message);
    }

    [Theory]
    [InlineData("custom")]
    [InlineData("local_shell")]
    [InlineData("computer_use_preview")]
    public void AToolTheClientRunsInItsOwnGrammarIsRefusedByName(string type)
    {
        var refused = Refused($$"""{"model":"m","input":"hi","tools":[{"type":"{{type}}","name":"x"}]}""");

        Assert.Contains(type, refused.Message);
        Assert.Equal("tools", refused.Param);
    }

    [Fact]
    public void ANamespacesFunctionsAreShownByNameAndACallToOneSaysItsNamespace()
    {
        const string request = """
            {"model":"m","input":"hi","tools":[{"type":"namespace","name":"multi_agent_v1","description":"Agents.","tools":[
              {"type":"function","name":"spawn_agent","description":"Spawn.","parameters":{"type":"object","properties":{}}}]},
              {"type":"function","name":"exec_command"}]}
            """;

        var tools = Ollama(request).GetProperty("tools");
        Assert.Equal(["spawn_agent", "exec_command"], tools.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()));

        var output = Respond(request, """
            {"model":"m","message":{"role":"assistant","content":"","tool_calls":[
              {"function":{"name":"spawn_agent","arguments":{}}},{"function":{"name":"exec_command","arguments":{}}}]},"done":true}
            """).GetProperty("output");

        Assert.Equal("multi_agent_v1", output[0].GetProperty("namespace").GetString());
        Assert.False(output[1].TryGetProperty("namespace", out _));
    }

    [Fact]
    public void TwoFunctionsTheModelWouldSeeUnderOneNameAreRefused()
    {
        Assert.Contains("spawn", Refused("""
            {"model":"m","input":"hi","tools":[{"type":"function","name":"spawn"},
              {"type":"namespace","name":"ns","description":"d","tools":[{"type":"function","name":"spawn"}]}]}
            """).Message);
    }

    [Fact]
    public void ACallInTheHistoryThatCarriesANamespaceIsReadByItsName()
    {
        var messages = Ollama("""
            {"model":"m","input":[{"role":"user","content":"go"},
              {"type":"function_call","call_id":"c1","name":"spawn_agent","namespace":"multi_agent_v1","arguments":"{}"},
              {"type":"function_call_output","call_id":"c1","output":"spawned"}]}
            """).GetProperty("messages");

        Assert.Equal("spawn_agent", messages[1].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("spawn_agent", messages[2].GetProperty("tool_name").GetString());
    }

    [Fact]
    public void AJsonSchemaFormatBecomesOllamasFormatAndJsonObjectBecomesJson()
    {
        var schema = Ollama("""
            {"model":"m","input":"hi","text":{"format":{"type":"json_schema","name":"city","schema":{"type":"object","properties":{"name":{"type":"string"}}}}}}
            """).GetProperty("format");

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("json", Ollama("""{"model":"m","input":"hi","text":{"format":{"type":"json_object"}}}""").GetProperty("format").GetString());
    }

    [Fact]
    public void AnImageIsADataUrlAndNothingElse()
    {
        var images = Ollama("""
            {"model":"m","input":[{"role":"user","content":[{"type":"input_text","text":"what?"},{"type":"input_image","image_url":"data:image/png;base64,iVBORw0KGgo="}]}]}
            """).GetProperty("messages")[0].GetProperty("images");

        Assert.Equal("iVBORw0KGgo=", images[0].GetString());

        Assert.Contains("does not fetch", Refused("""
            {"model":"m","input":[{"role":"user","content":[{"type":"input_image","image_url":"https://example.com/a.png"}]}]}
            """).Message);
        Assert.Contains("file_id", Refused("""
            {"model":"m","input":[{"role":"user","content":[{"type":"input_image","file_id":"file-1"}]}]}
            """).Message);
    }

    [Theory]
    [InlineData("""{"model":"m","input":"hi","previous_response_id":"resp_1"}""", "previous_response_id")]
    [InlineData("""{"model":"m","input":"hi","conversation":"conv_1"}""", "conversation")]
    [InlineData("""{"model":"m","input":[{"type":"item_reference","id":"msg_1"}]}""", "input")]
    public void WhatNeedsAKeptResponseIsRefusedSayingNothingIsKept(string request, string param)
    {
        var refused = Refused(request);

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal(param, refused.Param);
        Assert.Contains(ResponsesTranslator.NothingKept, refused.Message);
    }

    [Fact]
    public void BackgroundIsRefusedNamingTheJobsDoor()
    {
        Assert.Contains("/v1/jobs", Refused("""{"model":"m","input":"hi","background":true}""").Message);
    }

    [Theory]
    [InlineData("""{"input":"hi"}""", "model")]
    [InlineData("""{"model":"m"}""", "input")]
    [InlineData("""{"model":"m","input":"hi","max_output_tokens":0}""", "max_output_tokens")]
    [InlineData("""{"model":"m","input":[{"type":"input_file","file_id":"f"}]}""", "input")]
    public void AMalformedRequestIsA400NamingItsField(string request, string param)
    {
        Assert.Equal(param, Refused(request).Param);
    }

    [Fact]
    public void AnAnswerIsAResponseObjectThatSaysNothingWasStored()
    {
        var response = Respond(
            """{"model":"llama3","instructions":"Be terse.","input":"hi","store":true,"metadata":{"k":"v"}}""",
            """{"model":"llama3","message":{"role":"assistant","content":"Hello."},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}""");

        Assert.Equal("resp_1", response.GetProperty("id").GetString());
        Assert.Equal("response", response.GetProperty("object").GetString());
        Assert.Equal("completed", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("store").GetBoolean());
        Assert.Equal("Be terse.", response.GetProperty("instructions").GetString());
        Assert.Equal("v", response.GetProperty("metadata").GetProperty("k").GetString());

        var message = Assert.Single(response.GetProperty("output").EnumerateArray());
        Assert.Equal("message", message.GetProperty("type").GetString());
        Assert.StartsWith("msg_", message.GetProperty("id").GetString());
        Assert.Equal("Hello.", message.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("output_text", message.GetProperty("content")[0].GetProperty("type").GetString());

        var usage = response.GetProperty("usage");
        Assert.Equal(11, usage.GetProperty("input_tokens").GetInt32());
        Assert.Equal(4, usage.GetProperty("output_tokens").GetInt32());
        Assert.Equal(15, usage.GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void AnAnswerCutByItsLimitIsIncompleteAndSaysWhy()
    {
        var response = Respond(
            """{"model":"m","input":"hi","max_output_tokens":4}""",
            """{"model":"m","message":{"role":"assistant","content":"Once upon"},"done":true,"done_reason":"length","eval_count":4}""");

        Assert.Equal("incomplete", response.GetProperty("status").GetString());
        Assert.Equal("max_output_tokens", response.GetProperty("incomplete_details").GetProperty("reason").GetString());
    }

    [Fact]
    public void ThinkingIsAReasoningItemAndACallIsAFunctionCallItem()
    {
        var output = Respond(
            """{"model":"m","input":"hi","tools":[{"type":"function","name":"get_weather"}]}""",
            """
            {"model":"m","message":{"role":"assistant","content":"","thinking":"Need the tool.",
             "tool_calls":[{"function":{"name":"get_weather","arguments":{"city":"Sofia"}}}]},"done":true,"done_reason":"stop"}
            """).GetProperty("output");

        Assert.Equal(2, output.GetArrayLength());
        Assert.Equal("reasoning", output[0].GetProperty("type").GetString());
        Assert.Equal("reasoning_text", output[0].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("Need the tool.", output[0].GetProperty("content")[0].GetProperty("text").GetString());

        Assert.Equal("function_call", output[1].GetProperty("type").GetString());
        Assert.StartsWith("call_", output[1].GetProperty("call_id").GetString());
        Assert.Equal("get_weather", output[1].GetProperty("name").GetString());
        Assert.Equal("""{"city":"Sofia"}""", output[1].GetProperty("arguments").GetString());
    }

    [Fact]
    public void AStreamIsTypedEventsInOrderWithASequenceAndNoDone()
    {
        var stream = new ResponsesStream("resp_1", 1700000000, ResponsesTranslator.ToOllamaChat("""{"model":"m","input":"hi","stream":true}"""));

        var frames = new[]
        {
            """{"model":"m","message":{"role":"assistant","content":"","thinking":"Hm."},"done":false}""",
            """{"model":"m","message":{"role":"assistant","content":"He"},"done":false}""",
            """{"model":"m","message":{"role":"assistant","content":"llo"},"done":false}""",
            """{"model":"m","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":3,"eval_count":2}"""
        }.SelectMany(stream.Frames).ToList();

        var events = frames.Select(Parse).ToList();

        Assert.Equal(
        [
            "response.created", "response.in_progress",
            "response.output_item.added", "response.reasoning_text.delta", "response.reasoning_text.done", "response.output_item.done",
            "response.output_item.added", "response.content_part.added", "response.output_text.delta", "response.output_text.delta",
            "response.output_text.done", "response.content_part.done", "response.output_item.done",
            "response.completed"
        ], events.Select(e => e.Name));

        Assert.Equal(Enumerable.Range(0, events.Count), events.Select(e => e.Data.GetProperty("sequence_number").GetInt32()));
        Assert.All(events, e => Assert.Equal(e.Name, e.Data.GetProperty("type").GetString()));
        Assert.DoesNotContain(frames, f => f.Contains("[DONE]"));

        var completed = events[^1].Data.GetProperty("response");
        Assert.Equal("completed", completed.GetProperty("status").GetString());
        Assert.Equal(2, completed.GetProperty("output").GetArrayLength());
        Assert.Equal("Hello", completed.GetProperty("output")[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(1, events[^2].Data.GetProperty("output_index").GetInt32());
    }

    [Fact]
    public void AStreamedCallGoesOutWholeAndAnEmptyAnswerStillHasAMessage()
    {
        var calling = new ResponsesStream("resp_1", 1, ResponsesTranslator.ToOllamaChat("""{"model":"m","input":"hi","stream":true}"""));
        var names = new[]
        {
            """{"model":"m","message":{"role":"assistant","content":"","tool_calls":[{"id":"call_7","function":{"name":"f","arguments":{"a":1}}}]},"done":false}""",
            """{"model":"m","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}"""
        }.SelectMany(calling.Frames).Select(Parse).Select(e => e.Name).ToList();

        Assert.Equal(
        [
            "response.created", "response.in_progress", "response.output_item.added", "response.function_call_arguments.delta",
            "response.function_call_arguments.done", "response.output_item.done", "response.completed"
        ], names);

        var empty = new ResponsesStream("resp_2", 1, ResponsesTranslator.ToOllamaChat("""{"model":"m","input":"hi","stream":true}"""));
        var last = Parse(empty.Frames("""{"model":"m","message":{"role":"assistant","content":""},"done":true}""")[^1]);

        Assert.Equal("message", last.Data.GetProperty("response").GetProperty("output")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void AStreamThatFailsEndsInResponseFailedWithWhatFinished()
    {
        var stream = new ResponsesStream("resp_1", 1, ResponsesTranslator.ToOllamaChat("""{"model":"m","input":"hi","stream":true}"""));
        stream.Frames("""{"model":"m","message":{"role":"assistant","content":"Half"},"done":false}""");

        var failed = Parse(Assert.Single(stream.Failed("the node went away")));

        Assert.Equal("response.failed", failed.Name);
        Assert.Equal("failed", failed.Data.GetProperty("response").GetProperty("status").GetString());
        Assert.Equal("the node went away", failed.Data.GetProperty("response").GetProperty("error").GetProperty("message").GetString());
    }

    private static (string Name, JsonElement Data) Parse(string frame)
    {
        var lines = frame.Split('\n');
        return (lines[0]["event: ".Length..], JsonDocument.Parse(lines[1]["data: ".Length..]).RootElement.Clone());
    }
}
