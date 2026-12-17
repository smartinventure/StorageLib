using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

/// <summary>
/// Deleting, overwriting and renaming act on a symbolic link itself, never on what it points to, and a recursive
/// delete does not descend through a link.
/// </summary>
[TestClass]
public class LocalStorageLinkTests
{
    private static readonly byte[] Secret = [7, 7, 7];

    private string _rootFolder = string.Empty;
    private string _baseFolder = string.Empty;
    private string _outsideFolder = string.Empty;
    private string _outsideFile = string.Empty;

    [TestInitialize]
    public void CreateFolders()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Creating symbolic links needs extra rights on Windows.");
        }

        _rootFolder = Path.Combine(Path.GetTempPath(), $"storagelib-links-{Guid.NewGuid():N}");
        _baseFolder = Path.Combine(_rootFolder, "base");
        _outsideFolder = Path.Combine(_rootFolder, "outside");
        _outsideFile = Path.Combine(_outsideFolder, "secret.txt");
        Directory.CreateDirectory(_baseFolder);
        Directory.CreateDirectory(_outsideFolder);
        File.WriteAllBytes(_outsideFile, Secret);
    }

    [TestCleanup]
    public void DeleteFolders()
    {
        if (Directory.Exists(_rootFolder))
        {
            Directory.Delete(_rootFolder, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeleteAsync_PathIsLinkToFile_RemovesTheLinkAndKeepsTheTarget()
    {
        File.CreateSymbolicLink(InBase("link"), _outsideFile);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.DeleteAsync("/link");

        Assert.IsFalse(Exists(InBase("link")));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task DeleteAsync_PathIsDanglingLink_RemovesTheLink()
    {
        File.CreateSymbolicLink(InBase("dangling"), Path.Combine(_outsideFolder, "missing.txt"));
        using LocalStorage storage = await CreateStorageAsync();

        await storage.DeleteAsync("/dangling");

        Assert.IsFalse(Exists(InBase("dangling")));
    }

    [TestMethod]
    public async Task DeleteAsync_PathIsLinkToDirectory_KeepsTheTarget()
    {
        Directory.CreateSymbolicLink(InBase("dirlink"), _outsideFolder);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.DeleteAsync("/dirlink");

        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_DirectoryHoldsLinks_RemovesTheLinksAndKeepsTheirTargets()
    {
        Directory.CreateDirectory(InBase("dir"));
        File.WriteAllBytes(InBase("dir/own.txt"), [1]);
        Directory.CreateSymbolicLink(InBase("dir/to-folder"), _outsideFolder);
        File.CreateSymbolicLink(InBase("dir/to-file"), _outsideFile);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.DeleteDirectoryAsync("/dir");

        Assert.IsFalse(Exists(InBase("dir")));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task DeleteDirectoryAsync_PathIsLinkToDirectory_RemovesOnlyTheLink()
    {
        Directory.CreateSymbolicLink(InBase("dirlink"), _outsideFolder);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.DeleteDirectoryAsync("/dirlink");

        Assert.IsFalse(Exists(InBase("dirlink")));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteDestinationIsLink_ReplacesTheLinkNotItsTarget()
    {
        File.WriteAllBytes(InBase("new.txt"), [1, 2]);
        File.CreateSymbolicLink(InBase("current"), _outsideFile);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.MoveAsync("/new.txt", "/current", overwrite: true);

        Assert.IsNull(new FileInfo(InBase("current")).LinkTarget);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, File.ReadAllBytes(InBase("current")));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_OverwriteDestinationIsLinkToDirectory_ReplacesTheLinkNotItsTarget()
    {
        Directory.CreateDirectory(InBase("newdir"));
        File.WriteAllBytes(InBase("newdir/a.txt"), [1]);
        Directory.CreateSymbolicLink(InBase("current"), _outsideFolder);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.MoveAsync("/newdir", "/current", overwrite: true);

        Assert.IsNull(new DirectoryInfo(InBase("current")).LinkTarget);
        CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(InBase("current/a.txt")));
        AssertOutsideUntouched();
    }

    [TestMethod]
    public async Task MoveAsync_SourceIsLink_MovesTheLinkItself()
    {
        File.CreateSymbolicLink(InBase("link"), _outsideFile);
        using LocalStorage storage = await CreateStorageAsync();

        await storage.MoveAsync("/link", "/moved", overwrite: false);

        Assert.IsFalse(Exists(InBase("link")));
        Assert.AreEqual(_outsideFile, new FileInfo(InBase("moved")).LinkTarget);
        AssertOutsideUntouched();
    }

    private async Task<LocalStorage> CreateStorageAsync()
    {
        var storage = new LocalStorage();
        await storage.InitializeAsync(string.Empty, _baseFolder);
        return storage;
    }

    private string InBase(string relativePath) => Path.Combine(_baseFolder, relativePath);

    /// <summary>Whether there is an entry at <paramref name="path"/> itself, a dangling link included.</summary>
    private static bool Exists(string path) => new FileInfo(path).Exists || new DirectoryInfo(path).Exists ||
        new FileInfo(path).LinkTarget is not null;

    private void AssertOutsideUntouched()
    {
        Assert.IsTrue(File.Exists(_outsideFile), "The link's target was removed or moved.");
        CollectionAssert.AreEqual(Secret, File.ReadAllBytes(_outsideFile));
    }
}
