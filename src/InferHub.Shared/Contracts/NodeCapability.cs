using System.Text.Json.Serialization;

namespace InferHub.Shared.Contracts;

/// <summary>
/// What a node can <em>do</em> with a set of models, as opposed to which models it holds
/// (phase 40). The unit of routing is the pair <c>(kind, model)</c>: a flat model list is a
/// routing key with one dimension, and it encodes an assumption — that every model on a node
/// does the same kind of work — which stops being true the moment a node holds an embedding
/// model, a speech model, or anything a tool runtime provides.
/// </summary>
/// <remarks>
/// <see cref="Kind"/> is a plain string on the wire, not an enum. A node running a capability an
/// older coordinator has never heard of registers normally and is simply never routed for it,
/// which is what a fleet upgraded one box at a time needs.
/// </remarks>
public sealed record NodeCapability(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("models")] IReadOnlyList<string> Models);

/// <summary>The kinds this release knows how to route. Others are carried, not understood.</summary>
public static class CapabilityKinds
{
    public const string Chat = "chat";

    public const string Embed = "embed";

    /// <summary>Speech to text. Declared by a tool runtime from phase 41; nothing serves it yet.</summary>
    public const string Transcribe = "transcribe";

    /// <summary>Text to speech. Declared by a tool runtime from phase 41; nothing serves it yet.</summary>
    public const string Speak = "speak";

    /// <summary>
    /// Text to image (phase 46). Declared by a tool runtime, exactly as the two audio kinds are —
    /// the capability seam took a whole new modality with <b>no protocol change</b>, which is the
    /// thing phase 40 was built to make possible.
    /// </summary>
    /// <remarks>
    /// Generating is deliberately not editing. Phase 50 added a second kind,
    /// <see cref="ImageEdit"/>, rather than a per-model operation list, because the router filters
    /// on <c>(kind, model)</c> and nothing else — teaching it to read a nested operation set would
    /// mean teaching the affinity, the queue and the saturation logic the same thing. It is also a
    /// real distinction: FLUX.1-schnell has no official inpainting pipeline and SDXL does.
    /// </remarks>
    public const string Image = "image";

    /// <summary>
    /// Image to image: inpainting with a mask, plain img2img without one, and variations
    /// (phase 50, D1).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A node declares this for exactly the recipes whose <c>operations</c> include <c>edit</c> or
    /// <c>variation</c>, so a box holding only <c>flux-schnell</c> declares <c>image</c> and an
    /// <b>empty</b> <c>image-edit</c> — which is a statement rather than a silence, and is what
    /// turns "FLUX cannot inpaint" into a <c>503</c> at the edge instead of a stack trace out of a
    /// pipeline forty seconds later.
    /// </para>
    /// <para>
    /// <b>It is a separate kind and not a flag</b> because the routing key has two dimensions and
    /// only two. Everything downstream — affinity, the queue, saturation, the phase-47 job pump —
    /// already speaks <c>(kind, model)</c>, and none of it learned anything in phase 50.
    /// </para>
    /// </remarks>
    public const string ImageEdit = "image-edit";

    /// <summary>
    /// Text to video (phase 57). Declared by the <em>same</em> tool runtime and the same worker the
    /// two image kinds come from — a recipe says <c>"media": "video"</c> and the worker declares this
    /// kind for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The seam took a third modality with no protocol change, which is phase-40 D1 paying for itself
    /// for the third time: a <c>ToolJob</c> carries the request, and neither <c>InferenceJob</c>, the
    /// dispatcher, the router nor the mesh learned anything.
    /// </para>
    /// <para>
    /// <b>Image-to-video is deliberately not this kind and is not in this release</b> (57's non-goals).
    /// It takes a second input path and is 50 D1's argument unchanged — a separate kind rather than a
    /// flag, because the router filters on <c>(kind, model)</c> and nothing else.
    /// </para>
    /// </remarks>
    public const string Video = "video";

    /// <summary>
    /// Video to video (phase 189): a clip goes in and is restyled, edited under a mask, or extended.
    /// </summary>
    /// <remarks>
    /// A kind of its own for 50 D1's reason: the router keys on <c>(kind, model)</c> and nothing else, and a
    /// model that edits a clip but was never run from text must never be routed a text clip. The worker
    /// declares it for the video recipes whose operations include <c>restyle</c>, <c>inpaint</c> or
    /// <c>extend</c>. <see cref="IsVideo"/> answers for both kinds, because the job surface — an id, the
    /// content route, the console's list — is the same for an edited clip as for a made one.
    /// </remarks>
    public const string VideoEdit = "video-edit";

