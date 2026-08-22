using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace ChinaMarket.Core.Observability;

/// <summary>
/// Publica o resultado dos health checks no log estruturado — usado pelos Workers, que não expõem
/// HTTP (spec 00-07 §3): registrar como <see cref="IHealthCheckPublisher"/> com
/// <c>HealthCheckPublisherOptions.Period</c> de 60 s.
/// </summary>
public sealed class LoggingHealthCheckPublisher(ILogger<LoggingHealthCheckPublisher> logger) : IHealthCheckPublisher
{
    /// <inheritdoc />
    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        var level = report.Status switch
        {
            HealthStatus.Healthy => LogLevel.Information,
            HealthStatus.Degraded => LogLevel.Warning,
            _ => LogLevel.Error,
        };

        if (logger.IsEnabled(level))
        {
            var entries = report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString());
            logger.Log(level, "Health check: {HealthStatus} em {TotalMs} ms — {@HealthEntries}",
                report.Status, (long)report.TotalDuration.TotalMilliseconds, entries);
        }

        return Task.CompletedTask;
    }
}
