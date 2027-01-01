using System.Text;
using System.Text.Json;

// The echo worker: a real child process that speaks the phase-41 tool protocol and can be told to
// fail in every way the runtime claims to survive. Every behaviour below exists because a test
// asserts it; nothing here is a demonstration.
//
//   inferhub-echo-worker [--no-ready] [--exit-on-start] [--slow-ready <ms>]
//                        [--capabilities <kind>:<model>,<model>;<kind>:<model>]
//                        [--audio-fail <code>] [--audio-no-segments] [--audio-delay-ms <n>]
//                        [--speech-chunk-bytes <n>] [--speech-seconds <d>] [--speech-rate-shift]
//                        [--speech-no-audio]
//                        [--image-fail <code>] [--image-pad-bytes <n>]
//                        [--image-projection equirectangular] [--image-seam wrap|break]
//                        [--image-no-auto-trigger] [--image-repair-worse]
//                        [--video-fail <code>] [--video-step-ms <n>] [--video-pad-bytes <n>]
//                        [--redeclare-on-ping <kind>:<model>,<model>] [--wedge-on-ping]
//                        [--fetching <model>,<model>]
//
// Phase 42 added two behaviours that are chosen by the request's *capability* rather than by a
// "behaviour" field, because the audio edge builds the worker payload itself and a client cannot
// reach into it:
//
//   transcribe  answer with a canned verbose transcript (text + segments + duration)
//   speak       write a real RIFF wav into the scratch directory and name it back; refuse any
//               response_format other than wav/pcm with an `unsupported_format` code, which is how
//               a box with no ffmpeg behaves and is what the edge renders as a 400
//   image       (phase 46) write `n` real PNGs into the scratch directory and name them back, with
//               the width, height, steps and seed reported per image; refuse a size outside the
//               fixture's aspect buckets with `invalid_request` naming them, which is how a real
//               diffusion recipe answers and is the path the edge deliberately leaves to the worker
//   image-edit  (phase 50) the same, after READING the `image` and `mask` files the node wrote into
//               the scratch directory: the mask's size and its alpha channel are checked here
//               because the hub never opened either of them, and the steps reported are the ones
//               `strength` actually runs rather than the ones that were asked for
//   video       (phase 57) write a real ISO-BMFF container into the scratch directory and name it
//               back, reporting the geometry, the frame count, the fps and the MEASURED duration;
//               refuse a size outside the buckets and a duration outside the offered list, both
//               with `invalid_request` naming the list. The container is well-formed and its
//               samples are padding — see Mp4, which says so rather than implying a codec
//
// Behaviours are asked for in the request payload's "behaviour" field:
//   (absent)   echo the payload back
//   chunks     emit "count" chunk frames, then a result
//   sleep      sleep "seconds" then answer  (drives requestTimeoutSeconds)
//   wedge      never answer, never exit     (drives the kill path)
//   exit       Environment.Exit mid-request (drives the died-mid-request path)
//   error      answer with an error frame   (a failed job, a live worker)
//   stderr     write "message" to stderr, then answer
//   env        answer with the value of the environment variable named in "name" — or null.
//              This is the probe for the D3 environment-inheritance test, and it must run in a
//              real process to mean anything.
//   read       (phase 83) open the file named in "path" itself, in the worker process, and answer
//              with whether it succeeded and (if so) its content. The probe for the bubblewrap
//              sandbox test — "escape" asks the NODE to open a path the worker only names, which
//              proves the application-level scratch check; this proves the OS-level one.
//   files      read every input file, write one output file into the scratch directory, and name
//              it back in the result
//   digest     (phase 53) read every input file and answer with its size and SHA-256 — and nothing
//              else. `files` echoes the whole file back, which is unusable for a streamed upload:
//              the answer would have to come back through the response path, which is still bounded
//              by Tools:MaxAttachmentBytes. A fixed-size digest is what lets a test assert that
//              300 MB arrived byte for byte without sending 300 MB back.

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
};

var arguments = Args.Parse(args);

var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

if (arguments.ExitOnStart)
{
    return 3;
}

// stdout is the protocol and one frame is one line, so a progress frame written from a request
// task must not interleave with the read loop's own writes.
var writeLock = new object();

void Send(object frame)
{
    lock (writeLock)
    {
        stdout.WriteLine(JsonSerializer.Serialize(frame, json));
    }
}

// Phase 48. Models this worker has "pulled", so a second pull of the same one coalesces into
// "already-present" rather than pretending to download it again — which is the behaviour a real
// worker has, because it checks its readiness marker first.
var pulledModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

// Phase 47. The requests currently running, so a `cancel` frame can find one.
var inFlight = new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>();
Task? current = null;

while (await stdin.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line))
    {
        continue;
    }

    JsonElement frame;

    try
    {
        frame = JsonDocument.Parse(line).RootElement;
    }
    catch (JsonException)
    {
        // A worker that dies on a line it does not understand is a worker that dies on the day
        // somebody adds a field. Ignore it.
        continue;
    }

    var type = frame.TryGetProperty("type", out var t) ? t.GetString() : null;

    switch (type)
    {
        case "hello":
            if (arguments.SlowReadyMs > 0)
            {
                await Task.Delay(arguments.SlowReadyMs);
            }

            if (arguments.NoReady)
            {
                // Deliberately silent. The node must kill this after startTimeoutSeconds rather
                // than wait on a read that will never return.
                continue;
            }

            if (arguments.Fetching is { Length: > 0 } fetching)
            {
                // v3.52: "and I am still downloading these", the diffusion worker's shape. The
                // --redeclare-on-ping below is then the fetch landing, and it carries no list.
                Send(new { type = "ready", protocol = 1, capabilities = arguments.Capabilities, fetching });
                continue;
            }

            Send(new
            {
                type = "ready",
                protocol = 1,
                capabilities = arguments.Capabilities
            });
            continue;

        case "ping":
            if (arguments.WedgeOnPing)
            {
                // Alive, and no longer answering. `IsAlive` is true, so only the liveness probe can
                // tell — which is the case phase-41 D6 wrote the probe for.
                continue;
            }

            // A LATE READY, before the pong (v3.14.1). A worker whose answer to "what can you do"
            // changed while it ran — weights that finished downloading — says so out of band, and
            // an idle worker's stdout is only drained by this probe. Emitting it here rather than
            // on a timer makes the test deterministic.
            if (arguments.RedeclareOnPing is { } later)
            {
                arguments = arguments with { RedeclareOnPing = null };
                Send(new { type = "ready", protocol = 1, capabilities = later });
            }

            Send(new { type = "pong" });
            continue;

        case "request":
            // Phase 47. A request is handled on a background task so the read loop stays free to
            // pick up the `cancel` frame that arrives while it is running. A worker that only reads
            // between requests cannot be cancelled at all, which is the single most common way a
            // first cancellable worker is written wrong — and it looks exactly like a hang.
            {
                var id = frame.TryGetProperty("id", out var requestId) ? requestId.GetString() : null;
                var cancellation = new CancellationTokenSource();

                if (id is not null)
                {
                    inFlight[id] = cancellation;
                }

                current = HandleRequestAsync(frame, cancellation.Token).ContinueWith(
                    finished =>
                    {
                        if (id is not null)
                        {
                            inFlight.TryRemove(id, out _);
                        }

                        cancellation.Dispose();
                        _ = finished;
                    },
                    TaskScheduler.Default);
            }

            continue;

        case "cancel":
            {
                var id = frame.TryGetProperty("id", out var requestId) ? requestId.GetString() : null;

                if (id is not null && inFlight.TryGetValue(id, out var cancellation))
                {
                    if (arguments.IgnoreCancel)
                    {
                        // Deliberately deaf, so the node's cancel grace has something real to
                        // expire against and the terminate-and-restart path is exercised by a
                        // process that actually refuses rather than by a mock that pretends to.
                        continue;
                    }

                    cancellation.Cancel();
                }
            }

            continue;

        default:
            continue;
    }
}

