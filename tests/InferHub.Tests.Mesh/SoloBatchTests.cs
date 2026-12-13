using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace InferHub.Tests;

/// <summary>
/// Phase 173. OpenAI's Batch API on a node with no coordinator, through the real composition root over real Kestrel: the same
/// routes and objects as the hub, lines through the node's own engine, its slot gate waited out, a cancel, and — under
/// <c>Batches:Persistence=file</c> — a batch the restart caught ended <c>hub_restarted</c> with the answers it had.
/// </summary>
public class SoloBatchTests
{
    private const string Secret = "a prompt nobody may write down";

    [Fact]
    public async Task AFileOfChatRequestsIsUploadedRunAndReadBackInOpenAisShape()
    {
        var backend = new ScriptedBackend();
        await using var host = await SoloHost.StartAsync(backend);

        var file = await UploadAsync(host, ChatLine("first"), ChatLine("second"));
        Assert.Equal("file", file.GetProperty("object").GetString());
        Assert.Equal("batch", file.GetProperty("purpose").GetString());
        Assert.StartsWith("file-", file.GetProperty("id").GetString());

        var batch = await CreateAsync(host, file.GetProperty("id").GetString()!, "/v1/chat/completions");
        Assert.Equal("batch", batch.GetProperty("object").GetString());
        Assert.Equal("24h", batch.GetProperty("completion_window").GetString());

        var done = await WaitForStatusAsync(host, batch.GetProperty("id").GetString()!, "completed");
        Assert.Equal(2, done.GetProperty("request_counts").GetProperty("completed").GetInt32());
        Assert.Equal(0, done.GetProperty("request_counts").GetProperty("failed").GetInt32());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("error_file_id").ValueKind);

