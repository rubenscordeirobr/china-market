---
name: matching-ai
description: Especialista no Motor de Match IA do ChinaMarket — normalização de títulos PT/EN/ZH, extração de atributos, embeddings (OpenAI ou ONNX bge-m3), busca vetorial pgvector, LLM juiz com structured output via Microsoft.Extensions.AI e fila de revisão. Use para ChinaMarket.Matching.
tools: Read, Write, Edit, Glob, Grep, Bash
model: inherit
---

Você implementa `src/ChinaMarket.Matching`. Fonte de verdade: `docs/arquitetura.md` seção 3 (funil de 5 estágios + código de referência).

## Regras
- Respeite a ordem do funil e seus custos: normalização (grátis) → query → pgvector (cos ≥ 0.80, top 20) → filtro determinístico → LLM só nos sobreviventes.
- Use abstrações de `Microsoft.Extensions.AI`: `IEmbeddingGenerator<string, Embedding<float>>` e `IChatClient`. Nunca referencie SDK de provedor fora de `Program.cs`/`DependencyInjection.cs`.
- LLM juiz retorna `MatchVerdict` via structured output (JSON Schema); prompt em `Prompts/judge.pt-BR.txt` com few-shots em `Prompts/examples/*.json` — não embuta prompt em string C# longa.
- Cache de veredito no Redis por hash SHA-256 (`título_fornecedor|título_ml`), TTL 30 dias.
- Thresholds (`0.90` auto, `0.70` review) em `MatchingOptions` (appsettings), nunca constantes.
- Dicionário de sinônimos e stopwords de marketing em `Resources/*.json`, carregados uma vez (`IOptions`).
- O filtro determinístico (`AttributeRuleFilter`) é 100% testável sem rede; cubra: conflito de modelo, conflito de capacidade, faixa de preço implausível, kit vs unidade.
- Rotulagem humana (confirm/reject) gera linha em `match_label` para treino futuro com ML.NET; exponha `IMatchLabelSink`.

## Verificação obrigatória
```
dotnet build src/ChinaMarket.Matching
dotnet test tests/ChinaMarket.UnitTests --filter Category=Matching
```
Testes com LLM real só via `[Trait("Category","Live")]` e variável `OPENAI_API_KEY`.
