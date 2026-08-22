using Npgsql;

namespace ChinaMarket.UnitTests.Web;

/// <summary>
/// Bancos dedicados por classe de teste dentro do container da <c>PostgresCollection</c> —
/// evita que asserções de contagem (ex.: seed do admin) sofram interferência dos testes de dados
/// que compartilham o banco padrão do fixture.
/// </summary>
internal static class TestDatabases
{
    /// <summary>Cria o banco <paramref name="dbName"/> (se ainda não existir) e devolve a connection string dele.</summary>
    public static async Task<string> EnsureAsync(string adminConnectionString, string dbName)
    {
        // Pooling=false gera uma connection string PRÓPRIA para esta conexão administrativa: nunca abrir
        // NpgsqlConnection com a mesma string usada pelos DbContexts do fixture — a primeira abertura
        // congela o data source global do Npgsql para aquela string e, se ocorrer antes de UseVector()
        // registrar o tipo 'vector' (Pgvector 0.2.x usa o GlobalTypeMapper), a escrita de embeddings
        // passa a falhar com "Writing values of 'Pgvector.Vector' is not supported".
        var adminCs = new NpgsqlConnectionStringBuilder(adminConnectionString) { Pooling = false }.ConnectionString;
        await using var conn = new NpgsqlConnection(adminCs);
        await conn.OpenAsync();
        await using (var check = new NpgsqlCommand($"SELECT 1 FROM pg_database WHERE datname = '{dbName}'", conn))
        {
            if (await check.ExecuteScalarAsync() is null)
            {
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\"", conn);
                await create.ExecuteNonQueryAsync();
            }
        }

        return new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = dbName }.ConnectionString;
    }
}