// Let a request that is still running finish writing its frame before stdout goes away.
if (current is not null)
{
    try
    {
        await current.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (Exception)
    {
    }
}

return 0;

async Task HandleRequestAsync(JsonElement frame, CancellationToken cancellationToken)
{
    var id = frame.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
    var payload = frame.TryGetProperty("payload", out var p) && p.ValueKind is not JsonValueKind.Null
        ? p
        : default;

    var behaviour = payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("behaviour", out var b)
            ? b.GetString()
            : null;

    var capability = frame.TryGetProperty("capability", out var kind) ? kind.GetString() : null;

    // Phase 48. A hub-issued model command reaches a tool as a request whose payload names an `op`,
    // and answering it here is what makes the whole pull path — coalescing, the SSE relay, a
    // progress bar in the console — testable with no GPU, no network and no weights. Same
    // discipline as phase 41's echo worker and phase 47's slow image mode.
    if (payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("op", out var opElement)
        && opElement.GetString() is { } op and ("pull" or "delete"))
    {
        await HandleModelCommandAsync(id, op, frame, payload, cancellationToken);
        return;
    }

    if (behaviour is null && capability is "transcribe" or "speak")
    {
        await HandleAudioAsync(id, capability, payload, frame);
        return;
    }

    if (behaviour is null && capability is "image" or "image-edit")
    {
        await HandleImageAsync(id, payload, frame, cancellationToken);
        return;
    }

    if (behaviour is null && capability is "video")
    {
        await HandleVideoAsync(id, payload, frame, cancellationToken);
        return;
    }

    if (behaviour is null && capability is "lipsync")
    {
        await HandleLipSyncAsync(id, payload, frame, cancellationToken);
        return;
    }

    if (behaviour is null && capability is "video-edit")
    {
        await HandleVideoEditAsync(id, payload, frame, cancellationToken);
        return;
    }

    switch (behaviour)
    {
        case "chunks":
        {
            var count = payload.TryGetProperty("count", out var c) ? c.GetInt32() : 3;

            for (var i = 0; i < count; i++)
            {
                Send(new { type = "chunk", id, payload = new { index = i } });
            }

            Send(new { type = "result", id, payload = new { chunks = count } });
            return;
        }

        case "sleep":
        {
            var seconds = payload.TryGetProperty("seconds", out var s) ? s.GetDouble() : 1.0;
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            Send(new { type = "result", id, payload = new { slept = seconds } });
            return;
        }

        case "wedge":
            // Accepted and never answered. The request deadline is the only thing that ends this.
            await Task.Delay(Timeout.Infinite);
            return;

        case "exit":
        {
            var code = payload.TryGetProperty("code", out var e) ? e.GetInt32() : 9;
            stdout.Flush();
            Environment.Exit(code);
            return;
        }

        case "error":
        {
            var message = payload.TryGetProperty("message", out var m) ? m.GetString() : "the echo worker was asked to fail";
            Send(new { type = "error", id, message });
            return;
        }

        case "stderr":
        {
            var message = payload.TryGetProperty("message", out var m) ? m.GetString() : "echo worker stderr";
            await Console.Error.WriteLineAsync(message);
            await Console.Error.FlushAsync();
            Send(new { type = "result", id, payload = new { wroteToStderr = true } });
            return;
        }

        case "env":
        {
            var name = payload.TryGetProperty("name", out var n) ? n.GetString() : null;
            var value = name is null ? null : Environment.GetEnvironmentVariable(name);

            // "present: false" rather than omitting the key: a test that asserts on an absent
            // field cannot tell "not leaked" from "the worker did not answer the question".
            Send(new
            {
                type = "result",
                id,
                payload = new { name, present = value is not null, value }
            });
            return;
        }

        case "read":
        {
            // Phase 83. Unlike "escape" (which names a path back and asks the NODE to open it,
            // testing the application-level scratch-directory check), this behaviour opens the path
            // itself, IN THE WORKER PROCESS — the only way to prove bwrap's filesystem namespace is
            // real rather than a check this codebase remembered to add. A sandboxed worker sees
            // "No such file or directory" for anything outside its declared binds, because the path
            // does not exist in its mount namespace at all; an unsandboxed one reads it happily.
            var path = payload.TryGetProperty("path", out var pth) ? pth.GetString() : null;
            string? content = null;
            string? error = null;

            try
            {
                content = path is null ? null : await File.ReadAllTextAsync(path, cancellationToken);
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
            }

            Send(new
            {
                type = "result",
                id,
                payload = new { present = content is not null, content, error }
            });
            return;
        }

        case "escape":
        {
            // Names a file outside the scratch directory. The node must refuse to read it — this
            // is the one behaviour where the worker is the adversary, and the check that stops it
            // has to be exercised by a real child process naming a real path.
            var path = payload.TryGetProperty("path", out var pth) ? pth.GetString() : null;

            Send(new
            {
                type = "result",
                id,
                payload = new { escaped = true },
                files = new[] { new { name = "stolen", mediaType = "text/plain", path } }
            });
            return;
        }

        case "digest":
        {
            // Phase 53. Streamed in, hashed here, and only the hash comes back — so the assertion
            // is real fidelity rather than a length, at a size the response path could never carry.
            var digests = new List<object>();

            if (frame.TryGetProperty("files", out var streamed) && streamed.ValueKind is JsonValueKind.Array)
            {
                foreach (var file in streamed.EnumerateArray())
                {
                    var path = file.GetProperty("path").GetString()!;

                    await using var stream = File.OpenRead(path);
                    var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken);

                    digests.Add(new
                    {
                        name = file.GetProperty("name").GetString(),
                        mediaType = file.TryGetProperty("mediaType", out var mt) ? mt.GetString() : null,
                        bytes = new FileInfo(path).Length,
                        sha256 = Convert.ToHexString(hash).ToLowerInvariant()
                    });
                }
            }

            Send(new { type = "result", id, payload = new { digested = digests } });
            return;
        }

        case "files":
        {
            var scratch = frame.TryGetProperty("scratch", out var s) ? s.GetString() : null;
            var inputs = new List<object>();

            if (frame.TryGetProperty("files", out var files) && files.ValueKind is JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray())
                {
                    var path = file.GetProperty("path").GetString()!;
                    var bytes = await File.ReadAllBytesAsync(path);

                    inputs.Add(new
                    {
                        name = file.GetProperty("name").GetString(),
                        bytes = bytes.Length,
                        text = Encoding.UTF8.GetString(bytes)
                    });
                }
            }

            object? outputs = null;

            if (scratch is not null)
            {
                var outPath = Path.Combine(scratch, "echo-output.txt");
                await File.WriteAllTextAsync(outPath, $"echoed {inputs.Count} file(s)");
                outputs = new[]
                {
                    new { name = "echo-output.txt", mediaType = "text/plain", path = outPath }
                };
            }

            Send(new
            {
                type = "result",
                id,
                payload = new { received = inputs },
                files = outputs
            });
            return;
        }

        default:
            Send(new
            {
                type = "result",
                id,
                payload = new
                {
                    tool = "echo",
                    capability = frame.TryGetProperty("capability", out var cap) ? cap.GetString() : null,
                    model = frame.TryGetProperty("model", out var mod) ? mod.GetString() : null,
                    echoed = payload.ValueKind is JsonValueKind.Undefined ? null : (object)payload
                }
            });
            return;
    }
}

// ---- phase 42: the audio behaviours ------------------------------------------------------------

async Task HandleAudioAsync(string? id, string capability, JsonElement payload, JsonElement frame)
{
    // Phase 89. An audio answer that takes real time, so the hub's per-capability dispatch deadline
    // can run out on the OpenAI audio routes (the payload there is the caller's, not a `behaviour`).
    if (arguments.AudioDelayMs > 0)
    {
        await Task.Delay(arguments.AudioDelayMs);
    }

    if (arguments.AudioFailCode is { } code)
    {
        // A worker naming which *kind* of failure this was. The edge renders a 400 for a client
        // error and a 502 for anything else, without ever reading this message.
        Send(new { type = "error", id, code, message = $"the echo worker was asked to fail with {code}" });
        return;
    }

    if (capability == "transcribe")
    {
        // A canned verbose transcript. The distinctive phrase is what AudioPrivacyTests looks for
        // in the logs and the ledger — it must appear in the response and nowhere else.
        var segments = arguments.AudioNoSegments
            ? Array.Empty<object>()
            :
            [
                new { id = 0, start = 0.0, end = 1.5, text = " The quick brown fox" },
                new { id = 1, start = 1.5, end = 3.25, text = " jumps over the lazy dog." }
            ];

        Send(new
        {
            type = "result",
            id,
            payload = new
            {
                text = "The quick brown fox jumps over the lazy dog.",
                language = "en",
                duration = 3.25,
                segments
            }
        });

        return;
    }

    var format = payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("response_format", out var f)
            ? f.GetString() ?? "wav"
            : "wav";

    if (format is not ("wav" or "pcm"))
    {
        // Exactly how a box without ffmpeg behaves: it refuses and names what it can do. Never a
        // substitution — an mp3 that is really a wav is a corrupted file with a confident content
        // type, and the caller finds out in a media player.
        Send(new
        {
            type = "error",
            id,
            code = "unsupported_format",
            message = $"this worker cannot produce '{format}'. It can produce: wav, pcm"
        });

        return;
    }

    var characters = payload.TryGetProperty("input", out var text) ? (text.GetString() ?? string.Empty).Length : 0;

    // ---- phase 70: the streamed answer ---------------------------------------------------------
    //
    // Raw PCM in `chunk` frames, headerless whatever the caller asked for, because the wav header
    // is the edge's 44 bytes and it is written from the rate on the first frame (70 D4). The
    // switches exist to produce the three failures a happy worker cannot: a frame over the wire
    // limit, a rate that changes halfway, and a stream with nothing in it.
    if (payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("stream_format", out var streamFormat)
        && streamFormat.ValueKind is JsonValueKind.String)
    {
        if (arguments.SpeechNoAudio)
        {
            Send(new { type = "result", id, payload = new { format = "pcm", characters, stream = true } });
            return;
        }

        var pcm = Wav.Pcm(arguments.SpeechSeconds > 0 ? arguments.SpeechSeconds : 0.25);
        var size = arguments.SpeechChunkBytes > 0 ? arguments.SpeechChunkBytes : 4096;
        var rate = 16000;

        for (var offset = 0; offset < pcm.Length; offset += size)
        {
            var slice = pcm[offset..Math.Min(offset + size, pcm.Length)];

            Send(new
            {
                type = "chunk",
                id,
                payload = new
                {
                    audio = Convert.ToBase64String(slice),
                    sampleRate = rate,
                    sampleWidth = 2,
                    channels = 1
                }
            });

            if (arguments.SpeechRateShift)
            {
                // Only ever after the first, so the edge has already committed a header built on
                // the rate this one contradicts — which is the case worth refusing.
                rate = 24000;
            }
        }

        Send(new
        {
            type = "result",
            id,
            payload = new { format = "pcm", characters, bytes = pcm.Length, stream = true }
        });

        return;
    }

    var scratch = frame.TryGetProperty("scratch", out var s) ? s.GetString() : null;

    if (scratch is null)
    {
        Send(new { type = "error", id, message = "no scratch directory" });
        return;
    }

    var name = format == "wav" ? "speech.wav" : "speech.pcm";
    var path = Path.Combine(scratch, name);
    await File.WriteAllBytesAsync(path, format == "wav" ? Wav.Silence(0.25) : Wav.Pcm(0.25));

    Send(new
    {
        type = "result",
        id,
        payload = new { format, characters },
        files = new[]
        {
            new { name, mediaType = format == "wav" ? "audio/wav" : "audio/pcm", path }
        }
    });
}

// ---- phase 48: model commands ------------------------------------------------------------------

/// <summary>
/// A <c>pull</c> or a <c>delete</c> against this worker's model catalogue.
/// </summary>
/// <remarks>
/// <para>
/// A pull emits a <c>chunk</c> per step with a <c>status</c> string and ends with a result — the
/// same shape the diffusion worker produces, so what the node relays onto the phase-26 progress
/// channel is exercised for real rather than stubbed.
/// </para>
/// <para>
/// <b>The status carries no percentage, deliberately.</b> Hugging Face gives no download callback,
/// and a denominator a worker had to guess is a number a dashboard would happily plot — phase-28
/// D5's line. What it reports instead is a fact: how much has landed.
/// </para>
/// </remarks>
async Task HandleModelCommandAsync(
    string? id,
    string op,
    JsonElement frame,
    JsonElement payload,
    CancellationToken cancellationToken)
{
    var model = frame.TryGetProperty("model", out var m) ? m.GetString() ?? "unknown" : "unknown";

    if (payload.TryGetProperty("fail", out var fail) && fail.ValueKind is JsonValueKind.String)
    {
        Send(new { type = "error", id, code = "model_unavailable", message = fail.GetString() });
        return;
    }

    if (op is "delete")
    {
        pulledModels.Remove(model);
        Send(new { type = "result", id, payload = new { model, status = "deleted", freedBytes = 4096 } });
        return;
    }

    if (!pulledModels.Add(model))
    {
        Send(new { type = "chunk", id, payload = new { status = "already-present", model } });
        Send(new { type = "result", id, payload = new { model, status = "already-present", ready = true } });
        return;
    }

    var stepMs = payload.TryGetProperty("stepMs", out var ms) && ms.ValueKind is JsonValueKind.Number
        ? ms.GetInt32()
        : 5;

    foreach (var landed in new[] { 128, 512, 1024 })
    {
        await Task.Delay(stepMs, cancellationToken);
        Send(new { type = "chunk", id, payload = new { status = $"downloading ({landed} MiB)", model, mib = landed } });
    }

    Send(new { type = "chunk", id, payload = new { status = "verifying", model } });
    Send(new { type = "result", id, payload = new { model, status = "ready", ready = true } });
}

