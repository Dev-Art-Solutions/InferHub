using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Services;
using InferHub.Shared.OpenAi;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace InferHub.Coordinator.OpenAi;

/// <summary>
/// Phase 161: OpenAI's Files and Batch APIs, as far as a batch needs them — <c>/v1/files</c> (upload, list, read, delete) and
/// <c>/v1/batches</c> (create, read, list, cancel). Under the bearer guard's <c>/v1</c> prefix (21 D2); a file and a batch are
/// their submitter's, and another client's id is the 404 of one that never existed (25 D4). <c>/api/admin/batches</c> lists
/// every batch for an operator — names and counts, never a line.
/// </summary>
public static class BatchEndpoints
{
    // OpenAI's objects carry snake_case names and nulls; they are written as they are spelled here.
    private static readonly JsonSerializerOptions Wire = new();

    public static IEndpointRouteBuilder MapBatchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/files", UploadAsync);
        app.MapGet("/v1/files", (HttpContext http, BatchRegistry batches, string? purpose) => Off(batches) ?? Json(new
        {
            @object = "list",
            data = batches.FilesOf(ClientOf(http), purpose).Select(f => FileObject(f, batches)).ToArray(),
            has_more = false
        }));
        app.MapGet("/v1/files/{id}", (string id, HttpContext http, BatchRegistry batches) =>
            Off(batches) ?? (batches.FindFile(id, ClientOf(http)) is { } file ? Json(FileObject(file, batches)) : FileNotFound(id)));
        app.MapGet("/v1/files/{id}/content", (string id, HttpContext http, BatchRegistry batches) =>
            Off(batches) ?? (batches.FindFile(id, ClientOf(http)) is { } file
                ? Results.Bytes(file.Bytes, "application/octet-stream")
                : FileNotFound(id)));
        app.MapDelete("/v1/files/{id}", (string id, HttpContext http, BatchRegistry batches) =>
        {
            if (Off(batches) is { } off)
            {
                return off;
            }

            if (batches.FindFile(id, ClientOf(http)) is not { } file)
            {
                return FileNotFound(id);
            }

            batches.DeleteFile(file);
            return Json(new { id, @object = "file", deleted = true });
        });

        app.MapPost("/v1/batches", CreateAsync);
        app.MapGet("/v1/batches", (HttpContext http, BatchRegistry batches, int? limit, string? after) =>
        {
            if (Off(batches) is { } off)
            {
                return off;
            }

            var all = batches.BatchesOf(ClientOf(http));
            var start = after is null ? 0 : all.ToList().FindIndex(b => b.Id == after) + 1;
            var page = all.Skip(start).Take(Math.Clamp(limit ?? 20, 1, 100)).ToArray();

            return Json(new
            {
                @object = "list",
                data = page.Select(b => BatchObject(b)).ToArray(),
                first_id = page.FirstOrDefault()?.Id,
                last_id = page.LastOrDefault()?.Id,
                has_more = start + page.Length < all.Count
            });
        });
        app.MapGet("/v1/batches/{id}", (string id, HttpContext http, BatchRegistry batches) =>
            Off(batches) ?? (batches.Lookup(id, ClientOf(http)) switch
            {
                ({ } batch, _) => Json(BatchObject(batch)),
                (null, { } member) => Elsewhere(http, id, member),
                _ => BatchNotFound(id)
            }));
        app.MapPost("/v1/batches/{id}/cancel", (string id, HttpContext http, BatchRegistry batches) =>
        {
            if (Off(batches) is { } off)
            {
                return off;
            }

            var (batch, member) = batches.Lookup(id, ClientOf(http));

            if (batch is null)
            {
                return member is null ? BatchNotFound(id) : Elsewhere(http, id, member);
            }

            if (batch.IsTerminal)
            {
                return Error(409, $"batch '{id}' is already {batch.Status}", code: "batch_not_cancellable");
            }

            batches.Cancel(batch);
            return Json(BatchObject(batch));
        });

        app.MapGet("/api/admin/batches", (BatchRegistry batches) => Results.Json(new
        {
            enabled = batches.Enabled,
            storedBytes = batches.StoredBytes,
            maxStoredBytes = batches.Options.MaxStoredBytes,
            persistence = batches.Persistence,
            retentionSeconds = batches.Options.RetentionSeconds,
            batches = batches.All().Select(b => BatchObject(b, withClient: true)).ToArray()
        }, Wire));