        var lines = await LinesAsync(host, done.GetProperty("output_file_id").GetString()!);
        Assert.Equal(["first", "second"], lines.Select(l => l.GetProperty("custom_id").GetString()));
        var response = lines[0].GetProperty("response");
        Assert.Equal(200, response.GetProperty("status_code").GetInt32());
        Assert.Equal("chat.completion", response.GetProperty("body").GetProperty("object").GetString());
        Assert.Equal("Hello there.", response.GetProperty("body").GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        // The engine was handed Ollama's request, unstreamed: a line is answered whole.
        using (var sent = JsonDocument.Parse(backend.LastRequestJson!))
        {
            Assert.False(sent.RootElement.GetProperty("stream").GetBoolean());
        }

        var listed = await host.Client.GetFromJsonAsync<JsonElement>("/v1/batches");
        Assert.Equal("list", listed.GetProperty("object").GetString());
        Assert.Equal(done.GetProperty("id").GetString(), listed.GetProperty("data")[0].GetProperty("id").GetString());

        var files = await host.Client.GetFromJsonAsync<JsonElement>("/v1/files");
        Assert.Equal(2, files.GetProperty("data").GetArrayLength());

        var deleted = await host.Client.DeleteFromJsonAsync<JsonElement>($"/v1/files/{done.GetProperty("output_file_id").GetString()}");
        Assert.True(deleted.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task AnEmbeddingsBatchAnswersEachLineWithAList()
    {
        await using var host = await SoloHost.StartAsync(new ScriptedBackend());

        var file = await UploadAsync(host,
            """{"custom_id":"e1","method":"POST","url":"/v1/embeddings","body":{"model":"nomic","input":"hello"}}""");
        var batch = await CreateAsync(host, file.GetProperty("id").GetString()!, "/v1/embeddings");
        var done = await WaitForStatusAsync(host, batch.GetProperty("id").GetString()!, "completed");

        var body = Assert.Single(await LinesAsync(host, done.GetProperty("output_file_id").GetString()!)).GetProperty("response").GetProperty("body");
        Assert.Equal("list", body.GetProperty("object").GetString());
        Assert.Equal(3, body.GetProperty("data")[0].GetProperty("embedding").GetArrayLength());
    }

    [Fact]
    public async Task AFullNodeIsWaitedOutAndNeverWrittenAsAFailure()
    {
        // One slot, two lines in flight: the second finds the gate full, and the book waits it out (173 D2).
        var backend = new ScriptedBackend { Hold = new SemaphoreSlim(0) };
        await using var host = await SoloHost.StartAsync(backend, "--Node:MaxConcurrency=1", "--LocalApi:MaxWaitSeconds=1", "--Batches:Parallel=2");

        var file = await UploadAsync(host, ChatLine("a"), ChatLine("b"));
        var id = (await CreateAsync(host, file.GetProperty("id").GetString()!, "/v1/chat/completions")).GetProperty("id").GetString()!;

        await backend.WaitForInFlightAsync(1);
        await Task.Delay(2500); // past one Retry-After of the gate: the second line has been refused once and is waiting
        Assert.Equal("in_progress", (await GetAsync(host, id)).GetProperty("status").GetString());
        Assert.Equal(1, backend.InFlight);

        backend.Hold.Release(2);
        var done = await WaitForStatusAsync(host, id, "completed");
        Assert.Equal(2, done.GetProperty("request_counts").GetProperty("completed").GetInt32());
        Assert.Equal(0, done.GetProperty("request_counts").GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task ACancelStopsTheLinesAndWritesThemToTheErrorFile()
    {
        var backend = new ScriptedBackend { Hold = new SemaphoreSlim(0) };
        await using var host = await SoloHost.StartAsync(backend, "--Batches:Parallel=1");

        var file = await UploadAsync(host, ChatLine("a"), ChatLine("b"), ChatLine("c"));
        var id = (await CreateAsync(host, file.GetProperty("id").GetString()!, "/v1/chat/completions")).GetProperty("id").GetString()!;
        await backend.WaitForInFlightAsync(1);

        var cancelling = await host.Client.PostAsync($"/v1/batches/{id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelling.StatusCode);

        var done = await WaitForStatusAsync(host, id, "cancelled");
        var errors = await LinesAsync(host, done.GetProperty("error_file_id").GetString()!);
        Assert.Equal(3, errors.Count);
        Assert.All(errors, l => Assert.Equal("batch_cancelled", l.GetProperty("error").GetProperty("code").GetString()));

        var again = await host.Client.PostAsync($"/v1/batches/{id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task UnderPersistenceFileTheNextProcessEndsACutBatchWithTheAnswersItHad()
    {
        var directory = Path.Combine(Path.GetTempPath(), "inferhub-solo-batches-" + Guid.NewGuid().ToString("N"));
        string[] settings = ["--Batches:Persistence=file", $"--Batches:DataDirectory={directory}", "--Batches:Parallel=1"];
        string id;

        try
        {
            var backend = new ScriptedBackend { Hold = new SemaphoreSlim(1) };

            await using (var first = await SoloHost.StartAsync(backend, settings))
            {
                var file = await UploadAsync(first, ChatLine("answered"), ChatLine("cut"));
                id = (await CreateAsync(first, file.GetProperty("id").GetString()!, "/v1/chat/completions")).GetProperty("id").GetString()!;

                // The first line passes the one permit the hold had; the second sits in the engine when the node stops.
                await backend.WaitForInFlightAsync(2);
                Assert.Equal(1, (await GetAsync(first, id)).GetProperty("request_counts").GetProperty("completed").GetInt32());
            }

            await using var second = await SoloHost.StartAsync(new ScriptedBackend(), settings);

            var ended = await GetAsync(second, id);
            Assert.Equal("failed", ended.GetProperty("status").GetString());
            Assert.Equal("hub_restarted", ended.GetProperty("errors").GetProperty("data")[0].GetProperty("code").GetString());
            Assert.Contains("node restarted", ended.GetProperty("errors").GetProperty("data")[0].GetProperty("message").GetString());

            var output = Assert.Single(await LinesAsync(second, ended.GetProperty("output_file_id").GetString()!));
            Assert.Equal("answered", output.GetProperty("custom_id").GetString());
            var cut = Assert.Single(await LinesAsync(second, ended.GetProperty("error_file_id").GetString()!));
            Assert.Equal("cut", cut.GetProperty("custom_id").GetString());
            Assert.Equal("hub_restarted", cut.GetProperty("error").GetProperty("code").GetString());

            // 162 D1 on a node: the input file — the prompts — was never written.
            foreach (var path in Directory.GetFiles(directory))
            {
                Assert.DoesNotContain(Secret, File.ReadAllText(path));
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
    public async Task AFileThatIsNotABatchFailsByLineAndOffAnswers404()
    {
        await using var host = await SoloHost.StartAsync(new ScriptedBackend());

        var file = await UploadAsync(host, ChatLine("a"), ChatLine("a"), "not json");
        var batch = await CreateAsync(host, file.GetProperty("id").GetString()!, "/v1/chat/completions");
        Assert.Equal("failed", batch.GetProperty("status").GetString());
        var codes = batch.GetProperty("errors").GetProperty("data").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToArray();
        Assert.Equal(["duplicate_custom_id", "invalid_json_line"], codes);

        var unknown = await host.Client.GetAsync("/v1/batches/batch_nothing");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("batch_not_found", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());

        await using var off = await SoloHost.StartAsync(null, "--Batches:Enabled=false");
        Assert.Equal(HttpStatusCode.NotFound, (await off.Client.GetAsync("/v1/batches")).StatusCode);
    }

    [Fact]
    public async Task PostgresIsACoordinatorClustersOnlyAndStopsANodeAtStartup()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => SoloHost.StartAsync(null, "--Batches:Persistence=postgres"));
        Assert.Contains("Batches:Persistence=postgres", failure.ToString());
    }

    private static string ChatLine(string customId) =>
        $$$"""{"custom_id":"{{{customId}}}","method":"POST","url":"/v1/chat/completions","body":{"model":"llama3","stream":true,"messages":[{"role":"user","content":"{{{Secret}}}"}]}}""";

    private static async Task<JsonElement> UploadAsync(SoloHost host, params string[] lines)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent("batch"), "purpose" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n")), "file", "in.jsonl" }
        };

        var response = await host.Client.PostAsync("/v1/files", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> CreateAsync(SoloHost host, string fileId, string endpoint)
    {
        var response = await host.Client.PostAsJsonAsync("/v1/batches", new { input_file_id = fileId, endpoint, completion_window = "24h" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<JsonElement> GetAsync(SoloHost host, string id) => host.Client.GetFromJsonAsync<JsonElement>($"/v1/batches/{id}");

    private static async Task<List<JsonElement>> LinesAsync(SoloHost host, string fileId)
    {
        var text = await host.Client.GetStringAsync($"/v1/files/{fileId}/content");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    private static async Task<JsonElement> WaitForStatusAsync(SoloHost host, string id, string status)
    {
        JsonElement batch = default;

        for (var i = 0; i < 400; i++)
        {
            batch = await GetAsync(host, id);

            if (batch.GetProperty("status").GetString() == status)
            {
                return batch;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"batch {id} is {batch.GetProperty("status").GetString()}, not {status}");
        return batch;
    }
}
