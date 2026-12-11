using InferHub.Coordinator.Services;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// <c>GET /api/admin/model-aliases</c> (phase 171): each alias, the models behind it, where each is now, and the one that
/// answers. Admin-only: it names cloud providers, which an inference key is never told (65 D4).
/// </summary>
public static class ModelAliasEndpoints
{
    public static IEndpointRouteBuilder MapModelAliasEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/model-aliases", (ModelNames names, IServiceProvider services) =>
            Results.Ok(new { aliases = names.States(services.GetService<Cluster.ClusterPeers>()) }));
        return app;
    }
}
