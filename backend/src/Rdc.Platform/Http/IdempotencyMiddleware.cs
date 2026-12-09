using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rdc.Platform.Db;
using Rdc.Platform.Security;

namespace Rdc.Platform.Http;

/// <summary>
/// Every mutating admin endpoint requires an Idempotency-Key header. A retry with the same key and
/// the same request returns the stored response; the same key with a different request is refused.
/// Runs after authorization so the key is scoped to the authenticated actor.
/// </summary>
public sealed class IdempotencyMiddleware(RequestDelegate next)
{
    public const string Header = "Idempotency-Key";

    public async Task InvokeAsync(HttpContext ctx, RdcDbContext db, ActorContext actor)
    {
        var endpoint = ctx.GetEndpoint();
        if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)
            || endpoint?.Metadata.GetMetadata<RequirePermissionMetadata>() is null)
        {
            await next(ctx);
            return;
        }

        var key = ctx.Request.Headers[Header].ToString();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
        {
            await Problems.WriteAsync(ctx, 400, "idempotency_key_required", $"Send a unique {Header} header (max 200 chars) on every write.");
            return;
        }

        ctx.Request.EnableBuffering();
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        ctx.Request.Body.Position = 0;
        var requestHash = Convert.ToHexStringLower(SHA256.HashData(
            [.. System.Text.Encoding.UTF8.GetBytes($"{ctx.Request.Method} {ctx.Request.Path}\n"), .. ms.ToArray()]));

        var existing = await db.Set<IdempotencyRecord>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Actor == actor.Id && r.Key == key, ctx.RequestAborted);
        if (existing is not null)
        {
            await ReplayAsync(ctx, existing, requestHash);
            return;
        }

        var record = new IdempotencyRecord { Key = key, Actor = actor.Id, RequestHash = requestHash };
        db.Set<IdempotencyRecord>().Add(record);
        try
        {
            await db.SaveChangesAsync(ctx.RequestAborted);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await Problems.WriteAsync(ctx, 409, "idempotency_in_progress", "A request with this Idempotency-Key is already being processed.");
            return;
        }
        db.Entry(record).State = EntityState.Detached;

        var originalBody = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try
        {
            await next(ctx);
        }
        finally
        {
            ctx.Response.Body = originalBody;
        }

        // Server errors are not cached: the client may retry them with the same key.
        if (ctx.Response.StatusCode >= 500)
            await db.Set<IdempotencyRecord>().Where(r => r.Actor == actor.Id && r.Key == key).ExecuteDeleteAsync(CancellationToken.None);
        else
            await db.Set<IdempotencyRecord>().Where(r => r.Actor == actor.Id && r.Key == key).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.StatusCode, ctx.Response.StatusCode)
                .SetProperty(r => r.ContentType, ctx.Response.ContentType)
                .SetProperty(r => r.Body, buffer.ToArray()), CancellationToken.None);

        buffer.Position = 0;
        await buffer.CopyToAsync(originalBody, ctx.RequestAborted);
    }

    private static async Task ReplayAsync(HttpContext ctx, IdempotencyRecord r, string requestHash)
    {
        if (r.RequestHash != requestHash)
        {
            await Problems.WriteAsync(ctx, 422, "idempotency_key_reuse", "This Idempotency-Key was used for a different request.");
            return;
        }
        if (r.StatusCode is null)
        {
            await Problems.WriteAsync(ctx, 409, "idempotency_in_progress", "A request with this Idempotency-Key is already being processed.");
            return;
        }
        ctx.Response.StatusCode = r.StatusCode.Value;
        if (r.ContentType is not null) ctx.Response.ContentType = r.ContentType;
        ctx.Response.Headers["Idempotent-Replay"] = "true";
        if (r.Body is { Length: > 0 }) await ctx.Response.Body.WriteAsync(r.Body, ctx.RequestAborted);
    }
}
