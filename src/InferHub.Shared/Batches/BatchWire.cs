using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.OpenAi;

namespace InferHub.Shared.Batches;

/// <summary>
/// Phase 173 D3: OpenAI's file and batch objects and the error bodies, rendered once for both hosts — a field added later
/// appears on the hub and on a solo node together.
/// </summary>
public static class BatchWire
{
    /// <summary>OpenAI's objects carry snake_case names and nulls; they are written as they are spelled here.</summary>
    public static readonly JsonSerializerOptions Json = new();

    /// <summary>The error envelope's own options (camel-cased record properties, as the hub's 3.122 answered).</summary>
    public static readonly JsonSerializerOptions ErrorJson = new(JsonSerializerDefaults.Web);

    public static object FileObject(BatchFile file, DateTimeOffset expiresAt) => new
    {
        id = file.Id,
        @object = "file",
        bytes = file.Bytes.Length,
        created_at = file.CreatedAt.ToUnixTimeSeconds(),
        expires_at = expiresAt.ToUnixTimeSeconds(),
        filename = file.Filename,
        purpose = file.Purpose,
        status = "processed",
        status_details = (string?)null
    };

    /// <summary>OpenAI's batch object, nulls included — the SDKs' typed models read every field.</summary>
    public static Dictionary<string, object?> BatchObject(Batch batch, bool withClient = false)
    {
        static long? Unix(DateTimeOffset? at) => at?.ToUnixTimeSeconds();

        var fields = new Dictionary<string, object?>
        {
            ["id"] = batch.Id,
            ["object"] = "batch",
            ["endpoint"] = batch.Endpoint,
            ["errors"] = batch.Errors.Count == 0 ? null : new
            {
                @object = "list",
                data = batch.Errors.Select(e => new { code = e.Code, message = e.Message, param = e.Param, line = e.Line }).ToArray()
            },
            ["input_file_id"] = batch.InputFileId,
            ["completion_window"] = BatchVocabulary.Window,
            ["status"] = batch.Status,
            ["output_file_id"] = batch.OutputFileId,
            ["error_file_id"] = batch.ErrorFileId,
            ["created_at"] = Unix(batch.CreatedAt),
            ["in_progress_at"] = Unix(batch.InProgressAt),
            ["expires_at"] = Unix(batch.ExpiresAt),
            ["finalizing_at"] = Unix(batch.FinalizingAt),
            ["completed_at"] = Unix(batch.CompletedAt),
            ["failed_at"] = Unix(batch.FailedAt),
            ["expired_at"] = Unix(batch.ExpiredAt),
            ["cancelling_at"] = Unix(batch.CancellingAt),
            ["cancelled_at"] = Unix(batch.CancelledAt),
            ["request_counts"] = new { total = batch.Total, completed = batch.CompletedCount, failed = batch.FailedCount },
            ["metadata"] = batch.Metadata
        };

        // Phase 179: present only on a batch that was scattered, so every other object is OpenAI's to the byte.
        if (batch.Spread?.Invoke() is { } spread)
        {
            fields["inferhub_scatter"] = spread;
        }

        if (withClient)
        {
            fields["client"] = batch.ClientId;
        }

        return fields;
    }

    /// <summary>A page of <c>GET /v1/batches</c>: newest first, after the id named, at most 100.</summary>
    public static object BatchList(IReadOnlyList<Batch> all, int? limit, string? after)
    {
        var start = after is null ? 0 : all.ToList().FindIndex(b => b.Id == after) + 1;
        var page = all.Skip(start).Take(Math.Clamp(limit ?? 20, 1, 100)).ToArray();

        return new
        {
            @object = "list",
            data = page.Select(b => BatchObject(b)).ToArray(),
            first_id = page.FirstOrDefault()?.Id,
            last_id = page.LastOrDefault()?.Id,
            has_more = start + page.Length < all.Count
        };
    }

    /// <summary>The error body of a call about a file or a batch, in OpenAI's vocabulary.</summary>
    public static OpenAiErrorEnvelope Error(int status, string message, string? param = null, string? code = null)
    {
        var type = status switch
        {
            404 => OpenAiErrorTypes.NotFound,
            429 => OpenAiErrorTypes.RateLimit,
            < 500 => OpenAiErrorTypes.InvalidRequest,
            _ => OpenAiErrorTypes.ApiError
        };

        return OpenAiErrorEnvelope.Create(message, type, code, param);
    }

    /// <summary>The body a line's output carries when the endpoint answered an error (161: what an HTTP caller would have read).</summary>
    public static JsonNode? LineError(int status, string message)
    {
        var (type, code) = status switch
        {
            404 => (OpenAiErrorTypes.NotFound, "model_not_found"),
            429 => (OpenAiErrorTypes.RateLimit, "rate_limit_exceeded"),
            402 => (OpenAiErrorTypes.RateLimit, "insufficient_quota"),
            < 500 => (OpenAiErrorTypes.InvalidRequest, (string?)null),
            _ => (OpenAiErrorTypes.ApiError, (string?)null)
        };

        return JsonSerializer.SerializeToNode(OpenAiErrorEnvelope.Create(message, type, code, null), BatchBook.OpenAiJson);
    }

    /// <summary>A line whose endpoint refused it with an <see cref="OpenAiRequestException"/>.</summary>
    public static JsonNode? LineError(OpenAiRequestException ex) =>
        JsonSerializer.SerializeToNode(OpenAiErrorEnvelope.Create(ex.Message, ex.Type, ex.Code, ex.Param), BatchBook.OpenAiJson);
}
