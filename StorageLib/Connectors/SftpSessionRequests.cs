using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace StorageLib.Connectors;

/// <summary>
/// SFTP requests sent for exactly the path given. SSH.NET's public methods first make every path canonical with
/// REALPATH, which an OpenSSH server answers by resolving symbolic links: DeleteFile, RenameFile, DeleteDirectory
/// and GetAttributes on a link act on what it points to. These requests go to the SFTP session below the client
/// unchanged, so LSTAT, REMOVE, RMDIR and the renames act on the link itself.
/// <para>
/// SSH.NET keeps that session internal, so it is reached by reflection. The type is named with its assembly and the
/// members are kept with <see cref="DynamicDependencyAttribute"/>, so the binding survives trimming and Native AOT.
/// If an SSH.NET version lacks one of the members, <see cref="IsSupported"/> is false and
/// <see cref="SftpExactPathRequests.For"/> uses <see cref="SftpListingRequests"/> instead; it never falls back to the
/// public methods, which would act on a link's target again. The StorageLib tests check the binding for the SSH.NET
/// version the package depends on, and Tools/AotSmoke checks it in a Native AOT build.
/// </para>
/// </summary>
internal sealed class SftpSessionRequests : ISftpExactPathRequests
{
    private const string SessionFieldName = "_sftpSession";
    private const string SessionInterfaceName = "Renci.SshNet.Sftp.ISftpSession";
    private const string SshNetAssemblyName = "Renci.SshNet";
    private const string SessionInterfaceQualifiedName = SessionInterfaceName + ", " + SshNetAssemblyName;
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags PublicInstanceMembers = BindingFlags.Instance | BindingFlags.Public;

    private static readonly FieldInfo? SessionField = typeof(SftpClient).GetField(SessionFieldName, InstanceMembers);

    // The trimmer resolves the constant assembly-qualified name; the annotation tells it the methods are looked up.
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
    private static readonly Type? SessionInterface = Type.GetType(SessionInterfaceQualifiedName, throwOnError: false);
    private static readonly MethodInfo? LStatMethod = SessionMethod("RequestLStat", typeof(string));
    private static readonly MethodInfo? RemoveMethod = SessionMethod("RequestRemove", typeof(string));
    private static readonly MethodInfo? RemoveDirectoryMethod = SessionMethod("RequestRmDir", typeof(string));
    private static readonly MethodInfo? RenameMethod = SessionMethod("RequestRename", typeof(string), typeof(string));
    private static readonly MethodInfo? PosixRenameMethod = SessionMethod("RequestPosixRename", typeof(string), typeof(string));

    private readonly object _session;

    // Keeps the internal session interface and the client's field through trimming, whatever else the trimmer sees.
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, SessionInterfaceName, SshNetAssemblyName)]
    [DynamicDependency(SessionFieldName, typeof(SftpClient))]
    static SftpSessionRequests()
    {
    }

    private SftpSessionRequests(object session) => _session = session;

    /// <summary>Whether this SSH.NET version has every member the requests need.</summary>
    public static bool IsSupported =>
        SessionField is not null && LStatMethod is not null && RemoveMethod is not null &&
        RemoveDirectoryMethod is not null && RenameMethod is not null && PosixRenameMethod is not null;

    /// <summary>The requests of a connected <paramref name="client"/>; only when <see cref="IsSupported"/>.</summary>
    public static SftpSessionRequests For(SftpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!IsSupported)
        {
            throw new NotSupportedException(
                "This SSH.NET version, or this trimmed build of it, lacks the internal SFTP session members.");
        }

        object session = SessionField!.GetValue(client)
            ?? throw new SshConnectionException("The SFTP client is not connected.");
        return new SftpSessionRequests(session);
    }

    /// <summary>The attributes of <paramref name="path"/> itself (a link is not followed), or null when there is nothing.</summary>
    public SftpFileAttributes? TryLStat(string path)
    {
        try
        {
            return LStat(path);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The attributes of <paramref name="path"/> itself; a link is not followed.</summary>
    public SftpFileAttributes LStat(string path) => (SftpFileAttributes)Send(LStatMethod!, path)!;

    /// <summary>Removes the file or link at <paramref name="path"/>; a link's target is left alone.</summary>
    public void Remove(string path) => Send(RemoveMethod!, path);

    /// <summary>Removes the empty directory at <paramref name="path"/>.</summary>
    public void RemoveDirectory(string path) => Send(RemoveDirectoryMethod!, path);

    /// <summary>SSH_FXP_RENAME: renames the entry itself; servers refuse when the destination exists.</summary>
    public void Rename(string source, string destination) => Send(RenameMethod!, source, destination);

    /// <summary>
    /// posix-rename@openssh.com: renames as rename(2) does, replacing an existing destination in one step. Returns
    /// false, with nothing changed, when the server does not offer the extension (SSH.NET then sends nothing) or
    /// answers that it cannot carry it out.
    /// </summary>
    public bool TryPosixRename(string source, string destination)
    {
        try
        {
            Send(PosixRenameMethod!, source, destination);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (SftpException exception) when (exception.StatusCode == StatusCode.OperationUnsupported)
        {
            return false;
        }
    }

    private object? Send(MethodInfo request, params object[] arguments) =>
        request.Invoke(_session, BindingFlags.DoNotWrapExceptions, binder: null, arguments, culture: null);

    private static MethodInfo? SessionMethod(string name, params Type[] parameters) =>
        SessionInterface?.GetMethod(name, PublicInstanceMembers, binder: null, parameters, modifiers: null);
}
