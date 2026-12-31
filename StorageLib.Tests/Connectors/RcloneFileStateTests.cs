using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;

namespace StorageLib.Tests.Connectors;

[TestClass]
public class RcloneFileStateTests
{
    private static readonly DateTime Date = new(2026, 12, 31, 10, 20, 30, DateTimeKind.Utc);

    private static FileObject Remembered(long size, DateTime date) => new("/a", null) { Size = size, LastModified = date };

    [TestMethod]
    public void Matches_SameSizeAndSecond_ReturnsTrue()
    {
        var state = new RcloneFileState(10, new DateTimeOffset(Date.AddMilliseconds(987)));

        Assert.IsTrue(state.Matches(Remembered(10, Date.ToLocalTime())));
    }

    [TestMethod]
    public void Matches_OtherSizeOrDate_ReturnsFalse()
    {
        var state = new RcloneFileState(10, new DateTimeOffset(Date));

        Assert.IsFalse(state.Matches(Remembered(11, Date)));
        Assert.IsFalse(state.Matches(Remembered(10, Date.AddSeconds(1))));
    }

    [TestMethod]
    public void Matches_OnlyOneSideKnowsTheFile_ReturnsFalse()
    {
        Assert.IsFalse(new RcloneFileState(0, null).Matches(null));
        Assert.IsFalse(RcloneFileState.None.Matches(Remembered(0, Date)));
    }

    [TestMethod]
    public void Matches_NoFileOnBothSides_ReturnsTrue()
    {
        Assert.IsTrue(RcloneFileState.None.Matches(null));
        Assert.IsTrue(RcloneFileState.None.Matches(new FileObject("/a", null) { IsDirectory = true }));
    }

    [TestMethod]
    public void Matches_RemoteWithoutDateOrSize_ComparesWhatThereIs()
    {
        Assert.IsTrue(new RcloneFileState(10, null).Matches(Remembered(10, Date)));
        Assert.IsTrue(new RcloneFileState(-1, new DateTimeOffset(Date)).Matches(Remembered(0, Date)));
    }

    [TestMethod]
    public void ParseFileState_File_ReturnsSizeAndDate()
    {
        RcloneFileState? state = RcloneRemoteControl.ParseFileState(
            """{"item":{"Path":"a","Name":"a","Size":5000000000,"ModTime":"2026-12-31T11:20:30.123456789+01:00","IsDir":false}}""");

        Assert.AreEqual(5_000_000_000, state!.Size);
        Assert.AreEqual(new DateTimeOffset(Date).ToUnixTimeSeconds(), state.Modified!.Value.ToUnixTimeSeconds());
    }

    [TestMethod]
    public void ParseFileState_NoSuchFile_ReturnsNone() =>
        Assert.AreSame(RcloneFileState.None, RcloneRemoteControl.ParseFileState("""{"item":null}"""));

    [TestMethod]
    public void ParseFileState_Folder_ReturnsNone() => Assert.AreSame(
        RcloneFileState.None,
        RcloneRemoteControl.ParseFileState("""{"item":{"Path":"a","Size":-1,"ModTime":"2026-12-31T10:20:30Z","IsDir":true}}"""));

    [TestMethod]
    [DataRow("""{"result":{"folder":"OK"}}""", true)]
    [DataRow("""{"result":{"":"OK"}}""", true)]
    [DataRow("""{"result":{"folder":"file does not exist"}}""", false)]
    [DataRow("{}", false)]
    [DataRow("no json", false)]
    public void IsRefreshed_AnswerOfRclone_TellsWhetherTheFolderWasRead(string payload, bool expected) =>
        Assert.AreEqual(expected, RcloneRemoteControl.IsRefreshed(payload));

    [TestMethod]
    [DataRow("{}")]
    [DataRow("[]")]
    [DataRow("no json")]
    [DataRow("""{"item":{"Path":"a"}}""")]
    public void ParseFileState_SomethingElse_IsNoAnswer(string payload) =>
        Assert.IsNull(RcloneRemoteControl.ParseFileState(payload));

    [TestMethod]
    public void PathAndFoldersAbove_NestedFile_NamesEveryFolder() =>
        CollectionAssert.AreEqual(new[] { "a/b/c.txt", "a/b", "a" }, RcloneStorage.PathAndFoldersAbove("a/b/c.txt").ToArray());
}
