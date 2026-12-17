# StorageLib

Universal storage abstraction library for .NET applications supporting local, cloud, and remote storage backends.

## Features

- **Universal Interface**: Single `IStorage` interface for all storage types
- **Multiple Backends**: Local filesystem, memory, Azure Blob, AWS S3, SSH/SFTP
- **Throttling Support**: Built-in read/write speed limiting
- **Async/Await**: Fully asynchronous operations with cancellation support
- **Extensible**: Easy to add new storage backends

## Quick Start

```csharp
using StorageLib.Abstractions;
using StorageLib.Connectors;

// Local storage
var localStorage = new LocalStorage();
await localStorage.InitializeAsync("", @"C:\data");

// List files
var files = await localStorage.GetFilesAsync("/documents");

// Read file info
var fileInfo = await localStorage.GetFileInfoAsync("/documents/example.txt");
```

## Supported Storage Types

- **Local**: Local filesystem storage
- **Memory**: In-memory storage (volatile)
- **Azure**: Azure Blob Storage
- **AWS**: Amazon S3 storage
- **SSH**: SSH/SFTP storage
- **OpenSlide** (deprecated): Virtual whole-slide imaging system — moved to `Deprecated/StorageLib.OpenSlide`, last published as `SmartInVenture.StorageLib.OpenSlide` 2.1.1

## Moves, links and concurrent use

`MoveAsync(source, destination, overwrite: true)` replaces an existing destination in one step where the storage
and the server can: the destination is never missing in between, and a move that fails leaves it as it was. Where
the table says no, the destination is removed first and can be missing, or lost, if the move fails in between.

| Storage | Overwriting a file is atomic | Overwriting a directory is atomic | Symbolic links | Handle table safe for concurrent use |
|---|---|---|---|---|
| LocalStorage | Yes on one volume (rename(2); MoveFileEx with MOVEFILE_REPLACE_EXISTING on Windows). No across volumes: the file is copied, then the source deleted | No: the destination is deleted first | Delete, overwrite and rename act on the link itself; recursive deletes do not descend through links | Yes |
| SshStorage | Only if the server offers `posix-rename@openssh.com` and carries it out as rename(2), as OpenSSH does (measured: never missing in 300 moves). Otherwise no: removed first | No: removed first | Delete, overwrite and rename act on the link itself; recursive deletes do not descend through links | Yes |
| RcloneStorage | No. rclone 1.74.3 offers `posix-rename@openssh.com` but does not carry it out in one step: the destination was seen missing in every measured run | No | rclone does not show links unless configured to (`--links`); then as SshStorage | Yes (that of SshStorage) |
| MemoryStorage | Yes | No | Has no links | Yes, but its file table takes no lock: concurrent changes are not safe |

A MemoryStorage handle refers to the file it opened, not to its path (as on POSIX): it follows the file when it is moved, and once the file is deleted or replaced by a move it keeps working on its own content without changing the file now at that path.

SshStorage reaches the SFTP requests that act on a link itself (LSTAT, REMOVE, RMDIR, RENAME, posix-rename) through
SSH.NET's internal SFTP session, by reflection that survives trimming and Native AOT. If that binding is unavailable
(an SSH.NET version that changed it), SshStorage logs a warning once and sends the same requests through the parent
folder's directory listing instead: each request lists the folder once, and an overwriting move is never atomic. Links
are acted on themselves where READDIR reports a link as a link (OpenSSH, rclone). A server whose READDIR follows links
shows a link to a directory as a directory; every entry listed as a directory is checked with REALPATH, and a delete
or overwrite that would go through such a link throws IOException instead. The package depends on SSH.NET
`[2026.0.1, 2026.1)`; only 2026.0.1 is tested, and the range keeps a minor update from being picked up untested.

Handles of a storage may be used from several threads at once, and a handle number is not given out again while a
call can still find the old handle under it. A writable SFTP handle follows renames made through the same storage
instance; renames by other SFTP clients are not seen by it.

### Native AOT smoke test

The library is marked `IsAotCompatible`, so the trim and AOT analyzers report reflection that would stop working when
an application is published with Native AOT. `Tools/AotSmoke` is a console app published that way; it deletes links,
makes overwriting and link-replacing moves, deletes directories holding links and reads a writable handle after a
rename, against a throwaway SFTP server on 127.0.0.1, and checks the result on disk:

```bash
Tools/AotSmoke/run-aot-smoke.sh openssh          # /usr/sbin/sshd started as you, keys in a temporary folder
Tools/AotSmoke/run-aot-smoke.sh openssh --listing   # the same through the listing fallback
Tools/AotSmoke/run-aot-smoke.sh rclone-links     # rclone serve sftp --links (also: rclone, rclone-storage)
```

It needs `python3`, and `ssh-keygen` and `sshd` (OpenSSH) or `rclone`, on the PATH; `DOTNET`, `RCLONE`, `SSHD` and
`TMPDIR` override the defaults. Everything, including the throwaway keys and passwords, goes into a new folder under
`TMPDIR`, which is removed when the script ends (`KEEP_SMOKE_DIR=1` keeps it); `~/.ssh` and any system sshd are not
touched, and the server is stopped. Passwords are passed through the environment, not the command line. The run fails
if the publish reports any IL warning or, unless `--listing` is given, if the SFTP session binding did not survive.
Exit code 0 means every check passed.

## License

MIT License 