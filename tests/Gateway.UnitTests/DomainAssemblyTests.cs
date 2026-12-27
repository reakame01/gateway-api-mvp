using Gateway.Domain;

namespace Gateway.UnitTests;

public class DomainAssemblyTests
{
    [Fact]
    public void Domain_assembly_is_loadable_for_tdd()
    {
        Assert.Equal("Gateway.Domain", typeof(DomainAssembly).Assembly.GetName().Name);
    }
}
