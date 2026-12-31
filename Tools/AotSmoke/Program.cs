using System.Runtime.InteropServices;
using System.Text;
using StorageLib.Abstractions;
using StorageLib.Connectors;

// Usage: StorageLib.AotSmoke <connection string: sftp://... for SshStorage, rclone options JSON for RcloneStorage> <base folder on the server> <that folder on this machine>
//                            <folder outside it on this machine> [--expect-atomic] [--no-links] [--listing]
// A connection of "-" is read from the environment variable STORAGELIB_SMOKE_CONNECTION, so that a password in it does
// not show in the process list.
// The run fails unless the SFTP session binding survived Native AOT (not checked with --listing).
// --no-links skips the checks on symbolic links, for servers that do not show them.
// --listing makes SshStorage send its exact-path requests through directory listings, the fallback it uses when the
// reflection binding to SSH.NET's SFTP session is unavailable. SshStorage only.
// Exit code 0 when every check passed. Each check prints PASS or FAIL; INFO lines do not count.
const int AtomicityMoves = 300;
const int LargeFileBytes = 5_000_000;
const string ExpectAtomicOption = "--expect-atomic";
const string NoLinksOption = "--no-links";
const string ListingOption = "--listing";
const string ConnectionFromEnvironment = "-";
const string ConnectionVariable = "STORAGELIB_SMOKE_CONNECTION";

if (args.Length < 4)
{
    Console.Error.WriteLine("Usage: StorageLib.AotSmoke <connection> <server base folder> <local served folder> <local outside folder> [--expect-atomic] [--no-links] [--listing]");
    return 2;
}

string connection = args[0] == ConnectionFromEnvironment
    ? Environment.GetEnvironmentVariable(ConnectionVariable) ?? string.Empty
    : args[0];
string serverBase = args[1];
string served = args[2];
string outside = args[3];
bool expectAtomic = args.Contains(ExpectAtomicOption);
bool canShowLinks = !args.Contains(NoLinksOption);
bool useListing = args.Contains(ListingOption);
bool isRclone = connection.TrimStart().StartsWith('{');
int failures = 0;

if (isRclone && useListing)
{
    Console.Error.WriteLine($"{ListingOption} applies to SshStorage only: RcloneStorage creates its own.");
    return 2;
}

Console.WriteLine($"Native AOT: {!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");
if (useListing)
{
    Console.WriteLine($"INFO: SFTP session binding available: {SftpSessionRequests.IsSupported} (not used)");
}
else
{
    Check(SftpSessionRequests.IsSupported, "the SFTP session binding survived Native AOT");
}

Check(SftpSessionBlockRequests.IsSupported, "asking for single blocks survived Native AOT");

using IStorage storage = isRclone ? new RcloneStorage()
    : useListing ? new SshStorage(client => new SftpListingRequests(client))
    : new SshStorage();
Console.WriteLine($"Storage: {storage.GetType().Name}{(useListing ? " (listing requests)" : string.Empty)}");
await storage.InitializeAsync(connection, serverBase);

await Run("delete a link", async () =>
{
    string secret = Outside("s1.txt", "secret1");
    File.CreateSymbolicLink(Served("link1"), secret);
    await storage.DeleteAsync("/link1");
    Check(!Exists(Served("link1")), "the link is removed");
    Check(File.ReadAllText(secret) == "secret1", "its target is intact");
});

await Run("overwriting move", async () =>
{
    File.WriteAllText(Served("a.bin"), "AAA");
    File.WriteAllText(Served("b.bin"), "B");
    await storage.MoveAsync("/a.bin", "/b.bin", overwrite: true);
    Check(File.ReadAllText(Served("b.bin")) == "AAA" && !File.Exists(Served("a.bin")), "the destination is replaced");
});

await Run("overwrite a link", async () =>
{
    string secret = Outside("s2.txt", "secret2");
    File.CreateSymbolicLink(Served("current"), secret);
    File.WriteAllText(Served("new.txt"), "NEW");
    await storage.MoveAsync("/new.txt", "/current", overwrite: true);
    Check(!IsLink(Served("current")) && File.ReadAllText(Served("current")) == "NEW", "the link is replaced by the file");
    Check(File.ReadAllText(secret) == "secret2", "its target is intact");
});

await Run("rename a link", async () =>
{
    string secret = Outside("s3.txt", "secret3");
    File.CreateSymbolicLink(Served("link3"), secret);
    await storage.MoveAsync("/link3", "/moved3", overwrite: false);
    Check(!Exists(Served("link3")) && IsLink(Served("moved3")), "the link itself is renamed");
    Check(File.ReadAllText(secret) == "secret3", "its target stays where it was");
});

