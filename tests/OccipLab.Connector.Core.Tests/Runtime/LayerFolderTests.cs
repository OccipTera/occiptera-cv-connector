using OccipLab.Connector.Runtime.Native;

namespace OccipLab.Connector.Core.Tests.Runtime;

public sealed class LayerFolderTests
{
    [Fact]
    public void A_layer_folder_is_named_by_twelve_characters_of_the_digest()
    {
        var digest = new string('a', 12) + new string('b', 52);

        var folder = LayerStore.FolderFor(Path.Combine("root", "layers"), digest);

        Assert.Equal(Path.Combine("root", "layers", "aaaaaaaaaaaa"), folder);
    }

    [Fact]
    public void The_longest_path_of_the_pytorch_layer_fits_under_the_windows_limit_with_the_default_data_folder()
    {
        // 198 characters is the longest relative path in the real tracking base layer (measured on the first build).
        const int longestInsideLayer = 198;
        var root = @"C:\ProgramData\OccipLabConnector\layers";
        var folder = LayerStore.FolderFor(root, new string('f', 64));

        Assert.True(folder.Length + 1 + longestInsideLayer < 260, "a layer's longest path must stay under the 260-character Windows limit");
    }
}
