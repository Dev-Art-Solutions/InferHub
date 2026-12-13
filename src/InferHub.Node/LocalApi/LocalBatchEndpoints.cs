using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Shared.Batches;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace InferHub.Node.LocalApi;

/// <summary>
/// Phase 173: <c>/v1/files</c> and <c>/v1/batches</c> served by the node itself. Same paths, bodies, statuses and objects as the
/// coordinator's <c>BatchEndpoints</c> — the parts a caller observes are <see cref="BatchBook"/>'s and <see cref="BatchWire"/>'s
/// on both — minus the client scope (38 D9: one owner here), the cluster's 503 and the admin listing (37 D5: solo has no admin
/// surface; <c>GET /v1/batches</c> already lists every batch on the box). Behind <c>LocalApiAuthMiddleware</c>'s <c>/v1</c>.
/// </summary>
internal static class LocalBatchEndpoints
{
    public static IEndpointRouteBuilder MapLocalBatchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/files", UploadAsync);
        app.MapGet("/v1/files", (LocalBatchRunner batches, string? purpose) => Off(batches) ?? Json(new
        {
            @object = "list",
            data = batches.Book.FilesOf(LocalBatchRunner.SoloClient, purpose).Select(f => BatchWire.FileObject(f, batches.Book.ExpiresAt(f))).ToArray(),
            has_more = false
        }));
        app.MapGet("/v1/files/{id}", (string id, LocalBatchRunner batches) =>
            Off(batches) ?? (Find(batches, id) is { } file ? Json(BatchWire.FileObject(file, batches.Book.ExpiresAt(file))) : FileNotFound(id)));
        app.MapGet("/v1/files/{id}/content", (string id, LocalBatchRunner batches) =>
            Off(batches) ?? (Find(batches, id) is { } file ? Results.Bytes(file.Bytes, "application/octet-stream") : FileNotFound(id)));
        app.MapDelete("/v1/files/{id}", (string id, LocalBatchRunner batches) =>
        {
            if (Off(batches) is { } off)
            {
                return off;
            }

            if (Find(batches, id) is not { } file)
            {
                return FileNotFound(id);
            }

            batches.Book.DeleteFile(file);
            return Json(new { id, @object = "file", deleted = true });
        });

        app.MapPost("/v1/batches", CreateAsync);
        app.MapGet("/v1/batches", (LocalBatchRunner batches, int? limit, string? after) =>
            Off(batches) ?? Json(BatchWire.BatchList(batches.Book.BatchesOf(LocalBatchRunner.SoloClient), limit, after)));
        app.MapGet("/v1/batches/{id}", (string id, LocalBatchRunner batches) =>
            Off(batches) ?? (batches.Book.Find(id, LocalBatchRunner.SoloClient) is { } batch ? Json(BatchWire.BatchObject(batch)) : BatchNotFound(id)));
        app.MapPost("/v1/batches/{id}/cancel", (string id, LocalBatchRunner batches) =>
        {
            if (Off(batches) is { } off)
            {
                return off;
            }

            if (batches.Book.Find(id, LocalBatchRunner.SoloClient) is not { } batch)
            {
                return BatchNotFound(id);
            }

            if (batch.IsTerminal)
            {
                return Error(409, $"batch '{id}' is already {batch.Status}", code: "batch_not_cancellable");
            }

            batches.Book.Cancel(batch);
            return Json(BatchWire.BatchObject(batch));
        });

        return app;
    }

    private static BatchFile? Find(LocalBatchRunner batches, string id) => batches.Book.FindFile(id, LocalBatchRunner.SoloClient);

    private static IResult Json(object value, int status = StatusCodes.Status200OK) => Results.Json(value, BatchWire.Json, statusCode: status);

    private static IResult? Off(LocalBatchRunner batches) => batches.Book.Enabled
        ? null
        : Error(404, $"batches are off on this node ({BatchesOptions.SectionName}:{nameof(BatchesOptions.Enabled)})", code: "not_found");

    private static IResult FileNotFound(string id) => Error(404, $"file '{id}' not found", "file_id", "file_not_found");

    private static IResult BatchNotFound(string id) => Error(404, $"batch '{id}' not found", "batch_id", "batch_not_found");

    private static IResult Error(int status, string message, string? param = null, string? code = null) =>
        Results.Json(BatchWire.Error(status, message, param, code), BatchWire.ErrorJson, statusCode: status);

    private static IResult Refused(HttpContext http, BatchRefusal refusal)
    {
        if (refusal.RetryAfterSeconds is { } retry)
        {
            http.Response.Headers.RetryAfter = retry.ToString();
        }

        return Error(refusal.Status, refusal.Message, refusal.Param, refusal.Code);
    }

    /// <summary>
    /// The hub's reading of the form (161): section by section and counted as it arrives, because <c>ReadFormAsync</c> would spill
    /// a section over 64 KB into a temp file (53's finding) and a batch file is a file of prompts. ASP.NET's reader is not
    /// Shared's to use (rule 1), so each host reads the form; what it hands the book is the same three values.
    /// </summary>
    private static async Task<IResult> UploadAsync(HttpContext http, LocalBatchRunner batches, CancellationToken cancellationToken)
    {
        if (Off(batches) is { } off)
        {
            return off;
        }

        var limit = batches.Book.Options.MaxFileBytes;

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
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

        var (file, refusal) = batches.Book.Upload(LocalBatchRunner.SoloClient, purpose, Path.GetFileName(filename!), bytes);
        return refusal is not null ? Refused(http, refusal) : Json(BatchWire.FileObject(file!, batches.Book.ExpiresAt(file!)));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, LocalBatchRunner batches, CancellationToken cancellationToken)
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

        // 40's capability switch, asked at the door: a batch whose every line would be refused is refused once.
        var endpoint = Text(body["endpoint"]);
        var capability = endpoint == BatchVocabulary.Embeddings ? CapabilityKinds.Embed : CapabilityKinds.Chat;

        if (LocalApiEndpoints.CapabilityDisabled(http, capability, out var disabled))
        {
            return Error(503, disabled, code: "capability_not_served");
        }

        Dictionary<string, string>? metadata = null;

        if (body["metadata"] is JsonObject pairs)
        {
            if (pairs.Count > 16 || pairs.Any(p => p.Key.Length > 64 || Text(p.Value) is not { Length: <= 512 }))
            {
                return Error(400, "metadata holds at most 16 pairs of a key up to 64 characters and a string value up to 512", "metadata");
            }

            metadata = pairs.ToDictionary(p => p.Key, p => Text(p.Value)!);
        }

        var (batch, refusal) = batches.Create(Text(body["input_file_id"]), endpoint, Text(body["completion_window"]), metadata);
        return refusal is not null ? Refused(http, refusal) : Json(BatchWire.BatchObject(batch!));
    }
}
