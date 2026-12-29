namespace Watcher.Server;

public static class ActivityBatchEndpoints
{
    public static void MapActivityBatchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/activity", async (HttpContext ctx, Db db, ServerConfig cfg, ReportFactsService facts) =>
        {
            if (AgentAccess.Authenticate(ctx, db, cfg, AgentAuth.KindVideo) is not { } caller) return Results.Empty;
            if (caller.Identity is not { } identity) return Results.StatusCode(403);
            if (!ctx.Request.HasJsonContentType()) return Results.StatusCode(415);
            if (ctx.Request.ContentLength > ActivityBatch.MaxBytes) return Results.StatusCode(413);
            // Ограничиваем и chunked-запросы до разбора JSON.
            byte[] buffer = new byte[ActivityBatch.MaxBytes + 1];
            int size = await ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ctx.RequestAborted);
            if (size > ActivityBatch.MaxBytes) return Results.StatusCode(413);
            if (ActivityBatch.Parse(buffer.AsMemory(0, size)) is not { } batch || !batch.Valid())
                return Results.BadRequest(new { error = "invalid activity batch" });
            var result = db.IngestActivity(identity, batch, DateTime.UtcNow, cfg.RetentionDays);
            if (result == BatchResult.Stored) facts.Wake();
            return result switch
            {
                BatchResult.Stored or BatchResult.Duplicate => Results.Ok(new { batch.BatchId, duplicate = result == BatchResult.Duplicate }),
                BatchResult.Collision => Results.Conflict(new { error = "batch collision" }),
                BatchResult.Expired => Results.StatusCode(410),
                BatchResult.Invalid => Results.BadRequest(new { error = "invalid interval" }),
                _ => Results.StatusCode(422),
            };
        });

        app.MapDelete("/api/fleet/{hostId:long}/activity/{batchId:guid}", (HttpContext ctx, Db db,
            long hostId, Guid batchId, AuditLog audit, ReportFactsService facts) =>
        {
            if (!db.DeleteActivity(hostId, batchId)) return Results.NotFound();
            audit.Write(ctx, "activity.delete", $"host:{hostId}", new { batchId });
            facts.Wake();
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");
    }
}
