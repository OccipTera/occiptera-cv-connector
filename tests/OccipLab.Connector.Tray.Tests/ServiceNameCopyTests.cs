using OccipLab.Connector.Service;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>The tray keeps its own copy of the service name (it never loads the service's code to find it); this keeps the copy in step.</summary>
public sealed class ServiceNameCopyTests
{
    [Fact]
    public void The_trays_copy_equals_the_services_name()
    {
        Assert.Equal(ScCommands.ServiceName, SafeLaunch.ServiceName);
        Assert.Equal("OccipLabConnector", SafeLaunch.ServiceName);
    }
}
