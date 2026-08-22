using System.Text.Json;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Scraping.Core.Proxies;

/// <summary>
/// Importa a lista de proxies de <see cref="ProxyOptions.ImportFile"/> no start (upsert por
/// <c>(host, port)</c>). Credenciais são cifradas com <see cref="IDataProtector"/> (propósito
/// <c>proxy-credentials</c>) — nunca em claro. Sem arquivo configurado, é um no-op.
/// </summary>
public sealed class ProxyImporter(
    IDbContextFactory<AppDbContext> factory,
    IDataProtectionProvider dp,
    IOptions<ProxyOptions> opt,
    ILogger<ProxyImporter> log) : IHostedService
{
    /// <summary>Propósito do protector das senhas de proxy.</summary>
    public const string Purpose = "proxy-credentials";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var file = opt.Value.ImportFile;
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            if (log.IsEnabled(LogLevel.Information))
                log.LogInformation("ProxyImporter: sem arquivo de import ({File}); nada a fazer.", file ?? "<null>");
            return;
        }

        List<ProxyImportRow>? rows;
        try
        {
            await using var stream = File.OpenRead(file);
            rows = await JsonSerializer.DeserializeAsync<List<ProxyImportRow>>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            log.LogError(ex, "ProxyImporter: JSON inválido em {File}", file);
            return;
        }
        if (rows is null || rows.Count == 0)
            return;

        var protector = dp.CreateProtector(Purpose);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var imported = 0;
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.Host) || r.Port <= 0)
                continue;

            var existing = await db.Proxies.FirstOrDefaultAsync(p => p.Host == r.Host && p.Port == r.Port, cancellationToken);
            var type = Enum.TryParse<ProxyType>(r.Type, ignoreCase: true, out var t) ? t : ProxyType.Residential;
            var country = string.IsNullOrWhiteSpace(r.Country) ? "BR" : r.Country.ToUpperInvariant();
            var passwordEnc = string.IsNullOrEmpty(r.Pass) ? null : protector.Protect(r.Pass);

            if (existing is null)
            {
                db.Proxies.Add(new Proxy
                {
                    Host = r.Host, Port = r.Port, Type = type, Country = country,
                    Username = r.User, PasswordEncrypted = passwordEnc,
                });
                imported++;
            }
            else
            {
                existing.Type = type;
                existing.Country = country;
                existing.Username = r.User;
                existing.PasswordEncrypted = passwordEnc;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("ProxyImporter: {New} novos / {Total} no arquivo.", imported, rows.Count);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private sealed record ProxyImportRow(string Host, int Port, string? User, string? Pass, string? Type, string? Country);
}