// ---- phase 46: the image behaviour -------------------------------------------------------------

/// <summary>
/// Answers an <c>image</c> job with real PNG files written into the scratch directory.
/// </summary>
/// <remarks>
/// <para>
/// The <b>sizes</b> this fixture accepts are a stand-in for a recipe's aspect buckets, and it
/// refuses anything else with <c>invalid_request</c> naming them — which is how a real diffusion
/// worker answers, and is the path phase 46 deliberately left to the worker rather than to the edge:
/// a recipe is a file on the node and the hub has no model catalogue until phase 48.
/// </para>
/// <para>
/// The bytes are a real PNG with a real IHDR, because the alternative is a test that passes on 200
/// bytes of zeros. Phase 42 learned this with a WAV header and it is the same lesson.
/// </para>
/// </remarks>
async Task HandleImageAsync(string? id, JsonElement payload, JsonElement frame, CancellationToken cancellationToken)
{
    if (arguments.ImageFailCode is { } failure)
    {
        Send(new { type = "error", id, code = failure, message = $"the echo worker was asked to fail with {failure}" });
        return;
    }

    // Phase 50. An edit or a variation, and what makes it worth exercising here is what a real
    // worker does that a stub cannot: it READS THE INPUT FILES the node wrote into the scratch
    // directory, checks the mask against the image, and refuses with the code the edge renders. The
    // hub never opened either of them — nothing in InferHub's C# decodes a pixel — so this is the
    // only place the mask convention and the size check are actually enforced.
    var operation = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("op", out var opField)
        ? opField.GetString() ?? "generate"
        : "generate";

    Edited? edited = null;

    if (operation is "edit" or "variation")
    {
        var (result, error) = await ReadEditInputsAsync(payload, frame);

        if (error is not null)
        {
            Send(new { type = "error", id, code = "invalid_request", message = error });
            return;
        }

        edited = result;
    }

    // Phase 49. An equirectangular fixture recipe: 2:1 buckets only, a projection on every result,
    // a measured seam, and the trigger phrase appended when the prompt lacks it.
    var equirectangular = arguments.ImageProjection == "equirectangular";
    var projection = equirectangular ? "equirectangular" : "flat";

    // An edit with no `size` takes the input picture's own dimensions, exactly as the real worker
    // does: a caller who sends a 512×512 photograph and names no size means "this size", and
    // substituting the recipe's default would silently rescale their picture.
    var width = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("width", out var w) && w.ValueKind is JsonValueKind.Number
        ? w.GetInt32()
        : edited?.Width ?? (equirectangular ? 1024 : 512);

    var height = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("height", out var h) && h.ValueKind is JsonValueKind.Number
        ? h.GetInt32()
        : edited?.Height ?? 512;

    if (equirectangular)
    {
        if ((width, height) is not ((1024, 512) or (2048, 1024) or (640, 320)))
        {
            // The REASON, not only the list. A wrong size on a flat recipe gives you duplicated
            // limbs; a non-2:1 size here gives you a picture that looks perfectly fine and wraps
            // wrongly, and the person who finds out is wearing a headset three days later.
            Send(new
            {
                type = "error",
                id,
                code = "invalid_request",
                message = $"this recipe renders 360-degree equirectangular panoramas, which are always 2:1 " +
                          $"(360 degrees of longitude over 180 of latitude), so it cannot render {width}x{height}. " +
                          "It was trained on: 1024x512, 2048x1024, 640x320. A non-2:1 render does not fail — it " +
                          "wraps wrongly in a viewer, which is why this is refused rather than attempted."
            });

            return;
        }
    }
    else if ((width, height) is not ((512, 512) or (768, 768) or (1024, 1024) or (640, 384)))
    {
        Send(new
        {
            type = "error",
            id,
            code = "invalid_request",
            message = $"this recipe cannot render {width}x{height}. It was trained on: 512x512, 768x768, 1024x1024, 640x384"
        });

        return;
    }

    var steps = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("steps", out var st) && st.ValueKind is JsonValueKind.Number
        ? st.GetInt32()
        : 30;

    // Phase 55. What the caller asked for, against what the operator permits — and every refusal
    // before a single step, because a refusal after two minutes of GPU is the worst place to learn
    // about a header the node was never going to honour.
    var askedRepair = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("seam_repair", out var sr)
        ? (sr.GetString() ?? string.Empty).Trim().ToLowerInvariant()
        : string.Empty;

    var permittedRepair =
        (Environment.GetEnvironmentVariable("INFERHUB_IMAGE_SEAM_REPAIR") ?? "off").Trim().ToLowerInvariant();

    if (askedRepair is not ("" or "off"))
    {
        if (askedRepair is not ("blend" or "diffuse"))
        {
            Send(new
            {
                type = "error",
                id,
                code = "invalid_request",
                message = $"seam repair '{askedRepair}' is not a mechanism. Use 'blend' (a wrapped feather " +
                          "across the join: milliseconds, no steps) or 'diffuse' (an inpainting pass over the " +
                          "join: slower, billed as steps)."
            });

            return;
        }

        if (!equirectangular)
        {
            Send(new
            {
                type = "error",
                id,
                code = "invalid_request",
                message = "this recipe renders flat images, which do not wrap and therefore have no seam to repair."
            });

            return;
        }

        if (permittedRepair != "any" && permittedRepair != askedRepair)
        {
            Send(new
            {
                type = "error",
                id,
                code = "invalid_request",
                message = $"seam repair '{askedRepair}' is not permitted on this node: Tools:Image:SeamRepair " +
                          $"is '{permittedRepair}'. Set it to '{askedRepair}' or to 'any' on the node that serves this recipe."
            });

            return;
        }
    }
    else
    {
        askedRepair = string.Empty;
    }

    // Phase 88. The same refusals the real worker makes, before a step, so the mesh can prove the
    // header travels and the flat-recipe refusal reaches the caller. The strip itself is a plain
    // raster of the right shape: the arithmetic is the real worker's, and CubemapReprojectionTests
    // runs that.
    var askedReproject = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("reproject", out var rp)
        ? (rp.GetString() ?? string.Empty).Trim().ToLowerInvariant()
        : string.Empty;

    if (askedReproject is "off")
    {
        askedReproject = string.Empty;
    }

    if (askedReproject.Length > 0)
    {
        var refusal = askedReproject != "cubemap"
            ? $"reprojection '{askedReproject}' is not one this worker knows. Use 'cubemap' (six square faces in one strip, +X -X +Y -Y +Z -Z)."
            : !equirectangular
                ? "this recipe renders flat images, which are not 360-degree panoramas and therefore cannot be cut into a cubemap."
                : null;

        if (refusal is not null)
        {
            Send(new { type = "error", id, code = "invalid_request", message = refusal });
            return;
        }
    }

    // What actually runs, and therefore what is reported and metered (phase-50 D3): an
    // image-to-image pass enters the schedule at `int(steps × strength)`, so 30 steps at 0.6 is 18.
    var reportedSteps = edited is null ? steps : Math.Max(1, (int)(steps * edited.Strength));

    // A `diffuse` repair is a second pass, and its steps are in the total from the FIRST progress
    // frame (phase-55 D6) — a bar that reaches 100% and then starts again has lied once. `blend`
    // runs no steps and adds none, which is the whole reason it can be asked for casually (D5).
    var repairSteps = askedRepair == "diffuse" ? Math.Max(1, (int)(steps * 0.4)) : 0;
    reportedSteps += repairSteps;

    var count = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("n", out var n) && n.ValueKind is JsonValueKind.Number
        ? n.GetInt32()
        : 1;

    var seed = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("seed", out var s) && s.ValueKind is JsonValueKind.Number
        ? s.GetInt64()
        : 4242;

    var scratch = frame.TryGetProperty("scratch", out var sc) ? sc.GetString() : null;

    if (scratch is null)
    {
        Send(new { type = "error", id, message = "no scratch directory" });
        return;
    }

    // Phase 47. `--image-step-ms N` makes each diffusion step take real time and emit a real
    // progress frame, which is what lets the whole job model — SSE, monotonic progress, cooperative
    // cancel, a worker that stays warm — be tested on a machine with no GPU and no weights. Every
    // acceptance criterion in the phase is reachable from here.
    if (arguments.ImageStepMs > 0)
    {
        for (var step = 1; step <= reportedSteps; step++)
        {
            try
            {
                await Task.Delay(arguments.ImageStepMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Answered from `callback_on_step_end`, exactly as a real diffusion worker does:
                // an error frame coded `cancelled`, and then this process is still alive, still
                // holding its weights, and ready for the next request. That is the whole reason
                // cancel is a frame and not a kill.
                Send(new
                {
                    type = "error",
                    id,
                    code = "cancelled",
                    message = $"cancelled at step {step} of {reportedSteps}"
                });

                return;
            }

            Send(new { type = "progress", id, step, totalSteps = reportedSteps });
        }
    }

    // The trigger phrase, appended when absent and reported either way (phase-49 D2). A real
    // recipe's `trigger` is a constant of the model rather than the caller's words, which is what
    // makes it safe to put in a response and in a log line.
    const string Trigger = "360 degree panorama with equirectangular projection";

    var prompt = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("prompt", out var pr)
        ? pr.GetString() ?? string.Empty
        : string.Empty;

    var promptAugmented = equirectangular
        && !arguments.ImageNoAutoTrigger
        && !prompt.Contains(Trigger, StringComparison.OrdinalIgnoreCase);

    // The node states this into the child's environment (phase-41 D3 clears it first), so reading
    // it here is also what proves `Tools:Image:SeamWarnThreshold` reaches the process that honours it.
    var seamThreshold =
        double.TryParse(
            Environment.GetEnvironmentVariable("INFERHUB_IMAGE_SEAM_WARN_THRESHOLD"),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var parsedThreshold)
            ? parsedThreshold
            : 0.08;

    var seamless = arguments.ImageSeam != "break";

    var files = new List<object>(count);
    var images = new List<object>(count);
    var warnings = new List<string>();

    for (var i = 0; i < count; i++)
    {
        var name = $"image-{i}.png";
        var path = Path.Combine(scratch, name);
        var raster = Png.Raster(width, height, seamless);

        if (!equirectangular)
        {
            // `--image-bytes N` pads the file, so ImageWireSizeTests can push megabytes across a real
            // SignalR connection. The 32 KB default cap tore the connection down rather than failing
            // the message, and phase 41 "proved" attachments with a 16-byte file.
            await File.WriteAllBytesAsync(path, Png.Create(width, height, arguments.ImagePadBytes, raster));
            files.Add(new { name, mediaType = "image/png", path });
            images.Add(new { width, height, steps = reportedSteps, seed = seed + i, projection });
            continue;
        }

        // Measured off the raster this worker just produced, exactly as the real one measures it off
        // the array the VAE produced — and then repaired only if somebody asked (phase 55).
        var before = Png.SeamDelta(raster, width, height);
        double delta;
        double? deltaBefore = null;

        if (askedRepair.Length == 0)
        {
            delta = before;
        }
        else
        {
            var repaired = arguments.ImageRepairWorse
                ? Png.Worsen(raster, width, height)
                : Png.Blend(raster, width, height);

            var after = Png.SeamDelta(repaired, width, height);

            // D4: a repair that did not lower the number is DISCARDED, and both numbers are still
            // reported — the mechanism ran, and an outcome nobody reports is one nobody looks for.
            if (after < before)
            {
                raster = repaired;
                delta = after;
            }
            else
            {
                delta = before;
            }

            deltaBefore = Math.Round(before, 5);
        }

        // Phase 88: after the seam, as the real worker does (D4). `width`/`height` stay the render's,
        // because that is what is metered (D3); only the bytes and the projection change.
        var imageProjection = projection;

        if (askedReproject.Length > 0)
        {
            var face = width / 4;
            await File.WriteAllBytesAsync(path, Png.Create(6 * face, face, arguments.ImagePadBytes, Png.Raster(6 * face, face, true)));
            imageProjection = "cubemap";
        }
        else
        {
            await File.WriteAllBytesAsync(path, Png.Create(width, height, arguments.ImagePadBytes, raster));
        }

        files.Add(new { name, mediaType = "image/png", path });

        delta = Math.Round(delta, 5);

        // The warning follows the FINAL number: warning about a seam that was closed would describe
        // an image nobody has.
        if (seamThreshold > 0 && delta > seamThreshold && !warnings.Contains("seam"))
        {
            warnings.Add("seam");
        }

        images.Add(new
        {
            width,
            height,
            steps = reportedSteps,
            seed = seed + i,
            projection = imageProjection,
            seamDelta = delta,
            seamDeltaBefore = deltaBefore,
            seamRepair = askedRepair.Length == 0 ? null : askedRepair
        });
    }

    Send(new
    {
        type = "result",
        id,
        payload = new
        {
            model = frame.TryGetProperty("model", out var m) ? m.GetString() : null,
            steps = reportedSteps,
            projection = askedReproject.Length > 0 ? "cubemap" : projection,
            promptAugmented,
            trigger = equirectangular ? Trigger : null,
            warnings,
            images,

            // Phase 50. Present only for an edit, so a test can assert what the worker actually
            // received rather than what the edge believed it sent — the mask especially, which the
            // hub never opened and could not have checked.
            operation = edited is null ? null : operation,
            strength = edited?.Strength,
            masked = edited?.Masked
        },
        files
    });
}

// ---- phase 57: the video behaviour --------------------------------------------------------------

/// <summary>
/// Answers a <c>video</c> job with a real ISO-BMFF container written into the scratch directory.
/// </summary>
/// <remarks>
/// <para>
/// <b>The file is a real mp4 container and it holds no decodable frames</b>, and that boundary is
/// stated rather than blurred: <see cref="Mp4"/> writes a well-formed <c>ftyp</c>/<c>moov</c>/
/// <c>mdat</c> with a real track declaring the geometry, the timescale and the frame count, so a
/// test can read the geometry back out of the bytes the way <c>Png.ReadHeader</c> does — and the
/// sample data is padding, because a real H.264 stream needs an encoder. Everything this phase owns
/// is reachable from here (the video object, the statuses, the progress, the cancel, the metering,
/// the read-once, the wire); what is not reachable is whether a video is a video, which is what the
/// published-image check and phase 60 are for.
/// </para>
/// <para>
/// The refusals are the ones a real recipe makes: a size outside the buckets and a duration outside
/// the offered list, both <c>invalid_request</c> with the list named (57 D5), because the edge
/// deliberately does not hold a catalogue (46 D6).
/// </para>
/// </remarks>
async Task HandleVideoAsync(string? id, JsonElement payload, JsonElement frame, CancellationToken cancellationToken)
{
    if (arguments.VideoFailCode is { } failure)
    {
        Send(new { type = "error", id, code = failure, message = $"the echo worker was asked to fail with {failure}" });
        return;
    }

    const int Fps = 16;
    var offered = new (double Seconds, int Frames)[] { (2, 33), (3, 49), (4, 65), (5, 81) };
    var buckets = new[] { "832x480", "480x832" };

    var width = Number(payload, "width") ?? 832;
    var height = Number(payload, "height") ?? 480;

    if (Array.IndexOf(buckets, $"{width}x{height}") < 0)
    {
        Send(new
        {
            type = "error",
            id,
            code = "invalid_request",
            message = $"this recipe cannot render {width}x{height}. It was trained on: {string.Join(", ", buckets)}"
        });

        return;
    }

    var askedSeconds = Decimal(payload, "seconds") ?? 5d;
    var match = Array.FindIndex(offered, entry => Math.Abs(entry.Seconds - askedSeconds) < 1e-9);

    if (match < 0)
    {
        Send(new
        {
            type = "error",
            id,
            code = "invalid_request",
            message = $"this recipe cannot render {askedSeconds:0.##} seconds. It offers: "
                      + string.Join(", ", offered.Select(entry => entry.Seconds.ToString("0.##")))
                      + ". A frame count is fixed by the model's latent grid, so an unoffered "
                      + "duration is refused rather than rounded to the nearest one."
        });

        return;
    }

    // Phase 188: a clip from a picture. The worker is the first thing that opens the bytes (46 D6), so this is
    // where a test proves the picture crossed the mesh: a PNG is accepted, anything else is the worker's refusal.
    if (payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("has_image", out var hasImage)
        && hasImage.ValueKind is JsonValueKind.True)
    {
        var picturePath = frame.TryGetProperty("files", out var attached) && attached.ValueKind is JsonValueKind.Array
            ? attached.EnumerateArray()
                .Where(file => file.TryGetProperty("name", out var n) && n.GetString() == "image")
                .Select(file => file.GetProperty("path").GetString())
                .FirstOrDefault()
            : null;

        if (picturePath is null || Png.ReadHeader(await File.ReadAllBytesAsync(picturePath, cancellationToken)) is null)
        {
            Send(new
            {
                type = "error",
                id,
                code = "invalid_request",
                message = picturePath is null
                    ? "has_image is set but no 'image' attachment arrived"
                    : "the 'image' attachment is not a picture this worker can open"
            });

            return;
        }
    }

    var frames = offered[match].Frames;
    var steps = Number(payload, "steps") ?? 30;
    var seed = payload.ValueKind is JsonValueKind.Object
               && payload.TryGetProperty("seed", out var seedField)
               && seedField.ValueKind is JsonValueKind.Number
        ? seedField.GetInt64()
        : 4242L;

    var scratch = frame.TryGetProperty("scratch", out var scratchField) ? scratchField.GetString() : null;

    if (scratch is null)
    {
        Send(new { type = "error", id, message = "no scratch directory" });
        return;
    }

    // The same two lines a real worker puts in `callback_on_step_end`, so cancel stays cooperative:
    // the worker answers `cancelled` and is then still alive and still holding its weights.
    if (arguments.VideoStepMs > 0)
    {
        for (var step = 1; step <= steps; step++)
        {
            try
            {
                await Task.Delay(arguments.VideoStepMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Send(new
                {
                    type = "error",
                    id,
                    code = "cancelled",
                    message = $"cancelled at step {step} of {steps}"
                });

                return;
            }

            Send(new { type = "progress", id, step, totalSteps = steps });
        }
    }

    var name = "video-0.mp4";
    var path = Path.Combine(scratch, name);
    await File.WriteAllBytesAsync(path, Mp4.Create(width, height, frames, Fps, arguments.VideoPadBytes), cancellationToken);

    Send(new
    {
        type = "result",
        id,
        payload = new
        {
            model = frame.TryGetProperty("model", out var m) ? m.GetString() : null,
            steps,
            warnings = Array.Empty<string>(),

            // The MEASURED duration, not the label the request used: 81 frames at 16 fps is 5.0625
            // seconds and `seconds: 5` was the name of that offer. Reporting the label back would
            // describe a clip nobody has.
            videos = new object[]
            {
                new
                {
                    width,
                    height,
                    frames,
                    fps = (double)Fps,
                    seconds = Math.Round(frames / (double)Fps, 4),
                    seed,
                    steps
                }
            }
        },
        files = new object[] { new { name, mediaType = "video/mp4", path } }
    });
}

// Phase 189: a clip in. The worker is the first thing that opens the clip and the mask (46 D6), so a test
// proves both crossed the mesh by this fixture reading their headers: an mp4 it wrote, a PNG with alpha the
// clip's size. Restyle and inpaint answer 81 frames; an extension answers the clip plus 64 (the stitched clip)
// and says it denoised 81, so the meter's arithmetic has something to be wrong about.
async Task HandleVideoEditAsync(string? id, JsonElement payload, JsonElement frame, CancellationToken cancellationToken)
{
    string? Attached(string role) =>
        frame.TryGetProperty("files", out var attached) && attached.ValueKind is JsonValueKind.Array
            ? attached.EnumerateArray()
                .Where(file => file.TryGetProperty("name", out var n) && n.GetString() == role)
                .Select(file => file.GetProperty("path").GetString())
                .FirstOrDefault()
            : null;

    void Refuse(string message) => Send(new { type = "error", id, code = "invalid_request", message });

    var operation = payload.ValueKind is JsonValueKind.Object && payload.TryGetProperty("operation", out var op) ? op.GetString() : null;

    // Phase 190: the hub's plan and join around a segmented clip.
    if (operation is "plan" or "join")
    {
        await HandleSegmentStepAsync(id, operation, payload, frame, Attached, Refuse, cancellationToken);
        return;
    }

    if (operation is not ("restyle" or "inpaint" or "extend"))
    {
        Refuse($"unknown video-edit operation '{operation}'");
        return;
    }

    var clipPath = Attached("video");
    var clip = clipPath is null ? null : Mp4.ReadHeader(await File.ReadAllBytesAsync(clipPath, cancellationToken));

    if (clip is null)
    {
        Refuse(clipPath is null ? "no 'video' attachment arrived" : "the 'video' attachment is not a clip this worker can open");
        return;
    }

    if (operation == "inpaint")
    {
        var maskPath = Attached("mask");
        var mask = maskPath is null ? null : Png.ReadHeader(await File.ReadAllBytesAsync(maskPath, cancellationToken));

        if (mask is null || !mask.Value.HasAlpha)
        {
            Refuse(maskPath is null ? "an inpaint needs a 'mask' attachment" : "this mask has no alpha channel");
            return;
        }

        if (mask.Value.Width != clip.Value.Width || mask.Value.Height != clip.Value.Height)
        {
            Refuse($"the mask is {mask.Value.Width}x{mask.Value.Height} and the clip is {clip.Value.Width}x{clip.Value.Height}; a mask must be the clip's size.");
            return;
        }
    }

    const int Fps = 16;
    var frames = 81;
    int? denoised = null;

    // Phase 190, D3: a segment names its window; the fixture checks the window lies inside the clip, as the real one does.
    if (Number(payload, "start_frame") is { } startFrame)
    {
        var wanted = Number(payload, "segment_frames") ?? 0;

        if (startFrame < 0 || wanted <= 0 || startFrame + wanted > clip.Value.Frames + 2)
        {
            Refuse($"the segment from frame {startFrame} needs {wanted} frames and the clip has {clip.Value.Frames - startFrame} after it");
            return;
        }

        frames = wanted;
    }

    if (operation == "extend")
    {
        var asked = Decimal(payload, "seconds");

        if (asked is not 4d)
        {
            Refuse($"'wan-edit-test' cannot extend a clip by {asked} seconds. It extends by: 4.");
            return;
        }

        frames = clip.Value.Frames + 64;
        denoised = 81;
    }

    var steps = Number(payload, "steps") ?? 30;
    var scratch = frame.TryGetProperty("scratch", out var scratchField) ? scratchField.GetString() : null;

    if (scratch is null)
    {
        Send(new { type = "error", id, message = "no scratch directory" });
        return;
    }

    for (var step = 1; step <= steps; step++)
    {
        // Phase 190: --video-step-ms slows an edit too, so a test can take a node away in the middle of a segment.
        if (arguments.VideoStepMs > 0)
        {
            try
            {
                await Task.Delay(arguments.VideoStepMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Send(new { type = "error", id, code = "cancelled", message = $"cancelled at step {step} of {steps}" });
                return;
            }
        }

        Send(new { type = "progress", id, step, totalSteps = steps });
    }

    var path = Path.Combine(scratch, "video-0.mp4");
    await File.WriteAllBytesAsync(path, Mp4.Create(832, 480, frames, Fps), cancellationToken);

    Send(new
    {
        type = "result",
        id,
        payload = new
        {
            model = frame.TryGetProperty("model", out var m) ? m.GetString() : null,
            steps,
            warnings = Array.Empty<string>(),
            videos = new object[]
            {
                new
                {
                    width = 832,
                    height = 480,
                    frames,
                    fps = (double)Fps,
                    seconds = Math.Round(frames / (double)Fps, 4),
                    seed = 4242L,
                    steps,
                    operation,
                    denoisedFrames = denoised
                }
            }
        },
        files = new object[] { new { name = "video-0.mp4", mediaType = "video/mp4", path } }
    });
}

// Phase 190. The plan cuts the clip the fixture reads from its own header: 81-frame segments overlapping by 8, the last one
// moved back to end on the last frame — the real worker's arithmetic, so a test can assert the count. The join checks every
// segment arrived under its index with the window's length, and answers the clip's length with the source's frames.
async Task HandleSegmentStepAsync(
    string? id,
    string operation,
    JsonElement payload,
    JsonElement frame,
    Func<string, string?> attached,
    Action<string> refuse,
    CancellationToken cancellationToken)
{
    const int Length = 81;
    const int Overlap = 8;

    if (operation == "plan")
    {
        var clipPath = attached("video");
        var clip = clipPath is null ? null : Mp4.ReadHeader(await File.ReadAllBytesAsync(clipPath, cancellationToken));

        if (clip is null)
        {
            refuse("no 'video' attachment arrived");
            return;
        }

        if (payload.TryGetProperty("edit_operation", out var editOp) && editOp.GetString() == "inpaint")
        {
            var maskPath = attached("mask");
            var mask = maskPath is null ? null : Png.ReadHeader(await File.ReadAllBytesAsync(maskPath, cancellationToken));

            if (mask is null || mask.Value.Width != clip.Value.Width || mask.Value.Height != clip.Value.Height)
            {
                refuse("a mask must be the clip's size.");
                return;
            }
        }

        var available = clip.Value.Frames;
        var starts = new List<int>();

        if (available > Length + 8)
        {
            for (var start = 0; start + Length < available; start += Length - Overlap)
            {
                starts.Add(start);
            }

            starts.Add(available - Length);
        }

        var maxSegments = Number(payload, "max_segments") ?? 24;

        if (starts.Count > maxSegments)
        {
            refuse($"the clip is {starts.Count} segments and this hub cuts a clip into at most {maxSegments} (Images:Video:Segments:MaxSegments).");
            return;
        }

        Send(new
        {
            type = "result",
            id,
            payload = new
            {
                model = frame.TryGetProperty("model", out var m) ? m.GetString() : null,
                plan = new
                {
                    fps = 16.0,
                    width = 832,
                    height = 480,
                    frames = available,
                    overlap = starts.Count == 0 ? 0 : Overlap,
                    whole = starts.Count == 0,
                    segments = starts.Select(start => new { start_frame = start, frames = Length, seconds = 5.0 }).ToArray()
                }
            },
            files = Array.Empty<object>()
        });

        return;
    }

    if (!payload.TryGetProperty("segments", out var windows) || windows.ValueKind is not JsonValueKind.Array)
    {
        refuse("a join needs width, height, fps, frames and segments");
        return;
    }

    var index = 0;

    foreach (var window in windows.EnumerateArray())
    {
        var partPath = attached($"segment-{index}");
        var part = partPath is null ? null : Mp4.ReadHeader(await File.ReadAllBytesAsync(partPath, cancellationToken));

        if (part is null || part.Value.Frames != window.GetProperty("frames").GetInt32())
        {
            refuse($"the join is missing segment-{index}");
            return;
        }

        index++;
    }

    if (attached("video") is null)
    {
        refuse("the join is missing video");
        return;
    }

    var total = Number(payload, "frames") ?? 0;
    var scratch = frame.GetProperty("scratch").GetString()!;
    var path = Path.Combine(scratch, "video-0.mp4");
    await File.WriteAllBytesAsync(path, Mp4.Create(832, 480, total, 16), cancellationToken);

    Send(new
    {
        type = "result",
        id,
        payload = new
        {
            model = frame.TryGetProperty("model", out var model) ? model.GetString() : null,
            warnings = Array.Empty<string>(),
            videos = new object[] { new { width = 832, height = 480, frames = total, fps = 16.0, seconds = Math.Round(total / 16.0, 4), segments = index } }
        },
        files = new object[] { new { name = "video-0.mp4", mediaType = "video/mp4", path } }
    });
}

// Phase 191. A lip sync the real worker's way, on fixture bytes: the clip's header gives the rate, the voice's RIFF header
// its length, and the answer is as long as the voice. With segments on: a plan of 50-frame windows and no overlap, windows
// inside the timeline, and a join that checks every segment and the voice arrived.
async Task HandleLipSyncAsync(string? id, JsonElement payload, JsonElement frame, CancellationToken cancellationToken)
{
    const int SegmentFrames = 50;

    string? Attached(string role) =>
        frame.TryGetProperty("files", out var attached) && attached.ValueKind is JsonValueKind.Array
            ? attached.EnumerateArray()
                .Where(file => file.TryGetProperty("name", out var n) && n.GetString() == role)
                .Select(file => file.GetProperty("path").GetString())
                .FirstOrDefault()
            : null;

    void Refuse(string message) => Send(new { type = "error", id, code = "invalid_request", message });

    if (!payload.TryGetProperty("consent", out var consent) || consent.ValueKind is not JsonValueKind.True)
    {
        Refuse("consent must be true");
        return;
    }

    var operation = payload.TryGetProperty("operation", out var op) ? op.GetString() : null;
    var scratch = frame.GetProperty("scratch").GetString()!;
    var model = frame.TryGetProperty("model", out var m) ? m.GetString() : null;
    var voicePath = Attached("audio");

    if (voicePath is null)
    {
        Refuse("no 'audio' attachment arrived");
        return;
    }

    if (operation == "join")
    {
        var windows = payload.GetProperty("segments");
        var index = 0;

        foreach (var window in windows.EnumerateArray())
        {
            var partPath = Attached($"segment-{index}");
            var part = partPath is null ? null : Mp4.ReadHeader(await File.ReadAllBytesAsync(partPath, cancellationToken));

            if (part is null || part.Value.Frames != window.GetProperty("frames").GetInt32())
            {
                Refuse($"the join is missing segment-{index}");
                return;
            }

            index++;
        }

        var joined = Number(payload, "frames") ?? 0;
        var joinedFps = Decimal(payload, "fps") ?? 16;
        var joinedPath = Path.Combine(scratch, "video-0.mp4");
        await File.WriteAllBytesAsync(joinedPath, Mp4.Create(832, 480, joined, (int)joinedFps), cancellationToken);
        Send(new
        {
            type = "result",
            id,
            payload = new
            {
                model,
                warnings = Array.Empty<string>(),
                videos = new object[] { new { width = 832, height = 480, frames = joined, fps = joinedFps, seconds = Math.Round(joined / joinedFps, 4), segments = index, aiGenerated = true } }
            },
            files = new object[] { new { name = "video-0.mp4", mediaType = "video/mp4", path = joinedPath } }
        });
        return;
    }

    var clipPath = Attached("video");
    var clip = clipPath is null ? null : Mp4.ReadHeader(await File.ReadAllBytesAsync(clipPath, cancellationToken));

    if (clip is null)
    {
        Refuse(clipPath is null ? "no 'video' attachment arrived" : "the clip could not be read as a video");
        return;
    }

    var voice = await File.ReadAllBytesAsync(voicePath, cancellationToken);

    if (voice.Length < 44 || voice[0] != (byte)'R' || voice[1] != (byte)'I' || voice[2] != (byte)'F' || voice[3] != (byte)'F')
    {
        Refuse("the voice has no sound ffmpeg can read");
        return;
    }

    var seconds = BitConverter.ToInt32(voice, 40) / (double)BitConverter.ToInt32(voice, 28);
    var fps = clip.Value.Timescale;
    var total = (int)Math.Floor(seconds * fps);

    if (operation == "plan")
    {
        var starts = Enumerable.Range(0, (total + SegmentFrames - 1) / SegmentFrames).Select(i => i * SegmentFrames).ToArray();
        var whole = starts.Length <= 1;
        Send(new
        {
            type = "result",
            id,
            payload = new
            {
                model,
                plan = new
                {
                    fps = (double)fps,
                    width = clip.Value.Width,
                    height = clip.Value.Height,
                    frames = total,
                    overlap = 0,
                    whole,
                    segments = whole ? [] : starts.Select(start => new { start_frame = start, frames = Math.Min(SegmentFrames, total - start), seconds = Math.Round(Math.Min(SegmentFrames, total - start) / (double)fps, 4) }).ToArray()
                }
            },
            files = Array.Empty<object>()
        });
        return;
    }

    var start = Number(payload, "start_frame") ?? 0;
    var count = Number(payload, "segment_frames") ?? total - start;

    if (start < 0 || count < 1 || start + count > total)
    {
        Refuse($"the window {start}+{count} is outside the {total} frames the voice makes");
        return;
    }

    for (var done = 1; done <= count; done += 8)
    {
        if (arguments.VideoStepMs > 0)
        {
            try
            {
                await Task.Delay(arguments.VideoStepMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Send(new { type = "error", id, code = "cancelled", message = "cancelled" });
                return;
            }
        }

        Send(new { type = "progress", id, step = Math.Min(done + 7, count), totalSteps = count });
    }

    var path = Path.Combine(scratch, "video-0.mp4");
    await File.WriteAllBytesAsync(path, Mp4.Create(clip.Value.Width, clip.Value.Height, count, fps), cancellationToken);

    Send(new
    {
        type = "result",
        id,
        payload = new
        {
            model,
            steps = 1,
            warnings = Array.Empty<string>(),
            videos = new object[]
            {
                new
                {
                    width = clip.Value.Width,
                    height = clip.Value.Height,
                    frames = count,
                    fps = (double)fps,
                    seconds = Math.Round(count / (double)fps, 4),
                    steps = 1,
                    operation = "lipsync",
                    denoisedFrames = count,
                    aiGenerated = true
                }
            }
        },
        files = new object[] { new { name = "video-0.mp4", mediaType = "video/mp4", path } }
    });
}

int? Number(JsonElement payload, string field) =>
    payload.ValueKind is JsonValueKind.Object
    && payload.TryGetProperty(field, out var value)
    && value.ValueKind is JsonValueKind.Number
        ? value.GetInt32()
        : null;

double? Decimal(JsonElement payload, string field) =>
    payload.ValueKind is JsonValueKind.Object
    && payload.TryGetProperty(field, out var value)
    && value.ValueKind is JsonValueKind.Number
        ? value.GetDouble()
        : null;

/// <summary>
/// Reads the <c>image</c> and <c>mask</c> attachments the node wrote into the scratch directory,
/// and applies the two checks only a worker can apply (phase 50, D2 and D4).
/// </summary>
/// <remarks>
/// <b>The hub never opened either file</b> — nothing in InferHub's C# decodes a pixel (phase-46 D6)
/// — so the mask's alpha channel and its dimensions are checked here or nowhere. Both refusals are
/// coded <c>invalid_request</c>, which the edge renders as a 400 without reading the message.
/// </remarks>
async Task<(Edited? Result, string? Error)> ReadEditInputsAsync(JsonElement payload, JsonElement frame)
{
    var files = new Dictionary<string, string>(StringComparer.Ordinal);

    if (frame.TryGetProperty("files", out var attached) && attached.ValueKind is JsonValueKind.Array)
    {
        foreach (var file in attached.EnumerateArray())
        {
            var name = file.TryGetProperty("name", out var n) ? n.GetString() : null;
            var path = file.TryGetProperty("path", out var p) ? p.GetString() : null;

            if (name is not null && path is not null)
            {
                files[name] = path;
            }
        }
    }

    if (!files.TryGetValue("image", out var imagePath))
    {
        return (null, "this request carried no image to edit");
    }

    var image = await File.ReadAllBytesAsync(imagePath);

    if (Png.ReadHeader(image) is not { } header)
    {
        return (null, "the 'image' attachment is not a PNG this worker can open");
    }

    var strength = payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("strength", out var s)
        && s.ValueKind is JsonValueKind.Number
            ? s.GetDouble()

            // The recipe's own default, which is what a real worker falls back to. The edge cannot
            // know it: a recipe is a file on the node.
            : 0.75;

    var wantsMask = payload.ValueKind is JsonValueKind.Object
        && payload.TryGetProperty("has_mask", out var hm)
        && hm.ValueKind is JsonValueKind.True;

    if (!wantsMask)
    {
        return (new Edited(header.Width, header.Height, strength, false), null);
    }

    if (!files.TryGetValue("mask", out var maskPath))
    {
        return (null, "this request declared a mask and carried none");
    }

    var mask = await File.ReadAllBytesAsync(maskPath);

    if (Png.ReadHeader(mask) is not { } maskHeader)
    {
        return (null, "the 'mask' attachment is not a PNG this worker can open");
    }

    if ((maskHeader.Width, maskHeader.Height) != (header.Width, header.Height))
    {
        // NOT resized. A mask names *which pixels*, and scaling one is scaling somebody's
        // selection — the edit lands next to what they chose, which looks like a bad model.
        return (null,
            $"the mask is {maskHeader.Width}x{maskHeader.Height} and the image is " +
            $"{header.Width}x{header.Height}. A mask names pixels, so it is never " +
            "rescaled: export it at the image's own size.");
    }

    var convention = payload.TryGetProperty("mask_convention", out var mc) ? mc.GetString() ?? "openai" : "openai";

    if (convention == "openai" && !maskHeader.HasAlpha)
    {
        // OpenAI's convention says the TRANSPARENT pixels are the area to edit, so a mask with no
        // alpha selects nothing. Reading it as "edit everything" would be a silent substitution of
        // the most destructive possible interpretation.
        return (null,
            "this mask has no alpha channel, and OpenAI's convention says the TRANSPARENT pixels " +
            "are the area to edit — so there is nothing here to edit. Export the mask with an " +
            "alpha channel (transparent where the edit goes), or send " +
            "X-InferHub-Mask-Convention: luminance if your mask is white where the edit goes.");
    }

    return (new Edited(header.Width, header.Height, strength, true), null);
}

/// <summary>What an edit's input files turned out to be, once this worker actually read them.</summary>
internal sealed record Edited(int Width, int Height, double Strength, bool Masked);

/// <summary>
/// A structurally valid PNG: signature, IHDR, a zlib-stored IDAT of real scanlines, IEND.
/// </summary>
/// <remarks>
/// Hand-rolled rather than taken from a library for design rule 5's reason — this worker has no
/// project references and is not in any image — and real rather than random for phase-42's reason:
/// an assertion on <c>Content-Length</c> passes just as happily on the wrong bytes, so the test
/// reads the IHDR back and checks the dimensions the worker claimed.
/// </remarks>
/// <summary>
/// A real ISO base-media-format container, written by hand (phase 57).
/// </summary>
/// <remarks>
/// <para>
/// <b>What it is and what it is not, stated rather than implied.</b> The boxes are well-formed —
/// <c>ftyp</c>, a single-track <c>moov</c> whose <c>tkhd</c> carries the geometry, whose <c>mdhd</c>
/// carries the timescale and whose <c>stts</c>/<c>stsz</c> carry the frame count, and an
/// <c>mdat</c> — so a test can read the declared geometry back out of the bytes the way
/// <see cref="Png.ReadHeader"/> does, and an attachment that is not an mp4 is detectable. The
/// samples are <b>padding</b>: a decodable H.264 stream needs an encoder, and shipping one in the
/// test fixture would be a second, worse implementation of the thing the real worker's
/// <c>imageio-ffmpeg</c> already does.
/// </para>
/// <para>
/// <c>mdat</c> is written <em>before</em> <c>moov</c> on purpose, which is legal and is what makes
/// <c>stco</c> writable in one pass: the chunk offset is known before the sample table exists.
/// </para>
/// </remarks>
internal static class Mp4
{
    public static byte[] Create(int width, int height, int frames, int fps, int padBytes = 0)
    {
        var sampleSize = Math.Max(1, padBytes / Math.Max(1, frames));
        var media = new byte[sampleSize * frames];

        // Deterministic rather than random, for phase-42's reason: a fixture whose bytes change per
        // run makes a size assertion flaky and a diff unreadable.
        for (var i = 0; i < media.Length; i++)
        {
            media[i] = (byte)(i * 31 % 251);
        }

        var ftyp = Box("ftyp", Ascii("isom"), U32(512), Ascii("isom"), Ascii("iso2"), Ascii("mp41"));
        var mdat = Box("mdat", media);
        var mediaOffset = ftyp.Length + mdat.Length - media.Length;

        var moov = Box(
            "moov",
            Box("mvhd", U32(0), U32(0), U32(0), U32(fps), U32(frames), U32(0x00010000), U16(0x0100),
                U16(0), new byte[8], Matrix(), new byte[24], U32(2)),
            Box(
                "trak",
                Box("tkhd", U32(0x0000000F), U32(0), U32(0), U32(1), U32(0), U32(frames), new byte[8],
                    U16(0), U16(0), U16(0), U16(0), Matrix(), U32(width << 16), U32(height << 16)),
                Box(
                    "mdia",
                    Box("mdhd", U32(0), U32(0), U32(0), U32(fps), U32(frames), U16(0x55C4), U16(0)),
                    Box("hdlr", U32(0), U32(0), Ascii("vide"), new byte[12], Ascii("InferHub\0")),
                    Box(
                        "minf",
                        Box("vmhd", U32(1), U16(0), U16(0), U16(0), U16(0)),
                        Box("dinf", Box("dref", U32(0), U32(1), Box("url ", U32(1)))),
                        Box(
                            "stbl",
                            Box("stsd", U32(0), U32(1), VisualSampleEntry(width, height)),
                            Box("stts", U32(0), U32(1), U32(frames), U32(1)),
                            Box("stsc", U32(0), U32(1), U32(1), U32(frames), U32(1)),
                            Box("stsz", U32(0), U32(sampleSize), U32(frames)),
                            Box("stco", U32(0), U32(1), U32(mediaOffset)))))));

        return [.. ftyp, .. mdat, .. moov];
    }

    /// <summary>
    /// The geometry and frame count a container declares, or null when the bytes are not an mp4 this
    /// writer produced. Walks the boxes; it does not guess from the file name or the media type.
    /// </summary>
    public static (int Width, int Height, int Frames, int Timescale)? ReadHeader(byte[] bytes)
    {
        if (Find(bytes, 0, bytes.Length, "moov") is not { } moov
            || Find(bytes, moov.Start, moov.End, "trak") is not { } trak
            || Find(bytes, trak.Start, trak.End, "tkhd") is not { } tkhd
            || Find(bytes, trak.Start, trak.End, "mdia") is not { } mdia
            || Find(bytes, mdia.Start, mdia.End, "mdhd") is not { } mdhd)
        {
            return null;
        }

        // tkhd v0: 4 version/flags, 4 creation, 4 modification, 4 trackId, 4 reserved, 4 duration,
        // 8 reserved, 2 layer, 2 alternate group, 2 volume, 2 reserved, 36 matrix — then 16.16 fixed
        // width and height.
        var geometry = tkhd.Start + 4 + 4 + 4 + 4 + 4 + 4 + 8 + 2 + 2 + 2 + 2 + 36;

        if (geometry + 8 > tkhd.End || mdhd.Start + 20 > mdhd.End)
        {
            return null;
        }

        return (
            (int)(ReadU32(bytes, geometry) >> 16),
            (int)(ReadU32(bytes, geometry + 4) >> 16),
            (int)ReadU32(bytes, mdhd.Start + 16),
            (int)ReadU32(bytes, mdhd.Start + 12));
    }

    private static (int Start, int End)? Find(byte[] bytes, int from, int to, string type)
    {
        var cursor = from;

        while (cursor + 8 <= to)
        {
            var size = (int)ReadU32(bytes, cursor);

            if (size < 8 || cursor + size > to)
            {
                return null;
            }

            if (System.Text.Encoding.ASCII.GetString(bytes, cursor + 4, 4) == type)
            {
                return (cursor + 8, cursor + size);
            }

            cursor += size;
        }

        return null;
    }

    private static uint ReadU32(byte[] bytes, int at) =>
        ((uint)bytes[at] << 24) | ((uint)bytes[at + 1] << 16) | ((uint)bytes[at + 2] << 8) | bytes[at + 3];

    private static byte[] VisualSampleEntry(int width, int height)
    {
        var name = new byte[32];
        name[0] = 8;
        System.Text.Encoding.ASCII.GetBytes("InferHub", 0, 8, name, 1);

        return Box(
            "avc1",
            new byte[6], U16(1), U16(0), U16(0), new byte[12], U16(width), U16(height),
            U32(0x00480000), U32(0x00480000), U32(0), U16(1), name, U16(0x0018), U16(0xFFFF));
    }

    private static byte[] Box(string type, params byte[][] parts)
    {
        var length = 8 + parts.Sum(part => part.Length);
        var box = new byte[length];

        U32((uint)length).CopyTo(box, 0);
        System.Text.Encoding.ASCII.GetBytes(type, 0, 4, box, 4);

        var cursor = 8;

        foreach (var part in parts)
        {
            part.CopyTo(box, cursor);
            cursor += part.Length;
        }

        return box;
    }

    /// <summary>The identity transform, which every player expects to be present and nobody reads.</summary>
    private static byte[] Matrix()
    {
        var matrix = new byte[36];
        U32(0x00010000).CopyTo(matrix, 0);
        U32(0x00010000).CopyTo(matrix, 16);
        U32(0x40000000).CopyTo(matrix, 32);
        return matrix;
    }

    private static byte[] Ascii(string value) => System.Text.Encoding.ASCII.GetBytes(value);

    private static byte[] U32(uint value) =>
        [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] U32(int value) => U32((uint)value);

    private static byte[] U16(int value) => [(byte)(value >> 8), (byte)value];
}

internal static class Png
{
    /// <summary>The three IHDR facts phase 50 needs, read back out of real bytes.</summary>
    /// <remarks>
    /// A test fixture may decode a PNG; the <b>hub</b> may not (phase-46 D6). That asymmetry is the
    /// point of this method existing here rather than anywhere in <c>src/</c>: the mask's alpha
    /// channel is checked by whoever holds the file, and on a real deployment that is PIL inside the
    /// diffusion worker.
    /// </remarks>
    public static (int Width, int Height, bool HasAlpha)? ReadHeader(byte[] png)
    {
        if (png.Length < 26 || png[0] != 0x89 || png[1] != 'P' || png[2] != 'N' || png[3] != 'G')
        {
            return null;
        }

        var width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];

        // Colour types 4 (greyscale+alpha) and 6 (truecolour+alpha) are the ones that carry one.
        return (width, height, png[25] is 4 or 6);
    }

    public static byte[] Create(int width, int height, int padBytes, bool seamless = false, bool alpha = false) =>
        Create(width, height, padBytes, alpha ? RasterWithAlpha(width, height) : Raster(width, height, seamless), alpha);

    public static byte[] Create(int width, int height, int padBytes, byte[] raster, bool alpha = false)
    {
        using var buffer = new MemoryStream();

        buffer.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, width);
        WriteBigEndian(ihdr, 4, height);
        ihdr[8] = 8;                    // bit depth
        ihdr[9] = (byte)(alpha ? 6 : 2); // truecolour, with an alpha channel or without
        Chunk(buffer, "IHDR", ihdr);

        Chunk(buffer, "IDAT", ZlibStored(raster));

        if (padBytes > 0)
        {
            // An ancillary chunk (lowercase first letter) a decoder skips. Padding the IDAT would
            // corrupt the image; padding here keeps the file both valid and as large as asked for.
            Chunk(buffer, "teXt", new byte[padBytes]);
        }

        Chunk(buffer, "IEND", []);
        return buffer.ToArray();
    }

    /// <summary>
    /// The scanlines, with their filter bytes. One filter byte plus three bytes per pixel.
    /// </summary>
    /// <remarks>
    /// Two rasters, and the difference is the whole of phase 49's seam test. <b>Seamless</b> is a
    /// horizontal sinusoid whose period is exactly the width, so column 0 and column
    /// <c>width-1</c> are one step apart — what a correctly wrapping panorama looks like.
    /// <b>Not</b> seamless is a linear 0→255 ramp, so those two columns are as far apart as they
    /// can be. Neither is random: an assertion on a byte count passes just as happily on noise, and
    /// a metric measured over noise says nothing about the metric.
    /// </remarks>
    public static byte[] Raster(int width, int height, bool seamless)
    {
        var raw = new byte[height * (1 + (width * 3))];
        var at = 0;

        for (var y = 0; y < height; y++)
        {
            raw[at++] = 0;

            for (var x = 0; x < width; x++)
            {
                if (seamless)
                {
                    var angle = 2 * Math.PI * x / width;
                    raw[at++] = (byte)(127.5 * (1 + Math.Sin(angle)));
                    raw[at++] = (byte)(y & 0xFF);
                    raw[at++] = (byte)(127.5 * (1 + Math.Cos(angle)));
                }
                else
                {
                    var ramp = (byte)(x * 255 / Math.Max(1, width - 1));
                    raw[at++] = ramp;
                    raw[at++] = ramp;
                    raw[at++] = ramp;
                }
            }
        }

        return raw;
    }

    /// <summary>
    /// A mask's scanlines: four channels, with a transparent stripe down the left third.
    /// </summary>
    /// <remarks>
    /// Transparent <b>is</b> the selection under OpenAI's convention, so a mask whose alpha is
    /// uniformly 255 would select nothing — which is exactly the request the worker refuses, and a
    /// fixture that produced one by accident would make the happy path untestable.
    /// </remarks>
    public static byte[] RasterWithAlpha(int width, int height)
    {
        var raw = new byte[height * (1 + (width * 4))];
        var at = 0;

        for (var y = 0; y < height; y++)
        {
            raw[at++] = 0;

            for (var x = 0; x < width; x++)
            {
                raw[at++] = 0;
                raw[at++] = 0;
                raw[at++] = 0;
                raw[at++] = (byte)(x < width / 3 ? 0 : 255);
            }
        }

        return raw;
    }

    /// <summary>
    /// Phase 55's <c>blend</c>, on a raster instead of on a numpy array: the jump across the join is
    /// halved and each half ramped back to zero over a narrow band, so the two extreme columns meet
    /// in the middle and the wrap is continuous.
    /// </summary>
    /// <remarks>
    /// The <b>same mechanism</b> as the real worker's, deliberately, and it is still a fixture: what
    /// it proves is that the request reaches the process, the numbers come back, and the contract
    /// holds. It does not prove anything about a photograph, and the release notes say which of
    /// those two claims was verified where.
    /// </remarks>
    public static byte[] Blend(byte[] raster, int width, int height)
    {
        var stride = 1 + (width * 3);
        var band = Math.Max(0, Math.Min((int)(width * 0.02), width / 4));
        var repaired = (byte[])raster.Clone();

        if (band < 1)
        {
            return repaired;
        }

        for (var y = 0; y < height; y++)
        {
            var row = (y * stride) + 1;

            for (var channel = 0; channel < 3; channel++)
            {
                var half = (raster[row + ((width - 1) * 3) + channel] - raster[row + channel]) / 2.0;

                for (var x = 0; x < band; x++)
                {
                    // 1 at the join, exactly 0 at the far side — the same ramp the real worker's
                    // linspace produces, so the fixture and the worker are the same mechanism.
                    var ramp = 1.0 - ((double)x / Math.Max(1, band - 1));

                    repaired[row + (x * 3) + channel] = Clamp(raster[row + (x * 3) + channel] + (half * ramp));

                    var mirrored = width - 1 - x;
                    repaired[row + (mirrored * 3) + channel] =
                        Clamp(raster[row + (mirrored * 3) + channel] - (half * ramp));
                }
            }
        }

        return repaired;
    }

    /// <summary>
    /// A repair pass that makes the seam <em>worse</em> — the fixture's <c>--image-repair-worse</c>.
    /// </summary>
    /// <remarks>
    /// It exists because phase-55 D4's discard is the one rule with no natural failing case here:
    /// <see cref="Blend"/> matches the extreme columns by construction, so it essentially cannot
    /// raise the number, and the mechanism that genuinely can — an inpainting pass that repaints the
    /// band and has no idea the image wraps — needs a GPU. Rather than leave the rule untested, the
    /// fixture offers a mechanism that fails, and the assertion is on <em>the rule</em>: the original
    /// is kept, both numbers are reported, and the warning it still earns is still there.
    /// </remarks>
    public static byte[] Worsen(byte[] raster, int width, int height)
    {
        var stride = 1 + (width * 3);
        var damaged = (byte[])raster.Clone();

        for (var y = 0; y < height; y++)
        {
            var row = (y * stride) + 1;

            for (var channel = 0; channel < 3; channel++)
            {
                damaged[row + channel] = 0;
                damaged[row + ((width - 1) * 3) + channel] = 255;
            }
        }

        return damaged;
    }

    private static byte Clamp(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    /// <summary>
    /// The mean absolute difference between the first and last columns, 0–1 — what a real worker
    /// computes with two numpy operations on the array the VAE handed it.
    /// </summary>
    public static double SeamDelta(int width, int height, bool seamless) =>
        SeamDelta(Raster(width, height, seamless), width, height);

    public static double SeamDelta(byte[] raw, int width, int height)
    {
        var stride = 1 + (width * 3);
        var total = 0d;

        for (var y = 0; y < height; y++)
        {
            var first = (y * stride) + 1;
            var last = first + ((width - 1) * 3);

            for (var channel = 0; channel < 3; channel++)
            {
                total += Math.Abs(raw[first + channel] - raw[last + channel]);
            }
        }

        return total / (height * 3) / 255.0;
    }

    private static void Chunk(Stream target, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, data.Length);
        target.Write(length);

        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        target.Write(typeBytes);
        target.Write(data);

        var crc = new byte[4];
        WriteBigEndian(crc, 0, (int)Crc32(typeBytes, data));
        target.Write(crc);
    }

    /// <summary>zlib with stored (uncompressed) deflate blocks — no compressor, still a valid stream.</summary>
    private static byte[] ZlibStored(byte[] data)
    {
        using var buffer = new MemoryStream();
        buffer.WriteByte(0x78);
        buffer.WriteByte(0x01);

        var offset = 0;

        while (offset < data.Length)
        {
            var block = Math.Min(0xFFFF, data.Length - offset);
            var final = offset + block >= data.Length;

            buffer.WriteByte((byte)(final ? 1 : 0));
            buffer.WriteByte((byte)(block & 0xFF));
            buffer.WriteByte((byte)((block >> 8) & 0xFF));
            buffer.WriteByte((byte)(~block & 0xFF));
            buffer.WriteByte((byte)((~block >> 8) & 0xFF));
            buffer.Write(data, offset, block);

            offset += block;
        }

        uint a = 1, b = 0;

        foreach (var value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        var adler = new byte[4];
        WriteBigEndian(adler, 0, (int)((b << 16) | a));
        buffer.Write(adler);

        return buffer.ToArray();
    }

    private static void WriteBigEndian(byte[] target, int offset, int value)
    {
        target[offset] = (byte)((value >> 24) & 0xFF);
        target[offset + 1] = (byte)((value >> 16) & 0xFF);
        target[offset + 2] = (byte)((value >> 8) & 0xFF);
        target[offset + 3] = (byte)(value & 0xFF);
    }

    private static uint Crc32(byte[] first, byte[] second)
    {
        var crc = 0xFFFFFFFFu;

        foreach (var value in first)
        {
            crc = Step(crc, value);
        }

        foreach (var value in second)
        {
            crc = Step(crc, value);
        }

        return crc ^ 0xFFFFFFFFu;

        static uint Step(uint crc, byte value)
        {
            crc ^= value;

            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }

            return crc;
        }
    }
}

/// <summary>
/// A real RIFF/WAVE file, not a byte array with a plausible length. A test that asserts on
/// `Content-Length` passes just as happily on 44 bytes of zeros, and "the header is actually a
/// header" is the one thing an automated audio assertion can honestly check.
/// </summary>
internal static class Wav
{
    private const int SampleRate = 16000;

    public static byte[] Pcm(double seconds)
    {
        var samples = (int)(SampleRate * seconds);
        var pcm = new byte[samples * 2];

        // A quiet 440 Hz tone rather than silence: a file of zeros compresses to nothing and would
        // hide a truncation bug behind a plausible byte count.
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * i / SampleRate) * 3000);
            pcm[i * 2] = (byte)(value & 0xFF);
            pcm[(i * 2) + 1] = (byte)((value >> 8) & 0xFF);
        }

        return pcm;
    }

    public static byte[] Silence(double seconds)
    {
        var pcm = Pcm(seconds);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);

        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);              // PCM
        writer.Write((short)1);              // mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);        // byte rate
        writer.Write((short)2);              // block align
        writer.Write((short)16);             // bits per sample
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();

        return buffer.ToArray();
    }
}

