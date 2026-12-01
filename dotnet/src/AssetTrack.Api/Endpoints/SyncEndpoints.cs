using AssetTrack.Api.Security;
using AssetTrack.Api.Sync;

namespace AssetTrack.Api.Endpoints;

public static class SyncEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/sync");
        g.MapPost("/push", async (PushIn body, HttpContext ctx, AuthService auth, EventSync sync) => Results.Ok(await sync.Push(body, await auth.Current(ctx), ctx)));
    }
}
