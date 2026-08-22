namespace ChinaMarket.Core.Enums;

/// <summary>Status de um pedido de resolução humana de CAPTCHA (<c>captcha_request</c>). Persistido como texto.</summary>
public enum CaptchaStatus
{
    /// <summary>Aguardando um humano resolver (worker em polling até o timeout).</summary>
    Pending,

    /// <summary>Desafio resolvido — a página voltou ao normal dentro do prazo.</summary>
    Solved,

    /// <summary>Ninguém resolveu dentro do timeout; o run seguiu como bloqueado.</summary>
    Expired,
}