internal sealed record Args(
    bool NoReady,
    bool ExitOnStart,
    int SlowReadyMs,
    object[]? Capabilities,
    string? AudioFailCode = null,
    bool AudioNoSegments = false,
    string? ImageFailCode = null,
    int ImagePadBytes = 0,
    object[]? RedeclareOnPing = null,
    bool WedgeOnPing = false,
    int ImageStepMs = 0,
    bool IgnoreCancel = false,
    string? ImageProjection = null,
    string? ImageSeam = null,
    bool ImageNoAutoTrigger = false,
    bool ImageRepairWorse = false,
    string? VideoFailCode = null,
    int VideoStepMs = 0,
    int VideoPadBytes = 0,
    int SpeechChunkBytes = 0,
    double SpeechSeconds = 0,
    bool SpeechRateShift = false,
    bool SpeechNoAudio = false,
    string[]? Fetching = null,
    int AudioDelayMs = 0)
{
    public static Args Parse(string[] args)
    {
        var noReady = false;
        var exitOnStart = false;
        var slowReadyMs = 0;
        object[]? capabilities = null;
        string? audioFailCode = null;
        var audioNoSegments = false;
        string? imageFailCode = null;
        var imagePadBytes = 0;
        object[]? redeclareOnPing = null;
        string[]? fetching = null;
        var wedgeOnPing = false;
        var imageStepMs = 0;
        var ignoreCancel = false;
        string? imageProjection = null;
        string? imageSeam = null;
        var imageNoAutoTrigger = false;
        var imageRepairWorse = false;
        string? videoFailCode = null;
        var videoStepMs = 0;
        var videoPadBytes = 0;
        var speechChunkBytes = 0;
        var speechSeconds = 0d;
        var speechRateShift = false;
        var speechNoAudio = false;
        var audioDelayMs = 0;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--no-ready":
                    noReady = true;
                    break;
                case "--exit-on-start":
                    exitOnStart = true;
                    break;
                case "--slow-ready" when i + 1 < args.Length:
                    slowReadyMs = int.Parse(args[++i]);
                    break;
                case "--capabilities" when i + 1 < args.Length:
                    capabilities = ParseCapabilities(args[++i]);
                    break;
                case "--audio-fail" when i + 1 < args.Length:
                    audioFailCode = args[++i];
                    break;
                case "--audio-no-segments":
                    audioNoSegments = true;
                    break;
                case "--image-fail" when i + 1 < args.Length:
                    imageFailCode = args[++i];
                    break;
                case "--image-pad-bytes" when i + 1 < args.Length:
                    imagePadBytes = int.Parse(args[++i]);
                    break;
                case "--wedge-on-ping":
                    wedgeOnPing = true;
                    break;
                case "--redeclare-on-ping" when i + 1 < args.Length:
                    redeclareOnPing = ParseCapabilities(args[++i]);
                    break;
                case "--fetching" when i + 1 < args.Length:
                    fetching = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
                case "--image-step-ms" when i + 1 < args.Length:
                    imageStepMs = int.Parse(args[++i]);
                    break;
                case "--ignore-cancel":
                    ignoreCancel = true;
                    break;
                case "--image-projection" when i + 1 < args.Length:
                    imageProjection = args[++i];
                    break;
                case "--image-seam" when i + 1 < args.Length:
                    imageSeam = args[++i];
                    break;
                case "--image-no-auto-trigger":
                    imageNoAutoTrigger = true;
                    break;
                case "--image-repair-worse":
                    imageRepairWorse = true;
                    break;
                case "--video-fail" when i + 1 < args.Length:
                    videoFailCode = args[++i];
                    break;
                case "--video-step-ms" when i + 1 < args.Length:
                    videoStepMs = int.Parse(args[++i]);
                    break;
                case "--video-pad-bytes" when i + 1 < args.Length:
                    videoPadBytes = int.Parse(args[++i]);
                    break;
                case "--speech-chunk-bytes" when i + 1 < args.Length:
                    speechChunkBytes = int.Parse(args[++i]);
                    break;
                case "--speech-seconds" when i + 1 < args.Length:
                    speechSeconds = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "--speech-rate-shift":
                    speechRateShift = true;
                    break;
                case "--speech-no-audio":
                    speechNoAudio = true;
                    break;
                case "--audio-delay-ms" when i + 1 < args.Length:
                    audioDelayMs = int.Parse(args[++i]);
                    break;
            }
        }

        return new Args(
            noReady,
            exitOnStart,
            slowReadyMs,
            capabilities,
            audioFailCode,
            audioNoSegments,
            imageFailCode,
            imagePadBytes,
            redeclareOnPing,
            wedgeOnPing,
            imageStepMs,
            ignoreCancel,
            imageProjection,
            imageSeam,
            imageNoAutoTrigger,
            imageRepairWorse,
            videoFailCode,
            videoStepMs,
            videoPadBytes,
            speechChunkBytes,
            speechSeconds,
            speechRateShift,
            speechNoAudio,
            fetching,
            audioDelayMs);
    }

    /// <summary>"transcribe:a,b;speak:c" → the capability list a ready frame carries.</summary>
    private static object[] ParseCapabilities(string spec) =>
        spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .Select(object (parts) => new
            {
                kind = parts[0].Trim(),
                models = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            })
            .ToArray();
}
