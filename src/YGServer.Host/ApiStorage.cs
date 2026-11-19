namespace YGServer.Host;

public static partial class Api
{
    public sealed record MkdirBody(string? Path);
    public sealed record SwitchDataDirBody(string? DataDir, bool CopyCurrent = true, bool RestartNow = true);

    static void MapStorage(RouteGroupBuilder g)
    {
        var a = g.MapGroup("/admin/storage");
        a.AddEndpointFilter(async (ctx, next) =>
        {
            var c = ctx.HttpContext;
            if (c.Items["u"] is not UserAccount u) return Err(401, "unauthorized", "未登录或会话已失效");
            if (!u.IsAdmin) return Err(403, "forbidden", "需要管理员权限");
            return await next(ctx);
        });

        a.MapGet("", (HttpContext c) => Results.Ok(c.Svc<StorageAdminService>().GetOverview()));

        a.MapGet("/browse", (HttpContext c, string? path) =>
            Results.Ok(c.Svc<StorageAdminService>().Browse(path)));

        a.MapPost("/mkdir", (HttpContext c, MkdirBody b) =>
        {
            var res = c.Svc<StorageAdminService>().CreateDirectory(b.Path);
            c.Svc<SystemStore>().AdminAudit(U(c).Login, "storage.mkdir", b.Path ?? "");
            return Results.Ok(res);
        });

        a.MapPost("/data-dir", async (HttpContext c, SwitchDataDirBody b) =>
            Results.Ok(await c.Svc<StorageAdminService>().SwitchDataDirectoryAsync(
                b.DataDir, b.CopyCurrent, b.RestartNow, U(c).Login, c.RequestAborted)));
    }
}
