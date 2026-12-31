using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace InferHub.Tests;

/// <summary>
/// Phase 189 end to end: a clip in, a clip out, through OpenAI's <c>/videos/edits</c> and <c>/videos/extensions</c>
/// routes on a real mesh and on a solo node.
/// </summary>
/// <remarks>
/// The clip each test sends is one the echo worker made a moment earlier through <c>POST /v1/videos</c>: a real
/// container whose header the worker reads back, so "the clip crossed hub → node" is the worker's own measurement and
/// not a byte count. Whether VACE's answer is worth watching is the GPU check's question, in the release notes.
/// </remarks>
[Collection("heavy-mesh")]
public class VideoEditTests
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> SettleAsync(HttpClient client, string id)
    {
        for (var i = 0; i < 300; i++)
        {
            var video = await ReadAsync(await client.GetAsync($"/v1/videos/{id}"));

            if (video.GetProperty("status").GetString() is not ("queued" or "in_progress"))
            {
                return video;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"video {id} never settled");
    }

    /// <summary>A real clip from the echo worker, fetched once: 81 frames, 832×480.</summary>
    private static async Task<byte[]> ClipAsync(HttpClient client)
    {
        var created = await ReadAsync(await client.PostAsync("/v1/videos", new StringContent(
            JsonSerializer.Serialize(new { model = ImageFixture.VideoModel, prompt = "a paper boat", seconds = 5 }),
            Encoding.UTF8,
            "application/json")));

        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("completed", (await SettleAsync(client, id)).GetProperty("status").GetString());

        return await (await client.GetAsync($"/v1/videos/{id}/content")).Content.ReadAsByteArrayAsync();
    }

    private static MultipartFormDataContent Form(byte[] clip, string prompt, byte[]? mask = null, string? seconds = null, string model = ImageFixture.VideoEditModel)
    {
        var video = new ByteArrayContent(clip);
        video.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");

        var form = new MultipartFormDataContent
        {
            { new StringContent(model), "model" },
            { new StringContent(prompt), "prompt" },
            { video, "video", "my-holiday.mp4" }
        };

        if (mask is not null)
        {
            var part = new ByteArrayContent(mask);
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "mask", "selection.png");
        }

        if (seconds is not null)
        {
            form.Add(new StringContent(seconds), "seconds");
        }

        return form;
    }

    private static async Task<JsonElement> SubmitAndSettleAsync(HttpClient client, string route, MultipartFormDataContent form)
    {
        var response = await client.PostAsync(route, form);
        var created = await ReadAsync(response);

        Assert.True(response.IsSuccessStatusCode, created.ToString());
        Assert.StartsWith("video_", created.GetProperty("id").GetString());

        return await SettleAsync(client, created.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task AClipIsRestyledAndComesBackAsAVideoObjectFetchedOnce()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var clip = await ClipAsync(mesh.Client);

        var settled = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/edits", Form(clip, "as a watercolour"));

        Assert.Equal("completed", settled.GetProperty("status").GetString());
        Assert.Equal(ImageFixture.VideoEditModel, settled.GetProperty("model").GetString());
        Assert.Equal(5.06, settled.GetProperty("seconds").GetDouble(), 2);

        var id = settled.GetProperty("id").GetString()!;
        var content = await mesh.Client.GetAsync($"/v1/videos/{id}/content");
        var bytes = await content.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal("ftyp", Encoding.ASCII.GetString(bytes, 4, 4));
        Assert.Equal(HttpStatusCode.Gone, (await mesh.Client.GetAsync($"/v1/videos/{id}/content")).StatusCode);
        Assert.Equal(0, mesh.ScratchEntryCount());
    }

    [Fact]
    public async Task AnInpaintTakesAMaskTheClipsSizeAndTheWorkerRefusesAnyOther()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var clip = await ClipAsync(mesh.Client);

        var done = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/edits", Form(clip, "lava instead of water", TestPng.Mask(832, 480)));
        Assert.Equal("completed", done.GetProperty("status").GetString());

        // 50 D2: a mask names which pixels, so a mask of another size is refused rather than rescaled.
        var wrong = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/edits", Form(clip, "lava", TestPng.Mask(512, 512)));
        Assert.Equal("failed", wrong.GetProperty("status").GetString());
        Assert.Contains("a mask must be the clip's size", wrong.GetProperty("error").GetProperty("message").GetString());

        var opaque = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/edits", Form(clip, "lava", TestPng.Create(832, 480)));
        Assert.Equal("failed", opaque.GetProperty("status").GetString());
        Assert.Contains("no alpha channel", opaque.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task AnExtensionReturnsTheWholeClipAndIsMeteredByTheFramesItDenoised()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var clip = await ClipAsync(mesh.Client);

        var settled = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/extensions", Form(clip, "the boat sails on", seconds: "4"));

        Assert.Equal("completed", settled.GetProperty("status").GetString());

        // 81 source frames and 64 new ones at 16 fps.
        Assert.Equal(145 / 16d, settled.GetProperty("seconds").GetDouble(), 2);

        var rows = await mesh.Ledger.QueryAsync(new InferHub.Coordinator.Services.UsageQuery());
        var aggregate = Assert.Single(rows, row => row.Model == ImageFixture.VideoEditModel);

        // The extension denoised 81 frames (17 of context and 64 new), not the 145 it returned.
        Assert.Equal(832d * 480 * 81 * 30 / 1e6, aggregate.MegapixelSteps, 1);
        Assert.Equal(145 / 16d, aggregate.VideoSeconds, 3);

        var refused = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/extensions", Form(clip, "on", seconds: "3"));
        Assert.Equal("failed", refused.GetProperty("status").GetString());
        Assert.Contains("It extends by: 4", refused.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task TheEdgeRefusesJsonAMissingClipAndAMaskOnAnExtensionBeforeAnythingIsQueued()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);

        foreach (var route in new[] { "/v1/videos/edits", "/v1/videos/extensions" })
        {
            // OpenAI's own shape names a stored video by id; this server keeps none (56 D3), so it says so.
            var json = await mesh.Client.PostAsync(route, new StringContent(
                JsonSerializer.Serialize(new { prompt = "p", seconds = 4, video = new { id = "video_123" } }),
                Encoding.UTF8,
                "application/json"));

            var error = (await ReadAsync(json)).GetProperty("error");

            Assert.Equal(HttpStatusCode.BadRequest, json.StatusCode);
            Assert.Equal("video", error.GetProperty("param").GetString());
            Assert.Contains("multipart/form-data", error.GetProperty("message").GetString());
        }

        var noClip = await mesh.Client.PostAsync("/v1/videos/edits", new MultipartFormDataContent
        {
            { new StringContent(ImageFixture.VideoEditModel), "model" },
            { new StringContent("p"), "prompt" }
        });

        Assert.Equal(HttpStatusCode.BadRequest, noClip.StatusCode);
        Assert.Equal("video", (await ReadAsync(noClip)).GetProperty("error").GetProperty("param").GetString());

        var masked = await mesh.Client.PostAsync("/v1/videos/extensions", Form([0, 0, 0, 8, 102, 116, 121, 112], "p", TestPng.Mask(8, 8), "4"));

        Assert.Equal(HttpStatusCode.BadRequest, masked.StatusCode);
        Assert.Equal("mask", (await ReadAsync(masked)).GetProperty("error").GetProperty("param").GetString());

        // A model that only makes clips from text is not one that edits them: the router keys on (kind, model).
        var wrongKind = await mesh.Client.PostAsync("/v1/videos/edits", Form([0, 0, 0, 8, 102, 116, 121, 112], "p", model: ImageFixture.VideoModel));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, wrongKind.StatusCode);

        Assert.Empty(await mesh.Ledger.QueryAsync(new InferHub.Coordinator.Services.UsageQuery()));
    }

    [Fact]
    public async Task NeitherThePromptNorTheClipIsWrittenAnywhere()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var clip = await ClipAsync(mesh.Client);

        var settled = await SubmitAndSettleAsync(mesh.Client, "/v1/videos/edits", Form(clip, ImageFixture.KnownPrompt, TestPng.Mask(832, 480)));
        Assert.Equal("completed", settled.GetProperty("status").GetString());
        await mesh.Client.GetAsync($"/v1/videos/{settled.GetProperty("id").GetString()}/content");

        var log = string.Join(Environment.NewLine, mesh.Logs.Lines);

        Assert.DoesNotContain(ImageFixture.KnownPrompt, log);
        Assert.DoesNotContain("lighthouse", log);
        Assert.DoesNotContain("my-holiday.mp4", log);
        Assert.DoesNotContain("selection.png", log);
        Assert.Equal(0, mesh.ScratchEntryCount());
    }

    [Fact]
    public async Task ASoloNodeAnswersBothRoutesAndRefusesJsonInTheSameWords()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var (host, cleanup) = await ImageFixture.SoloVideoAsync();

        try
        {
            var clip = await ClipAsync(host.Client);

            var restyled = await SubmitAndSettleAsync(host.Client, "/v1/videos/edits", Form(clip, "as a watercolour"));
            Assert.Equal("completed", restyled.GetProperty("status").GetString());

            var extended = await SubmitAndSettleAsync(host.Client, "/v1/videos/extensions", Form(clip, "on", seconds: "4"));
            Assert.Equal("completed", extended.GetProperty("status").GetString());
            Assert.Equal(145 / 16d, extended.GetProperty("seconds").GetDouble(), 2);

            // 57 D7: one parser in InferHub.Shared, so the two hosts refuse identically.
            foreach (var route in new[] { "/v1/videos/edits", "/v1/videos/extensions" })
            {
                StringContent Json() => new(JsonSerializer.Serialize(new { prompt = "p", video = new { id = "video_1" } }), Encoding.UTF8, "application/json");

                var hub = await mesh.Client.PostAsync(route, Json());
                var solo = await host.Client.PostAsync(route, Json());

                Assert.Equal(hub.StatusCode, solo.StatusCode);
                Assert.Equal((await ReadAsync(hub)).GetProperty("error").ToString(), (await ReadAsync(solo)).GetProperty("error").ToString());
            }
        }
        finally
        {
            await host.DisposeAsync();
            cleanup.Dispose();
        }
    }
}
