namespace ChinaMarket.Core.Messaging;

/// <summary>Opções de conexão com o RabbitMQ (seção <c>RabbitMq</c>; credenciais via user-secrets/env, nunca em appsettings).</summary>
public sealed class RabbitMqOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "RabbitMq";

    /// <summary>Host do broker.</summary>
    public string Host { get; init; } = "localhost";

    /// <summary>Porta AMQP.</summary>
    public ushort Port { get; init; } = 5672;

    /// <summary>Virtual host.</summary>
    public string VirtualHost { get; init; } = "/";

    /// <summary>Usuário (via user-secrets/env).</summary>
    public string Username { get; init; } = "guest";

    /// <summary>Senha (via user-secrets/env).</summary>
    public string Password { get; init; } = "guest";
}
