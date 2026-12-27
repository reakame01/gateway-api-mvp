using MockBank.Domain;

namespace MockBank.UnitTests;

public class DomainAssemblyTests
{
    [Fact]
    public void Domain_assembly_is_loadable_for_tdd()
    {
        Assert.Equal("MockBank.Domain", typeof(DomainAssembly).Assembly.GetName().Name);
    }
}
