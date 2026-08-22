using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>Serializa o <see cref="HealthReport"/> em JSON para <c>/health</c> e <c>/health/ready</c> (spec 00-07).</summary>
public static class HealthResponseWriter
{
    /// <summary>Escreve <c>{ status, totalMs, checks: [{ name, status, ms, error }] }</c>.</summary>
    public static Task WriteJson(HttpContext ctx, HealthReport report)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            totalMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new { name = e.Key, status = e.Value.Status.ToString(), ms = e.Value.Duration.TotalMilliseconds, error = e.Value.Exception?.Message }),
        };
        return ctx.Response.WriteAsJsonAsync(payload);
    }
}
