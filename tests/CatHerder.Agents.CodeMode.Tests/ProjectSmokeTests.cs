using System.Reflection;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class ProjectSmokeTests
{
    [Fact]
    public void LibraryAssemblyCanBeLoaded()
    {
        var assembly = Assembly.Load("CatHerder.Agents.CodeMode");

        Assert.Equal("CatHerder.Agents.CodeMode", assembly.GetName().Name);
    }
}
