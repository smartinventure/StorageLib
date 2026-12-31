using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace StorageLib.Connectors;

/// <summary>
/// Blocks asked for through SSH.NET's internal SFTP session, reached as in <see cref="SftpSessionRequests"/>: its public
/// stream decides itself how much it asks for. <see cref="SftpBlockStream"/> uses <see cref="SftpStreamBlockRequests"/>
/// when <see cref="IsSupported"/> is false.
/// </summary>
internal sealed class SftpSessionBlockRequests : ISftpBlockRequests
{
    private const string SessionFieldName = "_sftpSession";
    private const string SessionInterfaceName = "Renci.SshNet.Sftp.ISftpSession";
    private const string BlockTypeName = "Renci.SshNet.Common.ReadOnlyMemoryOwner";
    private const string SshNetAssemblyName = "Renci.SshNet";
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags PublicInstanceMembers = BindingFlags.Instance | BindingFlags.Public;

    /// <summary>
    /// rclone answers blocks that arrive out of order in the right order only when they are less than 8 blocks apart;
    /// otherwise it starts a new download. More than 4 made nothing faster.
    /// </summary>
    private const int Limit = 4;

    private static readonly FieldInfo? SessionField = typeof(SftpClient).GetField(SessionFieldName, InstanceMembers);

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
    private static readonly Type? SessionInterface =
        Type.GetType(SessionInterfaceName + ", " + SshNetAssemblyName, throwOnError: false);

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private static readonly Type? BlockType = Type.GetType(BlockTypeName + ", " + SshNetAssemblyName, throwOnError: false);

    private static readonly MethodInfo? ReadMethod = SessionInterface?.GetMethod(
        "RequestReadAsync",
        PublicInstanceMembers,
        binder: null,
        [typeof(byte[]), typeof(ulong), typeof(uint), typeof(CancellationToken)],
        modifiers: null);

    private static readonly PropertyInfo? ResultProperty = FindResultProperty();
    private static readonly MethodInfo? BytesGetter = BlockType?.GetProperty("Span", PublicInstanceMembers)?.GetMethod;

    private readonly object _session;
    private readonly byte[] _handle;

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, SessionInterfaceName, SshNetAssemblyName)]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, BlockTypeName, SshNetAssemblyName)]
    [DynamicDependency(SessionFieldName, typeof(SftpClient))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Task<>))]
    static SftpSessionBlockRequests()
    {
    }

    /// <param name="client">A connected client; only when <see cref="IsSupported"/>.</param>
    /// <param name="handle">The handle of a file the client opened.</param>
    public SftpSessionBlockRequests(SftpClient client, byte[] handle)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(handle);
        if (!IsSupported)
        {
            throw new NotSupportedException(
                "This SSH.NET version, or this trimmed build of it, lacks the internal SFTP session members.");
        }

        _session = SessionField!.GetValue(client) ?? throw new SshConnectionException("The SFTP client is not connected.");
        _handle = handle;
    }

    private delegate ReadOnlySpan<byte> BytesOfBlock();

    /// <summary>Whether this SSH.NET version has every member the requests need.</summary>
    public static bool IsSupported =>
        SessionField is not null && ReadMethod is not null && ResultProperty is not null &&
        BytesGetter?.ReturnType == typeof(ReadOnlySpan<byte>) && BlockType is { IsValueType: false };

    public int SideBySide => Limit;

    public Task<ReadOnlyMemory<byte>> RequestAsync(long offset, int length, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        var request = (Task)ReadMethod!.Invoke(
            _session,
            BindingFlags.DoNotWrapExceptions,
            binder: null,
            [_handle, (ulong)offset, (uint)length, cancellationToken],
            culture: null)!;
        return ReceiveAsync(request);
    }

    private static async Task<ReadOnlyMemory<byte>> ReceiveAsync(Task request)
    {
        await request.ConfigureAwait(false);
        object block = ResultProperty!.GetValue(request)!;
        using var owner = block as IDisposable;
        // A span cannot be returned through Invoke.
        return BytesGetter!.CreateDelegate<BytesOfBlock>(block)().ToArray();
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "The properties of Task<> are kept by the DynamicDependency of the static constructor.")]
    private static PropertyInfo? FindResultProperty() =>
        ReadMethod?.ReturnType is { IsGenericType: true } type && type.GenericTypeArguments[0] == BlockType
            ? type.GetProperty("Result", PublicInstanceMembers)
            : null;
}
