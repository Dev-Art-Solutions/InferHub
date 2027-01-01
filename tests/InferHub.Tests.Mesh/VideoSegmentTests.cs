using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Services;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 190 end to end: one long clip cut into segments a node plans, the segments on whichever nodes are free, the join
/// on one of them — through a real hub, real nodes and real child processes.
/// </summary>
/// <remarks>
/// The long clip is made the way a caller would make one here: the echo worker's 81-frame clip, extended by 64 frames once
/// (145, two segments) or twice (209, three). The worker reads every segment's header at the join, so "the segments came
/// back in order and whole" is its measurement. Seams are a person's to watch, on the GPU rig, in the release notes.
/// </remarks>
[Collection("heavy-mesh")]
public class VideoSegmentTests
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> SettleAsync(HttpClient client, string id, int seconds = 30)
    {
        for (var i = 0; i < seconds * 20; i++)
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

    private static MultipartFormDataContent Form(byte[] clip, string prompt, byte[]? mask = null, string? seconds = null)
    {
        var video = new ByteArrayContent(clip);
        video.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");

        var form = new MultipartFormDataContent
        {
            { new StringContent(ImageFixture.VideoEditModel), "model" },
            { new StringContent(prompt), "prompt" },
            { video, "video", "my-long-walk.mp4" }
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

    private static async Task<string> SubmitAsync(HttpClient client, MultipartFormDataContent form, string route = "/v1/videos/edits")
    {
        var response = await client.PostAsync(route, form);
        var created = await ReadAsync(response);

        Assert.True(response.IsSuccessStatusCode, created.ToString());
        return created.GetProperty("id").GetString()!;
    }

    private static async Task<byte[]> ContentAsync(HttpClient client, string id) =>
        await (await client.GetAsync($"/v1/videos/{id}/content")).Content.ReadAsByteArrayAsync();

    /// <summary>81 frames from text, then 64 more per extension: 145 after one, 209 after two.</summary>
    private static async Task<byte[]> LongClipAsync(HttpClient client, int extensions)
    {
        var created = await ReadAsync(await client.PostAsync("/v1/videos", new StringContent(
            JsonSerializer.Serialize(new { model = ImageFixture.VideoModel, prompt = "a walk", seconds = 5 }),
            Encoding.UTF8,
            "application/json")));

        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("completed", (await SettleAsync(client, id)).GetProperty("status").GetString());
        var clip = await ContentAsync(client, id);

        for (var i = 0; i < extensions; i++)
        {
            var extended = await SubmitAsync(client, Form(clip, "the walk goes on", seconds: "4"), "/v1/videos/extensions");
            Assert.Equal("completed", (await SettleAsync(client, extended)).GetProperty("status").GetString());
            clip = await ContentAsync(client, extended);
        }

        return clip;
    }

    private static Action<IServiceCollection> Segments(int maxSegments = 24) =>
        services => services.Configure<VideoSegmentOptions>(options =>
        {
            options.Enabled = true;
            options.MaxSegments = maxSegments;
        });

    private const double SegmentUnits = 832d * 480 * 81 * 30 / 1e6;

    [Fact]
    public async Task ALongClipIsCutIntoSegmentsOnTwoNodesJoinedIntoOneAndMeteredPerSegment()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true, configureServices: Segments());
        await mesh.AddNodeAsync("second-node");
        var clip = await LongClipAsync(mesh.Client, extensions: 1);
        var before = (await mesh.Ledger.QueryAsync(new UsageQuery())).Sum(row => row.MegapixelSteps);

        var id = await SubmitAsync(mesh.Client, Form(clip, ImageFixture.KnownPrompt));
        var settled = await SettleAsync(mesh.Client, id);

        Assert.Equal("completed", settled.GetProperty("status").GetString());
        Assert.Equal(145 / 16d, settled.GetProperty("seconds").GetDouble(), 2);
        Assert.Equal("ftyp", Encoding.ASCII.GetString(await ContentAsync(mesh.Client, id), 4, 4));

        // The worker planned two 81-frame segments over 145 frames, overlapping by 8 and then by 17 (the last moved back).
        Assert.Single(mesh.NodesNamedInLogs("planned: 2 segments of up to 81 frames over 145, overlap 8"));

        var back = mesh.NodesNamedInLogs("back from node");
        Assert.Equal(2, back.Count);
        Assert.Equal(
            ["image-node", "second-node"],
            back.Select(line => line[(line.IndexOf("back from node ", StringComparison.Ordinal) + 15)..].Split(';')[0].Trim()).Order());

        // D5: two segments' megapixel-steps — the plan and the join denoised nothing — and the joined clip's seconds.
        var rows = await mesh.Ledger.QueryAsync(new UsageQuery());
        Assert.Equal(2 * SegmentUnits, rows.Sum(row => row.MegapixelSteps) - before, 1);

        var log = string.Join(Environment.NewLine, mesh.Logs.Lines);
        Assert.DoesNotContain(ImageFixture.KnownPrompt, log);
        Assert.DoesNotContain("my-long-walk.mp4", log);
        Assert.Equal(0, mesh.ScratchEntryCount());
    }

    [Fact]
    public async Task ANodeLostInTheMiddleOfASegmentCostsThatSegmentAndTheClipIsStillDelivered()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true, configureServices: Segments());
        var clip = await LongClipAsync(mesh.Client, extensions: 1);
        var before = (await mesh.Ledger.QueryAsync(new UsageQuery())).Sum(row => row.MegapixelSteps);

        // A node slow enough to be taken away mid-segment: 30 steps of 150 ms.
        await mesh.AddNodeAsync("slow-node", "--video-step-ms", "150");

        var id = await SubmitAsync(mesh.Client, Form(clip, "oil paint"));

        for (var i = 0; i < 200 && mesh.NodesNamedInLogs("back from node").Count == 0; i++)
        {
            await Task.Delay(50);
        }

        await mesh.StopNodeAsync("slow-node");
        var settled = await SettleAsync(mesh.Client, id);

        Assert.Equal("completed", settled.GetProperty("status").GetString());
        Assert.Equal(145 / 16d, settled.GetProperty("seconds").GetDouble(), 2);
        Assert.Single(mesh.NodesNamedInLogs("lost node slow-node during its segment"));
        Assert.Single(mesh.NodesNamedInLogs("Sent again (attempt 2 of 2)"));

        // The lost attempt is not on the bill: still two segments.
        var rows = await mesh.Ledger.QueryAsync(new UsageQuery());
        Assert.Equal(2 * SegmentUnits, rows.Sum(row => row.MegapixelSteps) - before, 1);
    }

    [Fact]
    public async Task ASegmentSentAgainWaitsForANodeThatJoinsLaterAndIsPlacedWithoutAnyOtherEvent()
    {
        // Found on the GPU rig: the only node was killed mid-segment and came back, and the segment was never sent, because
        // the sweeper woke the pump only for QUEUED jobs and a clip whose segment waits is running.
        await using var mesh = await ImageMesh.StartAsync(video: true, configureServices: Segments());
        var clip = await LongClipAsync(mesh.Client, extensions: 1);

        await mesh.AddNodeAsync("slow-node", "--video-step-ms", "150");
        await mesh.StopNodeAsync();

        var id = await SubmitAsync(mesh.Client, Form(clip, "oil paint"));

        for (var i = 0; i < 200; i++)
        {
            if ((await ReadAsync(await mesh.Client.GetAsync($"/v1/videos/{id}"))).GetProperty("progress").GetInt32() > 0)
            {
                break;
            }

            await Task.Delay(50);
        }

        await mesh.StopNodeAsync("slow-node");

        for (var i = 0; i < 100 && mesh.NodesNamedInLogs("Sent again").Count == 0; i++)
        {
            await Task.Delay(50);
        }

        Assert.Single(mesh.NodesNamedInLogs("Sent again (attempt 2 of 2)"));

        // Nothing is submitted, cancelled or finished after this: only the node joining, and the sweep the hub's
        // ImageJobSweeper runs every 5 s (this mesh has no hosted services, so the test is the timer).
        await mesh.AddNodeAsync("late-node");
        mesh.Jobs.Sweep();
        var settled = await SettleAsync(mesh.Client, id);

        Assert.Equal("completed", settled.GetProperty("status").GetString());
        Assert.Equal(145 / 16d, settled.GetProperty("seconds").GetDouble(), 2);
    }

    [Fact]
    public async Task ACancelStopsTheSegmentsStillRunningAndNothingIsMetered()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true, configureServices: Segments());
        var clip = await LongClipAsync(mesh.Client, extensions: 2);
        var before = (await mesh.Ledger.QueryAsync(new UsageQuery())).Count;

        await mesh.StopNodeAsync();
        await mesh.AddNodeAsync("slow-a", "--video-step-ms", "150");
        await mesh.AddNodeAsync("slow-b", "--video-step-ms", "150");

        var id = await SubmitAsync(mesh.Client, Form(clip, "oil paint"));

        for (var i = 0; i < 200; i++)
        {
            var video = await ReadAsync(await mesh.Client.GetAsync($"/v1/videos/{id}"));

            if (video.GetProperty("progress").GetInt32() > 0)
            {
                break;
            }

            await Task.Delay(50);
        }

        // The registry's cancel, not DELETE: DELETE also drops the record, and the state is what this asserts.
        Assert.True(InferHub.Shared.Images.VideoRenderer.TryParseIdentifier(id, out var jobId));
        Assert.True(mesh.Jobs.Cancel(jobId, mesh.ClientId));
        var settled = await SettleAsync(mesh.Client, id);

        // OpenAI's video has no `cancelled` status: a cancelled clip is `failed` with the code that says why.
        Assert.Equal("failed", settled.GetProperty("status").GetString());
        Assert.Equal("cancelled", settled.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(InferHub.Shared.Contracts.ImageJobStates.Cancelled, mesh.Jobs.Store.Peek(jobId)!.State);
        Assert.Empty(mesh.NodesNamedInLogs("back from node"));
        Assert.Equal(before, (await mesh.Ledger.QueryAsync(new UsageQuery())).Count);
    }

    [Fact]
    public async Task AClipThatFitsIsSentWholeAndWithSegmentsOffNothingIsPlanned()
    {
        await using (var mesh = await ImageMesh.StartAsync(video: true, configureServices: Segments()))
        {
            var clip = await LongClipAsync(mesh.Client, extensions: 0);
            var settled = await SettleAsync(mesh.Client, await SubmitAsync(mesh.Client, Form(clip, "oil paint")));

            Assert.Equal("completed", settled.GetProperty("status").GetString());
            Assert.Equal(81 / 16d, settled.GetProperty("seconds").GetDouble(), 2);
            Assert.Single(mesh.NodesNamedInLogs("planned: whole, 81 frames"));

            // An explicit `seconds` edits the start of the clip and is never planned (D1).
            var start = await SettleAsync(mesh.Client, await SubmitAsync(mesh.Client, Form(clip, "oil paint", seconds: "5")));
            Assert.Equal("completed", start.GetProperty("status").GetString());
            Assert.Single(mesh.NodesNamedInLogs("planned:"));
        }

        // D1: off, a long clip goes to the worker as v3.150 sent it — the echo answers 81 frames, the real one refuses it.
        await using var off = await ImageMesh.StartAsync(video: true);
        var longClip = await LongClipAsync(off.Client, extensions: 1);
        var plain = await SettleAsync(off.Client, await SubmitAsync(off.Client, Form(longClip, "oil paint")));

        Assert.Equal("completed", plain.GetProperty("status").GetString());
        Assert.Equal(81 / 16d, plain.GetProperty("seconds").GetDouble(), 2);
        Assert.Empty(off.NodesNamedInLogs("planned:"));
    }

    [Fact]
    public async Task AClipLongerThanTheHubsCeilingAndABadMaskAreRefusedByThePlanBeforeAnySegment()
    {
        await using var mesh = await ImageMesh.StartAsync(video: true, configureServices: Segments(maxSegments: 2));
        var clip = await LongClipAsync(mesh.Client, extensions: 2);

        var tooLong = await SettleAsync(mesh.Client, await SubmitAsync(mesh.Client, Form(clip, "oil paint")));
        Assert.Equal("failed", tooLong.GetProperty("status").GetString());
        Assert.Contains("at most 2 (Images:Video:Segments:MaxSegments)", tooLong.GetProperty("error").GetProperty("message").GetString());

        var badMask = await SettleAsync(mesh.Client, await SubmitAsync(mesh.Client, Form(clip, "lava", TestPng.Mask(512, 512))));
        Assert.Equal("failed", badMask.GetProperty("status").GetString());
        Assert.Contains("a mask must be the clip's size", badMask.GetProperty("error").GetProperty("message").GetString());

        Assert.Empty(mesh.NodesNamedInLogs("back from node"));
    }
}
