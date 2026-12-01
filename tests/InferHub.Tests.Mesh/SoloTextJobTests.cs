using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace InferHub.Tests;

/// <summary>
/// Phase 159. Text jobs on a node with no coordinator, through the real composition root over real Kestrel: the same
/// routes, the same status, the same answer in both dialects, the node's own slot gate as the wait, and — under
/// <c>Jobs:Persistence=file</c> — an answer read back by the next process over the same directory.
/// </summary>
public class SoloTextJobTests
{
    private const string Chat = """{"kind":"chat","request":{"model":"llama3","messages":[{"role":"user","content":"a prompt nobody may write down"}]}}""";

    private static readonly string[] Pieces =
    [
        """{"model":"llama3","message":{"role":"assistant","content":"Hello "},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":"there."},"done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":2,"eval_duration":1000000000}"""
    ];

    [Fact]
    public async Task AJobIsSubmittedFollowedAndReadOnASoloNodeAsOnAHub()
    {
        var backend = new ScriptedBackend { Hold = new SemaphoreSlim(0) }.Streaming(Pieces);
        await using var host = await SoloHost.StartAsync(backend);

        var submitted = await host.Client.PostAsync("/api/jobs", Json(Chat));
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var accepted = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        var id = accepted.GetProperty("id").GetGuid();
        Assert.Equal($"/api/jobs/{id}", submitted.Headers.Location!.OriginalString);
        Assert.Equal("ollama", accepted.GetProperty("dialect").GetString());

        // In the engine and not answered yet: running, on this node, sent.
        await backend.WaitForInFlightAsync(1);
        var status = await host.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}");
        Assert.Equal("running", status.GetProperty("status").GetString());
        Assert.Equal("solo-test", status.GetProperty("node").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await host.Client.GetAsync($"/api/jobs/{id}/result")).StatusCode);

        var events = host.Client.GetStringAsync($"/api/jobs/{id}/events");
        backend.Hold.Release();
        Assert.Contains("succeeded", await events.WaitAsync(TimeSpan.FromSeconds(20)));

        var result = await host.Client.GetAsync($"/api/jobs/{id}/result");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var answer = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Hello there.", answer.GetProperty("message").GetProperty("content").GetString());
        Assert.True(answer.GetProperty("done").GetBoolean());
        Assert.Equal(11, answer.GetProperty("prompt_eval_count").GetInt32());

        // The engine was handed Ollama's request with stream on, as the blocking route hands it.
        using (var sent = JsonDocument.Parse(backend.LastRequestJson!))
        {
            Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
        }

        var listed = await host.Client.GetFromJsonAsync<JsonElement>("/api/jobs");
        Assert.Equal(id, listed.GetProperty("jobs")[0].GetProperty("id").GetGuid());
        Assert.Equal("none", listed.GetProperty("persistence").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.DeleteAsync($"/api/jobs/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync($"/api/jobs/{id}")).StatusCode);
    }

    [Fact]
    public async Task UnderV1AJobIsAskedAndAnsweredInOpenAisShape()
    {
        var backend = new ScriptedBackend().Streaming(Pieces);
        await using var host = await SoloHost.StartAsync(backend);

        var submitted = await host.Client.PostAsync("/v1/jobs", Json(
            """{"kind":"chat.completions","request":{"model":"llama3","messages":[{"role":"user","content":"hi"}],"max_tokens":16}}"""));
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var id = (await submitted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal($"/v1/jobs/{id}", submitted.Headers.Location!.OriginalString);

        await WaitForAsync(async () => (await host.Client.GetFromJsonAsync<JsonElement>($"/v1/jobs/{id}")).GetProperty("status").GetString() == "succeeded");

        var completion = await host.Client.GetFromJsonAsync<JsonElement>($"/v1/jobs/{id}/result");
        Assert.Equal("chat.completion", completion.GetProperty("object").GetString());
        Assert.Equal("chatcmpl-" + id.ToString("N"), completion.GetProperty("id").GetString());
        Assert.Equal("Hello there.", completion.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        // num_predict, not max_tokens, is what the engine saw: the OpenAI body was translated at the edge.
        using (var sent = JsonDocument.Parse(backend.LastRequestJson!))
        {
            Assert.Equal(16, sent.RootElement.GetProperty("options").GetProperty("num_predict").GetInt32());
        }

        var missing = await host.Client.GetAsync($"/v1/jobs/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("job_not_found", (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AFullGateIsWaitedOutAsTheHubWaitsOutA503()
    {
        var backend = new ScriptedBackend { Hold = new SemaphoreSlim(0) }.Streaming(Pieces);
        await using var host = await SoloHost.StartAsync(backend, "--Node:MaxConcurrency=1", "--LocalApi:MaxWaitSeconds=1");

        var first = await SubmitAsync(host);
        await backend.WaitForInFlightAsync(1);
        var second = await SubmitAsync(host);

        JsonElement waiting = default;
        await WaitForAsync(async () =>
        {
            waiting = await host.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{second}");
            return waiting.TryGetProperty("detail", out var detail) && detail.GetString()!.Contains("slots are busy");
        });
        Assert.Equal("queued", waiting.GetProperty("status").GetString());
        Assert.Equal("waiting", waiting.GetProperty("stage").GetString());

        backend.Hold.Release(2);
        await WaitForAsync(async () => await StatusAsync(host, first) == "succeeded" && await StatusAsync(host, second) == "succeeded");
    }

    [Fact]
    public async Task ACancelledJobStopsTheEngineThatWasRunningIt()
    {
        var backend = new ScriptedBackend { Hold = new SemaphoreSlim(0) }.Streaming(Pieces);
        await using var host = await SoloHost.StartAsync(backend);

        var id = await SubmitAsync(host);
        await backend.WaitForInFlightAsync(1);

        Assert.Equal(HttpStatusCode.Accepted, (await host.Client.DeleteAsync($"/api/jobs/{id}")).StatusCode);
        Assert.Equal("cancelled", await StatusAsync(host, id));

        // The engine's own wait was cancelled, not left holding a slot: the next job runs to its answer.
        backend.Hold.Release();
        var next = await SubmitAsync(host);
        await WaitForAsync(async () => await StatusAsync(host, next) == "succeeded");
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.GetAsync($"/api/jobs/{id}/result")).StatusCode);
    }

    [Fact]
    public async Task UnderPersistenceFileTheNextProcessReadsTheAnswerAndFailsWhatWasCut()
    {
        var directory = Path.Combine(Path.GetTempPath(), "inferhub-solo-jobs-" + Guid.NewGuid().ToString("N"));
        string[] settings = ["--Jobs:Persistence=file", $"--Jobs:DataDirectory={directory}"];
        Guid done, cut;

        try
        {
            var backend = new ScriptedBackend().Streaming(Pieces);

            await using (var first = await SoloHost.StartAsync(backend, settings))
            {
                done = await SubmitAsync(first);
                await WaitForAsync(async () => await StatusAsync(first, done) == "succeeded"
                    && File.ReadAllText(Path.Combine(directory, done.ToString("N") + ".json")).Contains("succeeded"));

                backend.Hold = new SemaphoreSlim(0);
                cut = await SubmitAsync(first);
                await backend.WaitForInFlightAsync(2);
            }

            await using var second = await SoloHost.StartAsync(new ScriptedBackend(), settings);

            var answer = await second.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{done}/result");
            Assert.Equal("Hello there.", answer.GetProperty("message").GetProperty("content").GetString());

            var interrupted = await second.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{cut}");
            Assert.Equal("failed", interrupted.GetProperty("status").GetString());
            Assert.Equal("hub_restarted", interrupted.GetProperty("error").GetProperty("code").GetString());

            foreach (var file in Directory.GetFiles(directory))
            {
                Assert.DoesNotContain("a prompt nobody may write down", File.ReadAllText(file));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task ABodyThatIsNotAJobIsRefusedAndRetrievalIsNotAppliedQuietly()
    {
        await using var host = await SoloHost.StartAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsync("/api/jobs", Json("""{"model":"llama3"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsync("/api/jobs", Json("""{"kind":"embed","request":{"model":"llama3"}}"""))).StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/jobs") { Content = Json(Chat) };
        request.Headers.Add("X-InferHub-Retrieve", "docs");
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(request)).StatusCode);

        await using var off = await SoloHost.StartAsync(null, "--Jobs:Enabled=false");
        Assert.Equal(HttpStatusCode.NotFound, (await off.Client.PostAsync("/api/jobs", Json(Chat))).StatusCode);
    }

    [Fact]
    public async Task ARetryUnderTheSameIdempotencyKeyIsTheSameJobAsOnAHub()
    {
        var backend = new ScriptedBackend().Streaming(Pieces);
        await using var host = await SoloHost.StartAsync(backend);

        async Task<HttpResponseMessage> Post(string body, string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/jobs") { Content = Json(body) };
            request.Headers.Add("Idempotency-Key", key);
            return await host.Client.SendAsync(request);
        }

        var first = await (await Post(Chat, "order-1")).Content.ReadFromJsonAsync<JsonElement>();
        var again = await Post(Chat, "order-1");
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal(first.GetProperty("id").GetGuid(), (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());

        var other = await Post(Chat.Replace("nobody may", "somebody may"), "order-1");
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Chat, "has,comma")).StatusCode);

        // One job ran, not two.
        var listed = await host.Client.GetFromJsonAsync<JsonElement>("/api/jobs");
        Assert.Equal(1, listed.GetProperty("jobs").GetArrayLength());
    }

    private static async Task<Guid> SubmitAsync(SoloHost host)
    {
        var response = await host.Client.PostAsync("/api/jobs", Json(Chat));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<string?> StatusAsync(SoloHost host, Guid id) =>
        (await host.Client.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}")).GetProperty("status").GetString();

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task WaitForAsync(Func<Task<bool>> predicate)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(await predicate(), "timed out");
    }
}