    /// <summary>
    /// Lip sync (phase 191): a clip and a voice in, the same clip with the mouth following the voice out.
    /// </summary>
    /// <remarks>
    /// A third video kind for 50 D1's reason: a model that moves a mouth must never be routed a clip to restyle or a
    /// prompt to film. <see cref="IsVideo"/> answers for it, because its answer is a clip on the same job surface.
    /// </remarks>
    public const string LipSync = "lipsync";

    /// <summary>
    /// Reranking a retrieved candidate set (phase 80). Declared by a tool runtime, exactly as the
    /// audio and image kinds are: a cross-encoder is a model, but not one with an Ollama shape, so
    /// it is a tool worker rather than a backend model. <see cref="Vector.IReranker"/> is the seam
    /// on the .NET side that either calls a chat model directly (<c>LlmReranker</c>) or routes here.
    /// </summary>
    public const string Rerank = "rerank";

    /// <summary>
    /// Scoring a closed set of answers (phase 94): colibri's Brio, where the engine reads the
    /// log-probability of each allowed option instead of generating, and answers with a
    /// distribution. Declared by the colibri <em>backend</em> (67 D4), not a tool runtime, and it
    /// travels as a <see cref="ToolJob"/> because it has no Ollama shape (40 D3).
    /// </summary>
    public const string Score = "score";

    /// <summary>
    /// colibri's System One (phase 111): <c>POST /v1/systemone</c>, typed questions about one state, a
    /// probability per allowed option — the one decision API colibri 2.0 kept when it removed
    /// <c>/v1/brio</c>. A separate kind from <see cref="Score"/> so a hub never sends it to a node from
    /// before this phase, which would post it to <c>/v1/brio</c>; it travels as a <see cref="ToolJob"/>
    /// for the same reason.
    /// </summary>
    public const string Decide = "decide";

    /// <summary>
    /// llama.cpp's own routes — <c>/completion</c> with a grammar, <c>/infill</c>, <c>/tokenize</c> and
    /// the rest of <c>LlamaCppNative.Operations</c> (phase 96, D4). Declared by a <c>llamacpp</c>
    /// router engine for every model it lists; it travels as a <see cref="ToolJob"/> for
    /// <see cref="Score"/>'s reason — none of it has an Ollama shape (40 D3).
    /// </summary>
    public const string LlamaCpp = "llamacpp";

    /// <summary>
    /// Only used at the client edge, for error messages. The mesh carries any string — see the
    /// remarks on <see cref="NodeCapability"/>.
    /// </summary>
    public static bool IsWellKnown(string? kind) =>
        kind is Chat or Embed or Transcribe or Speak or Image or ImageEdit or Video or VideoEdit or LipSync or Rerank or Score or Decide or LlamaCpp;

    /// <summary>
    /// Either image kind — the question everything that reasons about a <em>recipe</em> asks.
    /// </summary>
    /// <remarks>
    /// Editing and generating are separate for <b>routing</b>, which is what phase-50 D1 is about.
    /// They are not separate for the licence gate, the VRAM budget or the residency map, because an
    /// edit loads exactly the same weights: <c>AutoPipelineForInpainting.from_pipe</c> reuses the
    /// components rather than loading a second copy. A node that applied its licence gate to
    /// <c>image</c> only would happily edit with a model whose licence nobody accepted.
    /// </remarks>
    public static bool IsImageKind(string? kind) =>
        string.Equals(kind, Image, StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, ImageEdit, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Any kind served from a <em>recipe</em> — the two image kinds and video (phase 57, D3).
    /// </summary>
    /// <remarks>
    /// This is <see cref="IsImageKind"/>'s argument one level up, and it is the predicate the licence
    /// gate, the VRAM budget and the residency map ask. A node that applied its licence gate to the
    /// image kinds only would happily render video with weights whose licence nobody accepted — which
    /// is exactly the failure phase 50 headed off between generating and editing, in a release where
    /// there was only one more kind to forget.
    /// </remarks>
    public static bool IsGenerativeMedia(string? kind) =>
        IsImageKind(kind) || IsVideo(kind);

    /// <summary>
    /// Any video kind, as a predicate the job routes scope on (phase 57; <see cref="VideoEdit"/> since 189, <see cref="LipSync"/> since 191).
    /// </summary>
    public static bool IsVideo(string? kind) =>
        string.Equals(kind, Video, StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, VideoEdit, StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, LipSync, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The capability an Ollama-shaped job kind needs. <c>generate</c> and <c>chat</c> are both
    /// text generation and share one capability; a node that can do one can do the other, because
    /// the backend endpoint behind them is the same. Anything unrecognised (today: the internal
    /// <c>vector-query</c> job) routes without a capability filter, exactly as it did before.
    /// </summary>
    public static string? ForJobKind(string? jobKind) => jobKind switch
    {
        "chat" or "generate" => Chat,
        "embed" => Embed,
        _ => null
    };
}