        return app;
    }

    private static string ClientOf(HttpContext http) => BearerApiKeyMiddleware.ClientOf(http).Id;

    private static IResult Json(object value, int status = StatusCodes.Status200OK) => Results.Json(value, Wire, statusCode: status);

    private static IResult? Off(BatchRegistry batches) => batches.Enabled
        ? null
        : Error(404, $"batches are off on this hub ({BatchesOptions.SectionName}:{nameof(BatchesOptions.Enabled)})", code: "not_found");

    private static IResult FileNotFound(string id) => Error(404, $"file '{id}' not found", "file_id", "file_not_found");

    private static IResult BatchNotFound(string id) => Error(404, $"batch '{id}' not found", "batch_id", "batch_not_found");

    /// <summary>Phase 162 D4: running on a member that is alive and did not answer just now — "try again", never the 404 that says give it up.</summary>
    private static IResult Elsewhere(HttpContext http, string id, string member)
    {
        http.Response.Headers.RetryAfter = "5";
        return Error(503, $"batch '{id}' runs on cluster member '{member}', which did not answer just now; ask again", "batch_id", "batch_elsewhere");
    }

    private static IResult Error(int status, string message, string? param = null, string? code = null)
    {
        var type = status switch
        {
            404 => OpenAiErrorTypes.NotFound,
            429 => OpenAiErrorTypes.RateLimit,
            < 500 => OpenAiErrorTypes.InvalidRequest,
            _ => OpenAiErrorTypes.ApiError
        };

        return Results.Json(OpenAiErrorEnvelope.Create(message, type, code, param), new JsonSerializerOptions(JsonSerializerDefaults.Web), statusCode: status);
    }

    private static IResult Refused(HttpContext http, BatchRefusal refusal)
    {
        if (refusal.RetryAfterSeconds is { } retry)
        {
            http.Response.Headers.RetryAfter = retry.ToString();
        }

        return Error(refusal.Status, refusal.Message, refusal.Param, refusal.Code);
    }

    /// <summary>
    /// <c>multipart/form-data</c> with <c>purpose</c> and <c>file</c>, read section by section with <see cref="MultipartReader"/> and
    /// counted as it arrives: <c>ReadFormAsync</c> would spill a section over 64 KB into an <c>ASPNETCORE_*.tmp</c> (53's finding),
    /// and a batch file is a file of prompts.
    /// </summary>
    private static async Task<IResult> UploadAsync(HttpContext http, BatchRegistry batches, CancellationToken cancellationToken)
    {
        if (Off(batches) is { } off)
        {
            return off;
        }

        var limit = batches.Options.MaxFileBytes;

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            // The file plus the form around it; the count below is what bounds the file itself.
            size.MaxRequestBodySize = limit + 64 * 1024;
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 } boundary)
        {
            return Error(400, "a file is uploaded as multipart/form-data with the fields 'purpose' and 'file'");
        }

        string? purpose = null, filename = null;
        byte[]? bytes = null;

        try
        {
            var reader = new MultipartReader(boundary, http.Request.Body);

            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                {
                    continue;
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;

                if (disposition.IsFileDisposition() || name == "file")
                {
                    filename = HeaderUtilities.RemoveQuotes(disposition.FileName).Value ?? "upload.jsonl";
                    using var buffer = new MemoryStream();
                    var chunk = new byte[81920];
                    int read;

                    while ((read = await section.Body.ReadAsync(chunk, cancellationToken)) > 0)
                    {
                        if (buffer.Length + read > limit)
                        {
                            return Error(413, $"the file is larger than {BatchesOptions.SectionName}:{nameof(BatchesOptions.MaxFileBytes)} ({limit} bytes)", "file");
                        }

                        buffer.Write(chunk, 0, read);
                    }

                    bytes = buffer.ToArray();
                }
                else if (name == "purpose")
                {
                    using var text = new StreamReader(section.Body);
                    purpose = (await text.ReadToEndAsync(cancellationToken)).Trim();
                }
            }
        }
        catch (BadHttpRequestException ex)
        {
            return Error(ex.StatusCode, ex.Message, "file");
        }
        catch (IOException ex)
        {
            return Error(400, $"the multipart body could not be read: {ex.Message}");
        }

        if (purpose is null)
        {
            return Error(400, "purpose is required", "purpose");
        }

        if (bytes is null)
        {
            return Error(400, "file is required", "file");
        }

        var (file, refusal) = batches.Upload(ClientOf(http), purpose, Path.GetFileName(filename!), bytes);
        return refusal is not null ? Refused(http, refusal) : Json(FileObject(file!, batches));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, BatchRegistry batches, CancellationToken cancellationToken)
    {
        if (Off(batches) is { } off)
        {
            return off;
        }

        JsonObject? body;

        try
        {
            body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: cancellationToken) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body is null)
        {
            return Error(400, "the body is {\"input_file_id\", \"endpoint\", \"completion_window\": \"24h\"}");
        }

        static string? Text(JsonNode? node) => (node as JsonValue)?.TryGetValue<string>(out var value) == true ? value : null;

        Dictionary<string, string>? metadata = null;

        if (body["metadata"] is JsonObject pairs)
        {
            if (pairs.Count > 16 || pairs.Any(p => p.Key.Length > 64 || Text(p.Value) is not { Length: <= 512 }))
            {
                return Error(400, "metadata holds at most 16 pairs of a key up to 64 characters and a string value up to 512", "metadata");
            }

            metadata = pairs.ToDictionary(p => p.Key, p => Text(p.Value)!);
        }

        var (batch, refusal) = batches.Create(
            InferenceCore.ClientContext.From(http),
            Text(body["input_file_id"]),
            Text(body["endpoint"]),
            Text(body["completion_window"]),
            metadata,
            ProviderSteer.From(http.Request));

        return refusal is not null ? Refused(http, refusal) : Json(BatchObject(batch!));
    }

    private static object FileObject(BatchFile file, BatchRegistry batches) => new
    {
        id = file.Id,
        @object = "file",
        bytes = file.Bytes.Length,
        created_at = file.CreatedAt.ToUnixTimeSeconds(),
        expires_at = batches.ExpiresAt(file).ToUnixTimeSeconds(),
        filename = file.Filename,
        purpose = file.Purpose,
        status = "processed",
        status_details = (string?)null
    };

    /// <summary>OpenAI's batch object, nulls included — the SDKs' typed models read every field.</summary>
    internal static object BatchObject(Batch batch, bool withClient = false)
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

        if (withClient)
        {
            fields["client"] = batch.ClientId;
        }

        return fields;
    }
}
