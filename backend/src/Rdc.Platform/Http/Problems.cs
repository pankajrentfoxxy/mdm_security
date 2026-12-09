using Microsoft.AspNetCore.Http;

namespace Rdc.Platform.Http;

/// <summary>
/// RFC 9457 Problem Details with a stable machine-readable "code" (catalogue: docs/api/problem-codes.md).
/// </summary>
public static class Problems
{
    public static IResult Of(int status, string code, string? detail = null) =>
        Results.Problem(statusCode: status, title: code, detail: detail, type: $"https://rdc.rentfoxxy.internal/problems/{code}",
            extensions: new Dictionary<string, object?> { ["code"] = code });

    public static Task WriteAsync(HttpContext ctx, int status, string code, string? detail = null) =>
        Of(status, code, detail).ExecuteAsync(ctx);
}
