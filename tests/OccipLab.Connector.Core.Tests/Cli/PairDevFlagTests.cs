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
    public void The_built_in_address_is_fine_and_another_one_needs_dev()
    {
        Assert.Equal("https://api.example.com", ApiUrlPolicy.ResolvePairUrl("https://api.example.com", dev: false, "https://api.example.com/"));
        Assert.Equal("https://api.example.com", ApiUrlPolicy.ResolvePairUrl(null, dev: false, "https://api.example.com"));
        Assert.Throws<UsageException>(() => ApiUrlPolicy.ResolvePairUrl("https://other.example.com", dev: false, "https://api.example.com"));
        Assert.Equal("https://other.example.com", ApiUrlPolicy.ResolvePairUrl("https://other.example.com", dev: true, "https://api.example.com"));
    }
}
