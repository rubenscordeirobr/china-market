using System.Reflection;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.UnitTests.Architecture;

public sealed class ProjectGraphTests
{
    [Fact]
    public void Core_nao_deve_referenciar_Web_nem_Workers()
    {
        var core = typeof(ChinaMarket.Core.AssemblyMarker).Assembly;
        core.GetReferencedAssemblies().Select(a => a.Name)
            .Should().NotContain(n => n!.StartsWith("ChinaMarket.Web") || n.StartsWith("ChinaMarket.Worker"));
    }
}
