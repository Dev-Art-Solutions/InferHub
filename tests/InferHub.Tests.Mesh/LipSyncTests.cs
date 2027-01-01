using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Services;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 191 end to end: a clip and a voice in, the same clip with the mouth following the voice out, through
/// <c>POST /v1/videos/lipsync</c> on a real mesh, in segments across two nodes, and on a solo node.
/// </summary>
/// <remarks>
/// The clip is one the echo worker made a moment earlier (81 frames at 16 fps), and the voice a real RIFF/WAVE header
/// whose length the worker reads back, so "the answer is as long as the voice" is the worker's measurement. Whether the
/// mouth follows the words is a person's question, answered on the GPU rig in the release notes.
/// </remarks>
[Collection("heavy-mesh")]
public class LipSyncTests
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> SettleAsync(HttpClient client, string id)
    {
        for (var i = 0; i < 600; i++)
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

    private static async Task<byte[]> ClipAsync(HttpClient client)
    {
        var created = await ReadAsync(await client.PostAsync("/v1/videos", new StringContent(
            JsonSerializer.Serialize(new { model = ImageFixture.VideoModel, prompt = "a face", seconds = 5 }),
            Encoding.UTF8,
            "application/json")));

        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("completed", (await SettleAsync(client, id)).GetProperty("status").GetString());

        return await (await client.GetAsync($"/v1/videos/{id}/content")).Content.ReadAsByteArrayAsync();
    }

    private static MultipartFormDataContent Form(byte[] clip, double voiceSeconds, string? consent = "true", string? prompt = null, string model = ImageFixture.LipSyncModel)
    {
        var video = new ByteArrayContent(clip);
        video.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        var audio = new ByteArrayContent(FakeMediaVendor.Wav(voiceSeconds));
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        var form = new MultipartFormDataContent
        {
            { new StringContent(model), "model" },
            { video, "video", "my-interview.mp4" },
            { audio, "audio", "what-she-said.wav" }
        };

        if (consent is not null)
        {
            form.Add(new StringContent(consent), "consent");
        }

        if (prompt is not null)
        {
            form.Add(new StringContent(prompt), "prompt");
        }

        return form;
    }

    private static async Task<JsonElement> SubmitAndSettleAsync(HttpClient client, MultipartFormDataContent form)
    {
        var response = await client.PostAsync("/v1/videos/lipsync", form);
        var created = await ReadAsync(response);

        Assert.True(response.IsSuccessStatusCode, created.ToString());
        Assert.StartsWith("video_", created.GetProperty("id").GetString());

        return await SettleAsync(client, created.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task AClipAndAVoiceComeBackAsOneClipAsLongAsTheVoiceFetchedOnce()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var clip = await ClipAsync(mesh.Client);

        // Two seconds of voice over a five-second clip: the answer is the voice's length, 32 frames at 16 fps.
        var settled = await SubmitAndSettleAsync(mesh.Client, Form(clip, 2));

        Assert.Equal("completed", settled.GetProperty("status").GetString());
        Assert.Equal(ImageFixture.LipSyncModel, settled.GetProperty("model").GetString());
        Assert.Equal(2.0, settled.GetProperty("seconds").GetDouble(), 2);

        var id = settled.GetProperty("id").GetString()!;
        var content = await mesh.Client.GetAsync($"/v1/videos/{id}/content");
        var bytes = await content.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal("ftyp", Encoding.ASCII.GetString(bytes, 4, 4));
        Assert.Equal(HttpStatusCode.Gone, (await mesh.Client.GetAsync($"/v1/videos/{id}/content")).StatusCode);

        // Metered on the frames the model drew, at one pass each: 832×480×32×1.
        var aggregate = Assert.Single(await mesh.Ledger.QueryAsync(new UsageQuery()), row => row.Model == ImageFixture.LipSyncModel);
        Assert.Equal(832d * 480 * 32 / 1e6, aggregate.MegapixelSteps, 1);
        Assert.Equal(2.0, aggregate.VideoSeconds, 3);

        Assert.True(mesh.Registry.Snapshot(DateTimeOffset.UtcNow).Count > 0);
        Assert.Equal(0, mesh.ScratchEntryCount());
    }

    [Fact]
    public async Task ALongVoiceIsCutIntoSegmentsThatMeetEndToEndOnTwoNodesAndTheVoiceIsLaidOnce()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true, configureServices: services =>
            services.Configure<VideoSegmentOptions>(options => options.Enabled = true));
        await mesh.AddNodeAsync("second-node");
        var clip = await ClipAsync(mesh.Client);
        var before = (await mesh.Ledger.QueryAsync(new UsageQuery())).Sum(row => row.MegapixelSteps);

        // Ten seconds of voice: 160 frames, which the echo worker cuts into 50-frame pieces with no overlap (D6).
        var settled = await SubmitAndSettleAsync(mesh.Client, Form(clip, 10));

        Assert.True(settled.GetProperty("status").GetString() == "completed", settled.ToString());
        Assert.Equal(10.0, settled.GetProperty("seconds").GetDouble(), 2);
        Assert.Single(mesh.NodesNamedInLogs("planned: 4 segments of up to 50 frames over 160, overlap 0"));

        var back = mesh.NodesNamedInLogs("back from node");
        Assert.Equal(4, back.Count);
        Assert.Equal(2, back.Select(line => line[(line.IndexOf("back from node ", StringComparison.Ordinal) + 15)..].Split(';')[0].Trim()).Distinct().Count());

        // Every frame drawn once: no overlap means nothing is drawn twice and billed twice.
        var rows = await mesh.Ledger.QueryAsync(new UsageQuery());
        Assert.Equal(832d * 480 * 160 / 1e6, rows.Sum(row => row.MegapixelSteps) - before, 1);

        var log = string.Join(Environment.NewLine, mesh.Logs.Lines);
        Assert.DoesNotContain("my-interview.mp4", log);
        Assert.DoesNotContain("what-she-said.wav", log);
        Assert.Equal(0, mesh.ScratchEntryCount());
    }

    [Fact]
    public async Task TheEdgeRefusesJsonNoConsentAPromptAndAModelOfAnotherKindBeforeAnythingIsQueued()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var clip = await ClipAsync(mesh.Client);
        var before = (await mesh.Ledger.QueryAsync(new UsageQuery())).Count;

        var json = await mesh.Client.PostAsync("/v1/videos/lipsync", new StringContent(
            JsonSerializer.Serialize(new { model = ImageFixture.LipSyncModel, video = new { id = "video_123" }, consent = true }),
            Encoding.UTF8,
            "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, json.StatusCode);
        Assert.Contains("multipart/form-data", (await ReadAsync(json)).GetProperty("error").GetProperty("message").GetString());

        // D4: nobody stated that the people in the clip agreed, so nothing is made.
        foreach (var consent in new[] { null, "false" })
        {
            var refused = await mesh.Client.PostAsync("/v1/videos/lipsync", Form(clip, 2, consent));
            var error = (await ReadAsync(refused)).GetProperty("error");

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("consent", error.GetProperty("param").GetString());
        }

        var prompted = await mesh.Client.PostAsync("/v1/videos/lipsync", Form(clip, 2, prompt: "smile"));
        Assert.Equal(HttpStatusCode.BadRequest, prompted.StatusCode);
        Assert.Equal("prompt", (await ReadAsync(prompted)).GetProperty("error").GetProperty("param").GetString());

        // A model that edits clips is not one that syncs them: the router keys on (kind, model).
        var wrongKind = await mesh.Client.PostAsync("/v1/videos/lipsync", Form(clip, 2, model: ImageFixture.VideoEditModel));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, wrongKind.StatusCode);

        Assert.Equal(before, (await mesh.Ledger.QueryAsync(new UsageQuery())).Count);
        Assert.True(mesh.Registry.Snapshot(DateTimeOffset.UtcNow).Count > 0);
    }

    [Fact]
    public async Task ASoloNodeSyncsAClipAndRefusesInTheHubsWords()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true);
        var (host, cleanup) = await ImageFixture.SoloVideoAsync();

        try
        {
            var clip = await ClipAsync(host.Client);

            var synced = await SubmitAndSettleAsync(host.Client, Form(clip, 3));
            Assert.Equal("completed", synced.GetProperty("status").GetString());
            Assert.Equal(3.0, synced.GetProperty("seconds").GetDouble(), 2);

            // One parser in InferHub.Shared, so the two hosts refuse identically (57 D7).
            var hub = await mesh.Client.PostAsync("/v1/videos/lipsync", Form(clip, 2, consent: null));
            var solo = await host.Client.PostAsync("/v1/videos/lipsync", Form(clip, 2, consent: null));

            Assert.Equal(hub.StatusCode, solo.StatusCode);
            Assert.Equal((await ReadAsync(hub)).GetProperty("error").ToString(), (await ReadAsync(solo)).GetProperty("error").ToString());
        }
        finally
        {
            await host.DisposeAsync();
            cleanup.Dispose();
        }
    }
}
