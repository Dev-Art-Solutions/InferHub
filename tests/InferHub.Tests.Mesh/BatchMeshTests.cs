using InferHub.Shared.Batches;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.OpenAi;
using InferHub.Coordinator.Services;
using InferHub.Shared.Vector;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 161 across a real wire, the way an OpenAI SDK drives it: a JSONL file uploaded as multipart, a batch created from it,
/// its lines sent through the real <see cref="Dispatcher"/> to a real <c>CoordinatorConnection</c> no more than <c>Parallel</c> at
/// a time, the output and error files read back, and a cancel that reaches the backend running a line.
/// </summary>
public class BatchMeshTests
{
    private static string Line(string id, string model = "llama3") =>
        $$$"""{"custom_id":"{{{id}}}","method":"POST","url":"/v1/chat/completions","body":{"model":"{{{model}}}","messages":[{"role":"user","content":"hi"}]}}""";

    [Fact]
    public async Task AFileOfRequestsBecomesAFileOfAnswersAFewAtATime()
    {
        await using var mesh = await StartAsync(new BatchesOptions { Parallel = 2 });
        using var http = new HttpClient { BaseAddress = new Uri(mesh.Url) };

        var file = await UploadAsync(http, [.. Enumerable.Range(1, 5).Select(i => Line($"q{i}")), Line("lost", model: "nobody-has-this")]);
        Assert.Equal("batch", file.GetProperty("purpose").GetString());
        Assert.Equal("file", file.GetProperty("object").GetString());

        var created = await http.PostAsync("/v1/batches", Json(new { input_file_id = file.GetProperty("id").GetString(), endpoint = "/v1/chat/completions", completion_window = "24h", metadata = new { run = "nightly" } }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var batch = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = batch.GetProperty("id").GetString()!;
        Assert.StartsWith("batch_", id);
        Assert.Equal("nightly", batch.GetProperty("metadata").GetProperty("run").GetString());

        // Two lines are held by the engine and no third is sent while they are.
        await mesh.WaitForAsync(() => mesh.Backend.Running == 2);
        await Task.Delay(300);
        Assert.Equal(2, mesh.Backend.Running);
        var running = await http.GetFromJsonAsync<JsonElement>($"/v1/batches/{id}");
        Assert.Equal("in_progress", running.GetProperty("status").GetString());
        Assert.Equal(6, running.GetProperty("request_counts").GetProperty("total").GetInt32());

        mesh.Backend.Release();
        JsonElement done = default;
        await mesh.WaitForAsync(() =>
        {
            done = http.GetFromJsonAsync<JsonElement>($"/v1/batches/{id}").GetAwaiter().GetResult();
            return done.GetProperty("status").GetString() == "completed";
        });

        Assert.Equal(2, mesh.Backend.MostAtOnce);
        Assert.Equal(5, done.GetProperty("request_counts").GetProperty("completed").GetInt32());
        Assert.Equal(1, done.GetProperty("request_counts").GetProperty("failed").GetInt32());
        Assert.Equal(JsonValueKind.Number, done.GetProperty("completed_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, done.GetProperty("cancelled_at").ValueKind);

        var output = await LinesAsync(http, done.GetProperty("output_file_id").GetString()!);
        Assert.Equal(["q1", "q2", "q3", "q4", "q5"], output.Select(l => l.GetProperty("custom_id").GetString()!).ToArray());
        Assert.All(output, l => Assert.Equal("ok", l.GetProperty("response").GetProperty("body").GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()));

        var errors = await LinesAsync(http, done.GetProperty("error_file_id").GetString()!);
        Assert.Equal("lost", Assert.Single(errors).GetProperty("custom_id").GetString());
        Assert.Equal(404, errors[0].GetProperty("response").GetProperty("status_code").GetInt32());

        var files = await http.GetFromJsonAsync<JsonElement>("/v1/files");
        Assert.Equal(3, files.GetProperty("data").GetArrayLength());

        var deleted = await http.DeleteFromJsonAsync<JsonElement>($"/v1/files/{file.GetProperty("id").GetString()}");
        Assert.True(deleted.GetProperty("deleted").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/v1/files/{file.GetProperty("id").GetString()}")).StatusCode);

        // Assert the survival: the node is still registered after all of it.
        Assert.NotNull(mesh.Registry.FindConnectionIdByNodeId(ConcurrentJobsMeshTests.JobMesh.NodeId));
    }

    [Fact]
    public async Task ACancelReachesTheBackendRunningALineAndTheRestAreNeverSent()
    {
        await using var mesh = await StartAsync(new BatchesOptions { Parallel = 1 });
        using var http = new HttpClient { BaseAddress = new Uri(mesh.Url) };

        var file = await UploadAsync(http, [Line("a"), Line("b"), Line("c")]);
        var batch = await (await http.PostAsync("/v1/batches", Json(new { input_file_id = file.GetProperty("id").GetString(), endpoint = "/v1/chat/completions", completion_window = "24h" })))
            .Content.ReadFromJsonAsync<JsonElement>();
        var id = batch.GetProperty("id").GetString()!;
        await mesh.WaitForAsync(() => mesh.Backend.Running == 1);

        var cancelling = await (await http.PostAsync($"/v1/batches/{id}/cancel", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(cancelling.GetProperty("status").GetString(), new[] { "cancelling", "cancelled" });

        await mesh.WaitForAsync(() => mesh.Backend.Cancelled == 1);
        JsonElement done = default;
        await mesh.WaitForAsync(() =>
        {
            done = http.GetFromJsonAsync<JsonElement>($"/v1/batches/{id}").GetAwaiter().GetResult();
            return done.GetProperty("status").GetString() == "cancelled";
        });

        Assert.Equal(1, mesh.Backend.Started);
        Assert.Equal(3, done.GetProperty("request_counts").GetProperty("failed").GetInt32());
        Assert.All(await LinesAsync(http, done.GetProperty("error_file_id").GetString()!),
            l => Assert.Equal("batch_cancelled", l.GetProperty("error").GetProperty("code").GetString()));

        // Cancelling what has ended is a 409, in OpenAI's envelope.
        var again = await http.PostAsync($"/v1/batches/{id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("batch_not_cancellable", (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ABadFileIsAFailedBatchWithItsErrorsAndAWrongPurposeIsRefused()
    {
        await using var mesh = await StartAsync(new BatchesOptions());
        using var http = new HttpClient { BaseAddress = new Uri(mesh.Url) };

        var file = await UploadAsync(http, [Line("a"), Line("a")]);
        var batch = await (await http.PostAsync("/v1/batches", Json(new { input_file_id = file.GetProperty("id").GetString(), endpoint = "/v1/chat/completions", completion_window = "24h" })))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("failed", batch.GetProperty("status").GetString());
        var error = Assert.Single(batch.GetProperty("errors").GetProperty("data").EnumerateArray());
        Assert.Equal(("duplicate_custom_id", 2), (error.GetProperty("code").GetString(), error.GetProperty("line").GetInt32()));
        Assert.Equal(0, mesh.Backend.Started);

        using var form = Form([Line("a")], purpose: "fine-tune");
        var refused = await http.PostAsync("/v1/files", form);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("purpose", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("param").GetString());
    }

    [Fact]
    public async Task WithBatchesOffEveryRouteIsANotFoundThatNamesTheKey()
    {
        await using var mesh = await StartAsync(new BatchesOptions { Enabled = false });
        using var http = new HttpClient { BaseAddress = new Uri(mesh.Url) };

        var response = await http.GetAsync("/v1/batches");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Batches:Enabled", await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> UploadAsync(HttpClient http, string[] lines)
    {
        using var form = Form(lines);
        var response = await http.PostAsync("/v1/files", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The form an OpenAI SDK sends: <c>purpose</c> after the file, as the Python SDK orders it.</summary>
    private static MultipartFormDataContent Form(string[] lines, string purpose = "batch")
    {
        var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        form.Add(content, "file", "requests.jsonl");
        form.Add(new StringContent(purpose), "purpose");
        return form;
    }

    private static async Task<JsonElement[]> LinesAsync(HttpClient http, string fileId) =>
        (await http.GetStringAsync($"/v1/files/{fileId}/content"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static Task<ConcurrentJobsMeshTests.JobMesh> StartAsync(BatchesOptions options) =>
        ConcurrentJobsMeshTests.JobMesh.StartAsync(
            services: services =>
            {
                services.AddSingleton<AdmissionControl>();
                services.AddSingleton(sp => TestUsage.Meter(admission: sp.GetRequiredService<AdmissionControl>()));
                services.AddSingleton<IRequestQueue>(sp => TestUsage.Queue(sp.GetRequiredService<INodeRegistry>()));
                services.AddSingleton<IProviderDispatcher, NoProvider>();
                services.AddSingleton<IEmbeddingDispatcher, NoEmbeddings>();
                services.AddSingleton(Options.Create(options));
                services.AddSingleton<BatchRegistry>();
            },
            map: app => app.MapBatchEndpoints());

    private sealed class NoProvider : IProviderDispatcher
    {
        public ProviderDecision Decide(string model, bool hasCapableNode, ProviderSteer steer) => ProviderDecision.No;

        public Task<ProviderResult> DispatchAsync(string kind, string rawJson, string model, bool stream, CancellationToken cancellationToken)
            => throw new InvalidOperationException("must not be called");
    }

    private sealed class NoEmbeddings : IEmbeddingDispatcher
    {
        public Task<string> DispatchEmbedAsync(string rawJson, string? modelOverride, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<float[]> EmbedSingleAsync(string text, string? model, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
