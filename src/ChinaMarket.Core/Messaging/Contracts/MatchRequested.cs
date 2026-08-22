namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>Comando: gerar matches para um produto recém-coletado (consumer na fase 03).</summary>
/// <param name="SupplierProductId">Id do <c>supplier_product</c> a casar com anúncios.</param>
/// <param name="CorrelationId">Correlação ponta a ponta com a varredura de origem.</param>
public sealed record MatchRequested(long SupplierProductId, Guid CorrelationId);