await Run("recursive delete with links", async () =>
{
    string folder = Path.Combine(outside, "folder");
    Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(folder, "inner.txt"), "inner");
    string secret = Outside("s4.txt", "secret4");
    Directory.CreateDirectory(Served("dir/sub"));
    File.WriteAllText(Served("dir/sub/x.txt"), "x");
    File.CreateSymbolicLink(Served("dir/to-folder"), folder);
    File.CreateSymbolicLink(Served("dir/to-file"), secret);
    await storage.DeleteDirectoryAsync("/dir");
    Check(!Exists(Served("dir")), "the directory is removed");
    Check(File.Exists(Path.Combine(folder, "inner.txt")) && File.Exists(secret), "the links' targets are intact");
});

await Run("delete a link to a directory", async () =>
{
    string folder = Path.Combine(outside, "folder5");
    Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(folder, "inner.txt"), "inner");
    File.CreateSymbolicLink(Served("dirlink"), folder);
    await storage.DeleteDirectoryAsync("/dirlink");
    Check(!Exists(Served("dirlink")), "the link is removed");
    Check(File.Exists(Path.Combine(folder, "inner.txt")), "the linked folder is intact");
});

await Run("read a large file", async () =>
{
    byte[] content = new byte[LargeFileBytes];
    new Random(1).NextBytes(content);
    File.WriteAllBytes(Served("large.bin"), content);
    IntPtr handle = await storage.OpenAsync("/large.bin", OpenFlags.ReadOnly);
    byte[] read = await ReadBytesAsync(handle, "/large.bin", LargeFileBytes + 1);
    await storage.CloseAsync("/large.bin", handle);
    Check(read.AsSpan().SequenceEqual(content), $"{read.Length} bytes are read and right");
});

await Run("read after rename", async () =>
{
    File.WriteAllText(Served("r.bin"), "RENAMED");
    IntPtr handle = await storage.OpenAsync("/r.bin", OpenFlags.ReadWrite);
    await storage.MoveAsync("/r.bin", "/r2.bin", overwrite: false);
    string read = await ReadAsync(handle, "/r2.bin", 7);
    await storage.CloseAsync("/r2.bin", handle);
    Check(read == "RENAMED", $"the renamed file is read ('{read}')");
});

await Run("read after the name was taken", async () =>
{
    File.WriteAllText(Served("t.bin"), "MINE");
    File.WriteAllText(Served("u.bin"), "OTHER");
    IntPtr handle = await storage.OpenAsync("/t.bin", OpenFlags.ReadWrite);
    await storage.MoveAsync("/u.bin", "/t.bin", overwrite: true);
    try
    {
        string read = await ReadAsync(handle, "/t.bin", 5);
        Check(false, $"the read throws IOException (it returned '{read}')");
    }
    catch (IOException)
    {
        Check(true, "the read throws IOException");
    }

    await storage.CloseAsync("/t.bin", handle);
});

await Run("overwriting moves are atomic", async () =>
{
    string destination = Served("dst.bin");
    File.WriteAllText(destination, "0");
    int missing = 0;
    bool stop = false;
    Task watcher = Task.Run(() =>
    {
        while (!Volatile.Read(ref stop))
        {
            if (!File.Exists(destination))
            {
                Interlocked.Increment(ref missing);
            }
        }
    });

    for (int move = 0; move < AtomicityMoves; move++)
    {
        File.WriteAllText(Served("src.bin"), move.ToString());
        await storage.MoveAsync("/src.bin", "/dst.bin", overwrite: true);
    }

    Volatile.Write(ref stop, true);
    await watcher;
    string result = $"the destination was seen missing {missing} times during {AtomicityMoves} overwriting moves";
    if (expectAtomic)
    {
        Check(missing == 0, result);
    }
    else
    {
        Console.WriteLine($"INFO: {result} (atomicity not required in this run)");
    }
});

await storage.ShutdownAsync();
Console.WriteLine($"FAILURES: {failures}");
return failures == 0 ? 0 : 1;

void Check(bool isPassed, string what)
{
    Console.WriteLine($"{(isPassed ? "PASS" : "FAIL")}: {what}");
    if (!isPassed)
    {
        failures++;
    }
}

async Task Run(string name, Func<Task> check)
{
    Console.WriteLine($"-- {name}");
    if (!canShowLinks && name.Contains("link", StringComparison.Ordinal))
    {
        Console.WriteLine("SKIP: the server does not show links");
        return;
    }

    try
    {
        await check();
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL: {name} threw {exception.GetType().FullName}: {exception.Message}");
    }
}

string Served(string relative) => Path.Combine(served, relative);

string Outside(string name, string content)
{
    string path = Path.Combine(outside, name);
    File.WriteAllText(path, content);
    return path;
}

bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || IsLink(path);

async Task<string> ReadAsync(IntPtr handle, string path, int size) =>
    Encoding.ASCII.GetString(await ReadBytesAsync(handle, path, size));

async Task<byte[]> ReadBytesAsync(IntPtr handle, string path, int size)
{
    IntPtr buffer = Marshal.AllocHGlobal(size);
    try
    {
        int read = await storage.ReadAsync(path, handle, 0, size, buffer);
        byte[] bytes = new byte[read];
        Marshal.Copy(buffer, bytes, 0, read);
        return bytes;
    }
    finally
    {
        Marshal.FreeHGlobal(buffer);
    }
}
