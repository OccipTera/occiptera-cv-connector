using OccipLab.Connector.Service;

namespace OccipLab.Connector.Setup.Tests;

/// <summary>The setup program keeps its own copy of the service name; this keeps the copy in step.</summary>
public sealed class ServiceNameCopyTests
{
    [Fact]
    public void The_setup_programs_copy_equals_the_services_name()
    {
        Assert.Equal(ScCommands.ServiceName, SetupLaunches.ServiceName);
        Assert.Equal("OccipLabConnector", SetupLaunches.ServiceName);
    }
}
