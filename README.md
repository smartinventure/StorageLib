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
can: the destination is never missing in between, and a move that fails leaves it as it was.

| Storage | Overwriting a file is atomic | Overwriting a directory is atomic | Symbolic links | Handle table safe for concurrent use |
|---|---|---|---|---|
| LocalStorage | Yes (rename(2); MoveFileEx with MOVEFILE_REPLACE_EXISTING on Windows) | No: the destination is deleted first | Delete, overwrite and rename act on the link itself; recursive deletes do not descend through links | Yes |
| SshStorage | Yes if the server offers `posix-rename@openssh.com` (OpenSSH does); otherwise no: removed first | No: removed first | Delete, overwrite and rename act on the link itself; recursive deletes do not descend through links | Yes |
| RcloneStorage | As SshStorage, against rclone's SFTP server; whether the rename is one step on the remote depends on the remote | No | rclone does not show links unless configured to | Yes (that of SshStorage) |
| MemoryStorage | Yes | No | Has no links | Yes, but its file table takes no lock: concurrent changes are not safe |

Handles of a storage may be used from several threads at once, and a handle number is not given out again while a
call can still find the old handle under it. A writable SFTP handle follows renames made through the same storage
instance; renames by other SFTP clients are not seen by it.

## License

MIT License 