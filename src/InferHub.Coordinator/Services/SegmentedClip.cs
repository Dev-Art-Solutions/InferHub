using InferHub.Shared.Contracts;
using InferHub.Shared.Images;

namespace InferHub.Coordinator.Services;

/// <summary>
/// One long clip on several nodes (phase 190): the plan, then the segments, then the join — each a <see cref="Piece"/> the
/// job registry's walk places like a job of its own. What the clip knows is which pieces wait, which run where, and what the
/// delivered ones are worth; what to do with a result is the registry's, because the meter, the store and the log are.
/// </summary>
/// <remarks>
/// Every member is called from the pump (one walk at a time) or from a piece's dispatch finishing, several at once, so
/// every read and write is under <see cref="gate"/>.
/// </remarks>
internal sealed class SegmentedClip(ISegmentableClip request, long seed, int maxSegments, int maxAttempts)
{
    public enum PieceKind
    {
        /// <summary>The node probes the clip and answers how it is cut (D2).</summary>
        Plan,

        /// <summary>The plan said it fits: the caller's request, exactly as v3.150 sent it (D1).</summary>
        Whole,

        /// <summary>One window of the clip (D3).</summary>
        Segment,

        /// <summary>The segments laid on one timeline, the source's sound over them (D4).</summary>
        Join
    }

    public sealed class Piece(PieceKind kind, int index)
    {
        public PieceKind Kind { get; } = kind;

        /// <summary>The segment's index; 0 for the other kinds.</summary>
        public int Index { get; } = index;

        public int Attempts { get; set; }

        public bool Running { get; set; }

        public string? NodeId { get; set; }

        /// <summary>The highest step this segment reported, kept across a second attempt so progress never goes back.</summary>
        public int Step { get; set; }

        public int? TotalSteps { get; set; }

        public string Describe() => Kind == PieceKind.Segment ? $"segment {Index}" : Kind.ToString().ToLowerInvariant();
    }

    private readonly Lock gate = new();
    private readonly List<Piece> waiting = [new Piece(PieceKind.Plan, 0)];
    private readonly List<Piece> running = [];
    private ToolAttachment?[] delivered = [];
    private Piece[] segments = [];
    private double units;

    public ISegmentableClip Request { get; } = request;

    public long Seed { get; } = seed;

    public VideoSegmentPlan? Plan { get; private set; }

    /// <summary>Set once, by whichever ending came first. Results that arrive after it are dropped.</summary>
    public bool Ended { get; private set; }

    /// <summary>Megapixel-steps summed over the segments that came back (D5): a lost attempt is not in it.</summary>
    public double Units
    {
        get
        {
            lock (gate)
            {
                return units;
            }
        }
    }

    public int SegmentCount
    {
        get
        {
            lock (gate)
            {
                return segments.Length;
            }
        }
    }

    /// <summary>What the walk may place now, in order: the plan, or the segments by index, or the join.</summary>
    public IReadOnlyList<Piece> Waiting()
    {
        lock (gate)
        {
            return Ended ? [] : [.. waiting];
        }
    }

    public bool HasRunning
    {
        get
        {
            lock (gate)
            {
                return running.Count > 0;
            }
        }
    }

    /// <summary>The walk placed it on a node. False when it was no longer waiting — another walk, or the clip ended.</summary>
    public bool Start(Piece piece, string nodeId)
    {
        lock (gate)
        {
            if (Ended || !waiting.Remove(piece))
            {
                return false;
            }

            piece.Attempts++;
            piece.Running = true;
            piece.NodeId = nodeId;
            running.Add(piece);
            return true;
        }
    }

    /// <summary>The piece's dispatch is over, whatever its outcome. Called once per <see cref="Start"/>.</summary>
    public void Stopped(Piece piece)
    {
        lock (gate)
        {
            piece.Running = false;
            running.Remove(piece);
        }
    }

    /// <summary>
    /// Its node disappeared (D5). True and waiting again when it has an attempt left; false when the clip must fail.
    /// </summary>
    public bool Retry(Piece piece)
    {
        lock (gate)
        {
            if (Ended || piece.Attempts >= maxAttempts)
            {
                return false;
            }

            // Back in index order, so the walk keeps sending the segments in the clip's order.
            var at = waiting.FindIndex(other => other.Index > piece.Index);
            waiting.Insert(at < 0 ? waiting.Count : at, piece);
            return true;
        }
    }

    /// <summary>The plan arrived: a whole clip is one more piece; a long one is a piece per segment.</summary>
    public void Planned(VideoSegmentPlan plan)
    {
        lock (gate)
        {
            if (Ended)
            {
                return;
            }

            Plan = plan;

            if (plan.Whole)
            {
                waiting.Add(new Piece(PieceKind.Whole, 0));
                return;
            }

            segments = [.. plan.Segments.Select(segment => new Piece(PieceKind.Segment, segment.Index))];
            delivered = new ToolAttachment?[segments.Length];
            waiting.AddRange(segments);
        }
    }

    /// <summary>A segment came back. True when it was the last one: the join is now waiting.</summary>
    public bool Delivered(Piece piece, ToolAttachment clip, double segmentUnits)
    {
        lock (gate)
        {
            if (Ended || delivered[piece.Index] is not null)
            {
                return false;
            }

            delivered[piece.Index] = clip;
            units += segmentUnits;

            if (delivered.Any(part => part is null))
            {
                return false;
            }

            waiting.Add(new Piece(PieceKind.Join, 0));
            return true;
        }
    }

    /// <summary>
    /// Records a segment's step and answers the clip's: the sum of every segment's best step, over every segment's total.
    /// Null for a piece that is not a segment — a plan and a join report no steps, and a whole clip reports its own.
    /// </summary>
    public (int Step, int Total)? Progress(Piece piece, int step, int? totalSteps)
    {
        lock (gate)
        {
            if (piece.Kind != PieceKind.Segment)
            {
                return null;
            }

            piece.Step = Math.Max(piece.Step, step);
            piece.TotalSteps = totalSteps ?? piece.TotalSteps;

            var each = segments.Select(s => s.TotalSteps).FirstOrDefault(total => total is > 0);
            return each is { } perSegment ? (segments.Sum(s => Math.Min(s.Step, perSegment)), perSegment * segments.Length) : null;
        }
    }

    /// <summary>Ends the clip. True for the caller that ended it, so one ending is written and counted.</summary>
    public bool End()
    {
        lock (gate)
        {
            if (Ended)
            {
                return false;
            }

            Ended = true;
            waiting.Clear();
            return true;
        }
    }

    /// <summary>What the piece's node is sent. A fresh id per attempt: a lost dispatch's id is never reused.</summary>
    public ToolJob ToolJobFor(Piece piece, Guid dispatchId)
    {
        lock (gate)
        {
            var (payload, attachments) = piece.Kind switch
            {
                PieceKind.Plan => (VideoSegmentPlan.PlanPayload(Request, maxSegments), Request.Attachments),
                PieceKind.Whole => (Request.ToToolPayload(), Request.Attachments),
                PieceKind.Segment => (Plan!.SegmentPayload(Request, Plan.Segments[piece.Index], Seed), Request.Attachments),
                _ => (Plan!.JoinPayload(Request), VideoSegmentPlan.JoinParts([.. delivered.Select(part => part!)], Request.SoundParts))
            };

            return new ToolJob(dispatchId, Request.Capability, Request.Model, payload, attachments);
        }
    }
}
