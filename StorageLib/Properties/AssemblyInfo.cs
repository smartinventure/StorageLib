using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("StorageLib.Tests")]

// Tools/AotSmoke reports whether the SFTP session binding survived Native AOT and can force the listing fallback.
[assembly: InternalsVisibleTo("StorageLib.AotSmoke")]
