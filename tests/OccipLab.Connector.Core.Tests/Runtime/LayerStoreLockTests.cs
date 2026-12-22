using System.Security.Cryptography;
using OccipLab.Connector.Bundles;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

/// <summary>Two runtimes that download at the same time can share a layer: it is fetched once (bug #60).</summary>
public sealed class LayerStoreLockTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-lock-" + Guid.NewGuid().ToString("N"));
    private readonly RangeHttpHandler _handler = new();

    public void Dispose()
    {
        _handler.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task Two_roles_that_ask_for_the_same_layer_at_once_fetch_it_once_and_both_find_it()
    {
        var content = RandomNumberGenerator.GetBytes(50_000);
        _handler.Content = content;
        var layer = new BundleLayer("code", "code", Convert.ToHexStringLower(SHA256.HashData(content)), content.Length);
        var store = new LayerStore(new LayerDownloader(new HttpClient(_handler), new FakeClock { AutoAdvance = true }, 2, 10_000));

        Task Ensure() => store.EnsureAsync(_folder, layer, () => Task.FromResult("https://blob.example.com/layer?sig=one"), null, CancellationToken.None);
        await Task.WhenAll(Ensure(), Ensure(), Ensure());

        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_folder, layer.Sha256 + ".fcl")));
        Assert.Equal(5, _handler.Requests.Count); // five ranges of 10,000 bytes, once, not three times over
        Assert.Empty(Directory.GetFiles(_folder, "*.part*"));
    }
}
