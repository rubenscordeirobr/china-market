namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Acesso padronizado às fixtures copiadas ao output (<c>Fixtures/**</c> com
/// <c>CopyToOutputDirectory=PreserveNewest</c>) e descoberta da raiz do projeto de testes no
/// código-fonte (meta-testes que varrem <c>*.cs</c> e o manifesto).
/// </summary>
public static class FixtureLoader
{
    /// <summary>Raiz das fixtures no diretório de output do build.</summary>
    public static string Root => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    /// <summary>Conteúdo de <c>Fixtures/{site}/{name}.html</c>.</summary>
    public static string Html(string site, string name) => Text(site, name + ".html");

    /// <summary>Conteúdo de <c>Fixtures/{site}/{name}.json</c>.</summary>
    public static string Json(string site, string name) => Text(site, name + ".json");

    /// <summary>Conteúdo de <c>Fixtures/{site}/{file}</c> (nome com extensão).</summary>
    public static string Text(string site, string file) => File.ReadAllText(Path.Combine(Root, site, file));

    /// <summary>Caminho absoluto de um HAR: <c>Fixtures/{site}/har/{name}.har</c>.</summary>
    public static string HarPath(string site, string name) => Path.Combine(Root, site, "har", name + ".har");

    /// <summary>Fixtures de um site por prefixo/extensão, para <c>[MemberData]</c>.</summary>
    public static IEnumerable<object[]> AllOf(string site, string prefix, string ext) =>
        Directory.EnumerateFiles(Path.Combine(Root, site), $"{prefix}*{ext}")
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => new object[] { Path.GetFileNameWithoutExtension(f) });

    /// <summary>Todos os arquivos de fixture (relativos à raiz, separador <c>/</c>), sem o manifesto.</summary>
    public static IReadOnlyList<string> AllFixtureFiles() =>
        Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Where(f => f != "fixtures.manifest.json")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

    private const string ProjectName = "ChinaMarket.ScraperTests";

    /// <summary>
    /// Diretório do projeto <c>ChinaMarket.ScraperTests</c> no código-fonte. Meta-testes usam para varrer
    /// os <c>*.cs</c>; no CI o checkout está presente.
    /// </summary>
    /// <remarks>
    /// O output não fica sob o projeto (<c>UseArtifactsOutput</c> manda tudo para
    /// <c>build/bin/{projeto}/{configuração}/</c>), então subir do binário atrás do csproj não acha nada.
    /// Ancora na raiz do repositório e desce até <c>tests/{projeto}</c>.
    /// </remarks>
    public static string SourceProjectRoot()
    {
        var projectRoot = Path.Combine(RepoRoot(), "tests", ProjectName);
        if (!File.Exists(Path.Combine(projectRoot, ProjectName + ".csproj")))
            throw new DirectoryNotFoundException($"{ProjectName}.csproj não encontrado em {projectRoot}");

        return projectRoot;
    }

    /// <summary>Raiz do repositório (diretório que contém <c>ChinaMarket.slnx</c>), subindo a partir do output.</summary>
    public static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ChinaMarket.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            "ChinaMarket.slnx não encontrado acima de " + AppContext.BaseDirectory);
    }
}
