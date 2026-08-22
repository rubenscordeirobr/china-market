using ChinaMarket.Core.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>
/// Conexão RabbitMQ dedicada ao health check, criada sob demanda e reutilizada entre sondagens.
/// A factory passada a <c>AddRabbitMQ</c> é invocada a cada requisição de <c>/health</c>
/// (comportamento documentado do AspNetCore.HealthChecks.Rabbitmq 9.x); sem este cache, cada sondagem
/// (docker healthcheck a cada 15 s) abriria uma conexão AMQP nova que nunca é fechada.
/// </summary>
public sealed class RabbitMqHealthConnection(IOptions<RabbitMqOptions> options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;

    /// <summary>Retorna a conexão aberta, criando (ou recriando, se caiu) quando necessário.</summary>
    public async Task<IConnection> GetOrCreateAsync(CancellationToken ct = default)
    {
        var existing = _connection;
        if (existing is { IsOpen: true })
            return existing;

        await _gate.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true })
                return _connection;

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }

            var o = options.Value;
            var factory = new ConnectionFactory
            {
                HostName = o.Host,
                Port = o.Port,
                VirtualHost = o.VirtualHost,
                UserName = o.Username,
                Password = o.Password,
                ClientProvidedName = "chinamarket-web-health",
            };
            _connection = await factory.CreateConnectionAsync(ct);
            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
            await _connection.DisposeAsync();
        _gate.Dispose();
    }
}
