using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

public sealed class SafeLaunchTests
{
    [Theory]
    [InlineData("https://app.example.com/machines", true)]
    [InlineData("http://app.example.com", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("calc.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_https_addresses_are_opened(string? text, bool expected) =>
        Assert.Equal(expected, SafeLaunch.IsHttpsAddress(text));

    [Fact]
    public void A_local_existing_folder_is_allowed_and_a_file_or_network_path_is_not()
    {
        var folder = Path.Combine(Path.GetTempPath(), "fc-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "a.exe");
        File.WriteAllText(file, "x");
        try
        {
            Assert.True(SafeLaunch.IsLocalFolder(folder));
            Assert.False(SafeLaunch.IsLocalFolder(file));
            Assert.False(SafeLaunch.IsLocalFolder(@"\server\share\logs"));
            Assert.False(SafeLaunch.IsLocalFolder("logs"));
            Assert.False(SafeLaunch.IsLocalFolder(null));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
