using Microsoft.VisualStudio.TestTools.UnitTesting;
using StorageLib.Abstractions;
using StorageLib.Connectors;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace StorageLib.Tests.Connectors
{
    /// <summary>
    /// A MemoryStorage handle refers to the file it opened, not to the path it was opened with (POSIX, as LocalStorage on Linux).
    /// </summary>
    [TestClass]
    public class MemoryStorageHandleIdentityTests
    {
        private MemoryStorage _storage = null!;

        [TestInitialize]
        public void Setup()
        {
            _storage = new MemoryStorage();
            _storage.InitializeAsync("", "/").Wait();
        }

        [TestCleanup]
        public void Cleanup() => _storage.Dispose();

        private async Task<IntPtr> OpenWritableAsync(string path) =>
            await _storage.OpenAsync(path, OpenFlags.Create | OpenFlags.ReadWrite);

        private async Task WriteAsync(string path, IntPtr handle, long offset, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            IntPtr buffer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                await _storage.WriteAsync(path, handle, offset, bytes.Length, buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private async Task<string> ReadViaHandleAsync(string path, IntPtr handle)
        {
            const int Capacity = 256;
            IntPtr buffer = Marshal.AllocHGlobal(Capacity);
            try
            {
                int count = await _storage.ReadAsync(path, handle, 0, Capacity, buffer);
                byte[] bytes = new byte[count];
                Marshal.Copy(buffer, bytes, 0, count);
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private async Task<string> ReadFileTextAsync(string path) =>
            Encoding.UTF8.GetString(await _storage.ReadFileAsync(path));

        private async Task CreateFileAsync(string path, string text)
        {
            IntPtr handle = await OpenWritableAsync(path);
            await WriteAsync(path, handle, 0, text);
            await _storage.CloseAsync(path, handle);
        }

        [TestMethod]
        public async Task DeleteThenRecreate_OldHandleWriteAndClose_LeaveNewFileAlone()
        {
            await CreateFileAsync("/a.txt", "old");
            IntPtr oldHandle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await _storage.DeleteAsync("/a.txt");
            await CreateFileAsync("/a.txt", "new");

            await WriteAsync("/a.txt", oldHandle, 0, "XXX");
            await _storage.TruncateAsync("/a.txt", oldHandle, 1);
            await _storage.FlushAsync("/a.txt", oldHandle);
            await _storage.CloseAsync("/a.txt", oldHandle);

            Assert.AreEqual("new", await ReadFileTextAsync("/a.txt"));
        }

        [TestMethod]
        public async Task Deleted_HandleKeepsWorkingOnItsOwnContent_AndDoesNotRecreateThePath()
        {
            await CreateFileAsync("/a.txt", "old-content");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await _storage.DeleteAsync("/a.txt");

            Assert.AreEqual("old-content", await ReadViaHandleAsync("/a.txt", handle));
            await WriteAsync("/a.txt", handle, 0, "OLD");
            Assert.AreEqual("OLD-content", await ReadViaHandleAsync("/a.txt", handle));
            await _storage.CloseAsync("/a.txt", handle);

            Assert.IsFalse(await _storage.FileExistsAsync("/a.txt"));
        }

        [TestMethod]
        public async Task MovedFile_LaterWritesThroughTheHandleLandInTheMovedFile()
        {
            await CreateFileAsync("/a.txt", "aaa");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await _storage.MoveAsync("/a.txt", "/b.txt", false);

            await WriteAsync("/a.txt", handle, 3, "bbb");
            Assert.AreEqual("aaabbb", await ReadFileTextAsync("/b.txt"));
            await _storage.CloseAsync("/a.txt", handle);

            Assert.AreEqual("aaabbb", await ReadFileTextAsync("/b.txt"));
            Assert.IsFalse(await _storage.FileExistsAsync("/a.txt"));
        }

        [TestMethod]
        public async Task MovedFile_NewFileAtOldPathIsNotTouchedByTheHandle()
        {
            await CreateFileAsync("/a.txt", "aaa");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await _storage.MoveAsync("/a.txt", "/b.txt", false);
            await CreateFileAsync("/a.txt", "fresh");

            await WriteAsync("/a.txt", handle, 0, "ZZZ");
            await _storage.CloseAsync("/a.txt", handle);

            Assert.AreEqual("fresh", await ReadFileTextAsync("/a.txt"));
            Assert.AreEqual("ZZZ", await ReadFileTextAsync("/b.txt"));
        }

        [TestMethod]
        public async Task ReplacedByMove_OldHandleDoesNotChangeTheReplacement()
        {
            await CreateFileAsync("/target.txt", "victim");
            await CreateFileAsync("/source.txt", "winner");
            IntPtr victimHandle = await _storage.OpenAsync("/target.txt", OpenFlags.ReadWrite);
            await _storage.MoveAsync("/source.txt", "/target.txt", true);

            await WriteAsync("/target.txt", victimHandle, 0, "STALE!");
            await _storage.TruncateAsync("/target.txt", victimHandle, 2);
            await _storage.CloseAsync("/target.txt", victimHandle);

            Assert.AreEqual("winner", await ReadFileTextAsync("/target.txt"));
            Assert.IsFalse(await _storage.FileExistsAsync("/source.txt"));
        }

        [TestMethod]
        public async Task CloseAllHandles_AfterDeleteAndRecreate_LeavesNewFileAlone()
        {
            await CreateFileAsync("/a.txt", "old");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await WriteAsync("/a.txt", handle, 0, "dirty");
            await _storage.DeleteAsync("/a.txt");
            await CreateFileAsync("/a.txt", "new");

            await _storage.CloseAllHandlesAsync();

            Assert.AreEqual("new", await ReadFileTextAsync("/a.txt"));
        }

        [TestMethod]
        public async Task Dispose_AfterDelete_DoesNotRecreateTheFile()
        {
            await CreateFileAsync("/a.txt", "old");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await WriteAsync("/a.txt", handle, 0, "dirty");
            await _storage.DeleteAsync("/a.txt");

            _storage.Dispose();

            Assert.IsFalse(await _storage.FileExistsAsync("/a.txt"));
        }

        [TestMethod]
        public async Task MovedDirectory_HandleOnAFileInsideFollowsIt()
        {
            await _storage.CreateDirectoryAsync("/d");
            await CreateFileAsync("/d/f.txt", "one");
            IntPtr handle = await _storage.OpenAsync("/d/f.txt", OpenFlags.ReadWrite);
            await _storage.MoveAsync("/d", "/e", false);

            await WriteAsync("/d/f.txt", handle, 3, "two");
            await _storage.CloseAsync("/d/f.txt", handle);

            Assert.AreEqual("onetwo", await ReadFileTextAsync("/e/f.txt"));
        }

        [TestMethod]
        public async Task HandleThatNeverWrote_DoesNotCommitItsSnapshotOnClose()
        {
            await CreateFileAsync("/a.txt", "original");
            IntPtr readerHandle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            IntPtr writerHandle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await WriteAsync("/a.txt", writerHandle, 0, "WRITTEN!");
            await _storage.CloseAsync("/a.txt", writerHandle);

            await _storage.FlushAsync("/a.txt", readerHandle);
            await _storage.CloseAsync("/a.txt", readerHandle);

            Assert.AreEqual("WRITTEN!", await ReadFileTextAsync("/a.txt"));
        }

        [TestMethod]
        public async Task HandleThatNeverWrote_DoesNotCommitItsSnapshotOnCloseAllHandles()
        {
            await CreateFileAsync("/a.txt", "original");
            IntPtr readerHandle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            IntPtr writerHandle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            await WriteAsync("/a.txt", writerHandle, 0, "WRITTEN!");

            await _storage.CloseAllHandlesAsync();

            Assert.AreEqual("WRITTEN!", await ReadFileTextAsync("/a.txt"));
            Assert.IsNotNull(readerHandle);
        }

        [TestMethod]
        public async Task OverwritingDirectoryMove_HandlesInsideTheReplacedDirectoryLeaveTheNewFileAlone()
        {
            await _storage.CreateDirectoryAsync("/src");
            await CreateFileAsync("/src/f.txt", "moved");
            await CreateFileAsync("/src/g.txt", "gee");
            await _storage.CreateDirectoryAsync("/dst");
            await CreateFileAsync("/dst/f.txt", "victim");
            IntPtr victimHandle = await _storage.OpenAsync("/dst/f.txt", OpenFlags.ReadWrite);
            IntPtr movedHandle = await _storage.OpenAsync("/src/g.txt", OpenFlags.ReadWrite);

            await _storage.MoveAsync("/src", "/dst", true);

            await WriteAsync("/dst/f.txt", victimHandle, 0, "STALE!");
            await _storage.CloseAsync("/dst/f.txt", victimHandle);
            await WriteAsync("/src/g.txt", movedHandle, 3, "-more");
            await _storage.CloseAsync("/src/g.txt", movedHandle);

            Assert.AreEqual("moved", await ReadFileTextAsync("/dst/f.txt"));
            Assert.AreEqual("gee-more", await ReadFileTextAsync("/dst/g.txt"));
            Assert.IsFalse(await _storage.FileExistsAsync("/src/g.txt"));
        }

        [TestMethod]
        public async Task WriteThroughTheHandlesStream_IsCommittedOnClose()
        {
            await CreateFileAsync("/a.txt", "original");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);
            Stream stream = FileHandle.FromContext(handle)!.Stream;

            stream.Position = 0;
            stream.Write(Encoding.UTF8.GetBytes("DIRECT"));
            await _storage.CloseAsync("/a.txt", handle);

            Assert.AreEqual("DIRECTal", await ReadFileTextAsync("/a.txt"));
        }

        [TestMethod]
        public async Task EveryWritePathOnTheHandlesStream_IsCommittedOnClose()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("Z");
            var writes = new (string Name, Func<Stream, Task> Write)[]
            {
                ("Write(byte[])", s => { s.Write(bytes, 0, 1); return Task.CompletedTask; }),
                ("Write(span)", s => { s.Write(new ReadOnlySpan<byte>(bytes)); return Task.CompletedTask; }),
                ("WriteByte", s => { s.WriteByte(bytes[0]); return Task.CompletedTask; }),
                ("WriteAsync(byte[])", s => s.WriteAsync(bytes, 0, 1)),
                ("WriteAsync(memory)", async s => await s.WriteAsync(new ReadOnlyMemory<byte>(bytes))),
                ("BeginWrite", s => Task.Factory.FromAsync(s.BeginWrite(bytes, 0, 1, null, null), s.EndWrite)),
            };

            foreach (var (name, write) in writes)
            {
                string path = "/w-" + name.Replace("(", "-").Replace(")", "").Replace("[", "").Replace("]", "") + ".txt";
                await CreateFileAsync(path, "abc");
                IntPtr handle = await _storage.OpenAsync(path, OpenFlags.ReadWrite);
                Stream stream = FileHandle.FromContext(handle)!.Stream;
                stream.Position = 0;
                await write(stream);
                await _storage.CloseAsync(path, handle);

                Assert.AreEqual("Zbc", await ReadFileTextAsync(path), name);
            }
        }

        [TestMethod]
        public async Task SetLengthThroughTheHandlesStream_IsCommittedOnClose()
        {
            await CreateFileAsync("/a.txt", "original");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.ReadWrite);

            FileHandle.FromContext(handle)!.Stream.SetLength(3);
            await _storage.CloseAsync("/a.txt", handle);

            Assert.AreEqual("ori", await ReadFileTextAsync("/a.txt"));
        }

        [TestMethod]
        public async Task OpenWithCreate_NoWrites_CloseLeavesAnEmptyFile()
        {
            IntPtr handle = await _storage.OpenAsync("/new.txt", OpenFlags.Create | OpenFlags.ReadWrite);
            await _storage.CloseAsync("/new.txt", handle);

            Assert.AreEqual(0, (await _storage.ReadFileAsync("/new.txt")).Length);
        }

        [TestMethod]
        public async Task OpenWithTruncate_NoWrites_CloseLeavesAnEmptyFile()
        {
            await CreateFileAsync("/a.txt", "original");
            IntPtr handle = await _storage.OpenAsync("/a.txt", OpenFlags.Truncate | OpenFlags.ReadWrite);
            await _storage.CloseAsync("/a.txt", handle);

            Assert.AreEqual(0, (await _storage.ReadFileAsync("/a.txt")).Length);
            Assert.AreEqual(0, (await _storage.GetFileInfoAsync("/a.txt")).Size);
        }
    }
}
