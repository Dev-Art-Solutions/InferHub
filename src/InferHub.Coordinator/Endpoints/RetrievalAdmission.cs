using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Services;
using InferHub.Shared.Vector;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Phase 183. The routes that make the fleet embed for whoever called them — a document ingested, a text upserted or
/// queried on <c>/api/vector</c>, a search, a federated retrieval — take the caller's limits as a chat does (25): its
/// budget, its rate, its concurrency. Until v3.143 they were metered (the meter at the dispatcher's funnel) and admitted by
/// nothing, so a key whose <c>TokensPerDay</c> was spent kept embedding a library.
/// </summary>
/// <remarks>
/// An endpoint filter, so a route opts in where it is mapped and an MCP tool, which runs the route's own delegate
/// (165), passes through it once. The lease is held until the handler returns; these routes answer in one body.
/// </remarks>
internal static class RetrievalAdmission
{
    /// <summary>On every route that takes this door, so a test can find a retrieval route that forgot it (D1).</summary>
    internal sealed class Marker
    {
        public static readonly Marker Instance = new();
    }

    public static TBuilder AdmitsRetrieval<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(Marker.Instance);
        builder.AddEndpointFilter(async (context, next) =>
        {
            // D2: a vector the caller computed is a write or a read of the store, and the fleet does nothing for it.
            if (context.Arguments.Any(CarriesItsVector))
            {
                return await next(context);
            }

            var http = context.HttpContext;
            var admission = http.RequestServices.GetRequiredService<AdmissionControl>()
                .TryAdmitRetrieval(BearerApiKeyMiddleware.ClientOf(http));

            if (!admission.Allowed)
            {
                if (admission.RetryAfterSeconds is { } retryAfter)
                {
                    http.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                // D3: in the shape these routes give every other refusal, with the seconds a chat's 429 carries.
                return Results.Json(
                    new { error = admission.Message, retryAfterSeconds = admission.RetryAfterSeconds },
                    statusCode: admission.Status);
            }

            try
            {
                return await next(context);
            }
            finally
            {
                admission.Lease?.Dispose();
            }
        });

        return builder;
    }

    private static bool CarriesItsVector(object? argument) => argument switch
    {
        VectorUpsert upsert => upsert.Vector is { Length: > 0 },
        VectorQuery query => query.Vector is { Length: > 0 },
        _ => false
    };
}
