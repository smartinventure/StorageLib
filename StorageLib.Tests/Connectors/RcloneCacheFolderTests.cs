using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

[TestClass]
public class RcloneCacheFolderTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"rclone-cache-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    [TestMethod]
    public void CountPendingUploads_NoFolderYet_IsZero() =>
        Assert.AreEqual(0, RcloneCacheFolder.CountPendingUploads(_folder));

    [TestMethod]
    public void CountPendingUploads_SavedAndReadFiles_CountsOnlyTheSavedOnes()
    {
        Add("saved.txt", """{"Size":3,"Dirty":true}""");
        Add("read.txt", """{"Size":3,"Dirty":false}""");
        Add("damaged.txt", "{");

        Assert.AreEqual(2, RcloneCacheFolder.CountPendingUploads(_folder), "A damaged description has to count as saved.");
    }

    [TestMethod]
    public void Clear_SavedAndReadFiles_KeepsWhatWasNotUploaded()
    {
        string saved = Add("docs/saved.txt", """{"Size":3,"Dirty":true}""");
        string read = Add("docs/read.txt", """{"Size":3,"Dirty":false}""");
        string undescribed = Add("docs/undescribed.txt", null);

        var (removed, kept) = RcloneCacheFolder.Clear(_folder);

        Assert.AreEqual((1, 2), (removed, kept));
        Assert.IsTrue(File.Exists(saved));
        Assert.IsTrue(File.Exists(undescribed));
        Assert.IsFalse(File.Exists(read));
        Assert.AreEqual(1, RcloneCacheFolder.CountPendingUploads(_folder));
    }

    private string Add(string path, string? description)
    {
        string content = Path.Combine(_folder, "vfs", "remote", path);
        Directory.CreateDirectory(Path.GetDirectoryName(content)!);
        File.WriteAllText(content, "abc");
        if (description is not null)
        {
            string descriptionPath = Path.Combine(_folder, "vfsMeta", "remote", path);
            Directory.CreateDirectory(Path.GetDirectoryName(descriptionPath)!);
            File.WriteAllText(descriptionPath, description);
        }

        return content;
    }
}
