using OccipLab.Connector.Cli;

namespace OccipLab.Connector.Core.Tests.Cli;

public sealed class PairDevFlagTests
{
    [Fact]
    public void A_local_http_address_is_refused_for_pairing_unless_dev_is_given()
    {
        Assert.Throws<UsageException>(() => ApiUrlPolicy.ResolvePairUrl("http://127.0.0.1:8000", dev: false));
        Assert.Equal("http://127.0.0.1:8000", ApiUrlPolicy.ResolvePairUrl("http://127.0.0.1:8000", dev: true));
    }

    [Fact]
    public void An_https_address_is_fine_either_way()
    {
        Assert.Equal("https://api.example.com", ApiUrlPolicy.ResolvePairUrl("https://api.example.com", dev: false));
    }
}
