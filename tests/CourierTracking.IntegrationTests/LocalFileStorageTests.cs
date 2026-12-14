using CourierTracking.Infrastructure.FileStorage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CourierTracking.IntegrationTests;

/// <summary>Private file storage: keys cannot escape the root and the root cannot be publicly served. No database needed.</summary>
public sealed class LocalFileStorageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "courier-storage-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private LocalFileStorage Storage(string? configured = null) =>
        new(Options.Create(new FileStorageOptions { RootPath = configured ?? root }), new Env(root));

    [Fact]
    public async Task Saves_reads_and_deletes_inside_the_root()
    {
        var storage = Storage();
        await storage.SaveAsync("pod/2026/12/abc/def.png", new byte[] { 1, 2, 3 }, ct);
        Assert.True(File.Exists(Path.Combine(root, "pod", "2026", "12", "abc", "def.png")));
        await using (var stream = await storage.OpenReadAsync("pod/2026/12/abc/def.png", ct))
            Assert.Equal(3, stream!.Length);
        await storage.DeleteAsync("pod/2026/12/abc/def.png", ct);
        Assert.Null(await storage.OpenReadAsync("pod/2026/12/abc/def.png", ct));
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("pod/../../outside.png")]
    [InlineData("/etc/passwd")]
    [InlineData("pod\\x.png")]
    [InlineData("pod/x.svg")]
    [InlineData("pod/x.png.exe")]
    [InlineData("POD/X.PNG")]
    [InlineData("x.png")]
    public async Task Unsafe_keys_are_rejected(string key)
    {
        var storage = Storage();
        await Assert.ThrowsAsync<ArgumentException>(() => storage.SaveAsync(key, new byte[] { 1 }, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.OpenReadAsync(key, ct));
    }

    [Fact]
    public void A_root_inside_wwwroot_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => LocalFileStorage.ResolveRoot("wwwroot/uploads", root));
        Assert.Throws<InvalidOperationException>(() => LocalFileStorage.ResolveRoot(Path.Combine(root, "WWWROOT", "pod"), root));
        Assert.Equal(Path.Combine(root, "App_Data", "private-files"), LocalFileStorage.ResolveRoot("App_Data/private-files", root));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class Env(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
