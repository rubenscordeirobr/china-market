using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Categoria monitorada com keywords de busca (Grupos 1 e 2). Tabela <c>category</c>.</summary>
public sealed class Category
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
    public CategoryGroup Group { get; set; }

    /// <summary>Keywords de busca (pt/en/zh), persistidas como <c>jsonb</c>.</summary>
    public string[] Keywords { get; set; } = [];
}
