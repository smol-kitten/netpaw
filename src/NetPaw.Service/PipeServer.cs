using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using NetPaw.Ipc;

namespace NetPaw.ServiceHost;

/// <summary>
/// Serves <c>\\.\pipe\NetPaw</c>. One request per connection; the caller's identity is read from the pipe
/// for every request (docs/PLAN-v0.14.md, "IPC"). Status is answered here; change requests go to <see cref="IntentHandler"/>.
/// </summary>
public sealed class PipeServer(Action<string> log, IntentHandler? intents = null)
{
    static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    // Non-zero buffers: with 0 a write blocks until the other side reads, so two writers deadlock.
    const int BufferSize = 4096;

    /// <summary>Who may open the pipe. Everyone not listed is refused by Windows before the service reads a
    /// byte. Remote (SMB) callers are denied explicitly, even if they belong to a listed group.</summary>
    public static PipeSecurity Acl()
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        // NT SERVICE\NetPaw: with sc sidtype restricted the service token is write-restricted, and creating a further
        // instance of an existing pipe is a write access check against the first instance's DACL, which must then grant
        // the restricting SID too. VM-measured 2026-10-16 (pass 2): without this ACE the second instance failed with
        // "Access to the path is denied" right after the first request and the service died (G2).
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(NetPaw.Ipc.ServiceSid.For("NetPaw")), PipeAccessRights.FullControl, AccessControlType.Allow));
        // ReadWrite|Synchronize is enough for a client to open the pipe (verified from an interactive session on
        // a Windows 11 test VM). No CreateNewInstance, so allowed users cannot add server instances. A caller
        // whose token carries the NETWORK SID (a remote SMB open, or an SSH network logon) is denied above.
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.BuiltinNetworkConfigurationOperatorsSid, WellKnownSidType.InteractiveSid })
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return acl;
    }

    /// <summary>At most this many requests are served at once; further clients wait in their connect timeout.</summary>
    const int MaxConcurrent = 8;

    public async Task Run(CancellationToken stop)
    {
        var acl = Acl();
        using var slots = new SemaphoreSlim(MaxConcurrent);
        // FirstPipeInstance on the first create: if any other process already owns \\.\pipe\NetPaw (a squatter
        // while the service was stopped), creating fails and the service stops loudly instead of joining a pipe
        // whose DACL someone else chose. Deliberately NOT on later instances: the flag means "fail if the pipe
        // exists", so it would refuse our own second instance. Squatting BETWEEN instances is prevented by the
        // DACL instead: clients get ReadWrite|Synchronize only, never CreateNewInstance (audit G3; verify-windows
        // proves both: a client cannot add an instance, and an SMB-loopback open carries the NETWORK SID and is
        // denied).
        NamedPipeServerStream Create(bool firstInstance) => NamedPipeServerStreamAcl.Create(ServiceProtocol.PipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : 0), BufferSize, BufferSize, acl);
        log($"listening on \\\\.\\pipe\\{ServiceProtocol.PipeName}");
        // One unconnected listener is open at all times: the next instance is created right after a client is
        // accepted and BEFORE that client is served, so the name is never free for a squatter between instances
        // (review of #96). Serving stays bounded by the semaphore; a client past the bound waits, connected.
        var pipe = Create(firstInstance: true);
        while (!stop.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(stop); }
            catch (OperationCanceledException) { await pipe.DisposeAsync(); break; }
            catch (IOException)
            {
                // The client opened this instance and closed it before the wait began (ERROR_NO_DATA). That is the client's
                // business, never a reason to stop the service. The new instance exists before this one goes, as below.
                var fresh = Create(firstInstance: false);
                await pipe.DisposeAsync(); pipe = fresh;
                continue;
            }
            var next = Create(firstInstance: false);
            try { await slots.WaitAsync(stop); }
            catch (OperationCanceledException) { await pipe.DisposeAsync(); await next.DisposeAsync(); break; }
            var accepted = pipe;
            _ = Task.Run(async () => { try { await Serve(accepted, stop); } finally { slots.Release(); } }, CancellationToken.None);
            pipe = next;
        }
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using var _ = pipe;
        // First layer, before a byte is read: a client that came over SMB (\\host\pipe\NetPaw, including loopback)
        // is refused by where it came from, not by its token. For a local client GetNamedPipeClientComputerName
        // fails with ERROR_PIPE_LOCAL; anything else (a computer name, or any other error) is treated as remote.
        // Measured 2026-10-15: a loopback SMB open passed the NETWORK deny ACE on a hosted runner, so the ACE alone
        // is not a verifiable guarantee from the same host; this check is (review of #96). The ACE stays as layer 2.
        if (Caller.RemoteComputer(pipe) is { } remote)
        {
            log($"remote client refused: {remote}");
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(ReadTimeout);
        ServiceResponse reply;
        try
        {
            // Read first: Windows lets a pipe server identify its client only after it has read from the pipe.
            var line = await ServiceProtocol.ReadLine(pipe, cts.Token);
            if (line is null) return;
            var caller = Caller.Of(pipe);
            var (req, err) = ServiceProtocol.ParseRequest(line);
            reply = req is null ? ServiceResponse.Fail(err!) : Handle(req, caller);
            log($"{req?.Kind.ToString() ?? "invalid"} from {caller.User} (session {caller.Session}{(caller.Network ? ", network logon" : "")}): {(reply.Ok ? "ok" : reply.Error)}");
        }
        catch (Exception ex)
        {
            // Every failure gets an answer that says what happened; the client never sees a bare refusal.
            var why = ex is OperationCanceledException ? "no complete request within 10 s" : $"{ex.GetType().Name}: {ex.Message}";
            log("request refused: " + why);
            reply = ServiceResponse.Fail(why);
        }
        // Its own limit: a client that never reads must not keep the slot (a reply larger than the pipe buffer waits for the reader).
        using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
        write.CancelAfter(ReadTimeout);
        try { await pipe.WriteAsync(ServiceProtocol.Encode(reply), write.Token); await pipe.FlushAsync(write.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }   // the client went away or does not read; nothing to tell it
    }

    static readonly string BuildVersion = (typeof(PipeServer).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0").Split('+')[0];

    ServiceResponse Handle(ServiceRequest req, Caller caller) => req.Kind switch
    {
        RequestKind.Status => new(ServiceProtocol.Version, true, Status: new(BuildVersion, ServiceProtocol.Version, caller.User, caller.Session, caller.Tier.ToString(), intents?.LastApplySummary(), intents?.ArmedWindow(), intents?.LastWindow())),
        _ when intents is null => ServiceResponse.Fail($"{req.Kind} is not available (service started without its store)"),
        _ => intents.Handle(req, $"{caller.User} (session {caller.Session})", caller.Tier),
    };
}

/// <summary>The identity behind a pipe connection, read from Windows, never from the request body.</summary>
/// <param name="Network">The token carries the NETWORK SID (an SMB open). Logged, never used for a decision: the pipe ACL denies NETWORK.</param>
public sealed record Caller(string User, int Session, int ProcessId, NetPaw.Ipc.Tier Tier, bool Network = false)
{
    const int ERROR_PIPE_LOCAL = 229;   // 0xE5. Measured on run 38810136288: every local client reports 229 (2250 is ERROR_NOT_CONNECTED).

    /// <summary>Null for a local client (the only accepted case: ERROR_PIPE_LOCAL, 229). Otherwise the client's computer
    /// name as Windows reports it, or "unknown (error N)" when the query fails for any other reason: fail closed.</summary>
    public static string? RemoteComputer(NamedPipeServerStream pipe)
    {
        var buf = new char[256];
        if (GetNamedPipeClientComputerNameW(pipe.SafePipeHandle, buf, (uint)(buf.Length * sizeof(char))))
        {
            var name = new string(buf).TrimEnd('\0');
            return name.Length == 0 ? "unnamed remote client" : name;
        }
        var err = Marshal.GetLastWin32Error();
        return err == ERROR_PIPE_LOCAL ? null : $"unknown (error {err})";
    }

    public static Caller Of(NamedPipeServerStream pipe)
    {
        // Session straight from the pipe, not PID -> session: the PID can be reused once the client exits.
        if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session)) throw new UnauthorizedAccessException("cannot read the caller's session");
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid);   // for the log only
        SecurityIdentifier? sid = null;
        var tier = NetPaw.Ipc.Tier.StandardUser;   // fail closed to least privilege if the token read fails
        var network = false;
        // The client connects at Identification level: enough to read its token, not to act as it. WindowsIdentity
        // refuses such a token ("cannot be duplicated"), so the SID and group membership are read from the token.
        pipe.RunAsClient(() => { sid = ThreadTokenUser(); (tier, network) = ClientTier(); });
        if (sid is null) throw new UnauthorizedAccessException("cannot read the caller's user");
        string user;
        try { user = sid.Translate(typeof(NTAccount)).Value; }
        catch (IdentityNotMappedException) { user = sid.Value; }
        return new Caller(user, (int)session, (int)pid, tier, network);
    }

    // Read the caller's token groups (SID + attributes) and let CallerPrivilege decide the tier. The groups come
    // from the token directly, not CheckTokenMembership: the client connects at Identification level and
    // CheckTokenMembership needs an impersonation-level token (verified on a Windows 11 test VM: it reported a real
    // elevated admin as a non-member there, which wrongly refused every privileged intent). OpenThreadToken runs
    // inside RunAsClient (which impersonates the client and reverts in a finally), with OpenAsSelf so the
    // service's own privileges open the thread token, never the client's.
    static (NetPaw.Ipc.Tier, bool Network) ClientTier()
    {
        const uint TokenQuery = 0x0008; const int TokenGroupsClass = 2;
        if (!OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out var token)) return (NetPaw.Ipc.Tier.StandardUser, false);
        try
        {
            GetTokenInformation(token, TokenGroupsClass, IntPtr.Zero, 0, out var size);
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenGroupsClass, buf, size, out _)) return (NetPaw.Ipc.Tier.StandardUser, false);
                var count = Marshal.ReadInt32(buf);
                var entry = IntPtr.Add(buf, IntPtr.Size);   // TOKEN_GROUPS: DWORD GroupCount; then SID_AND_ATTRIBUTES[] (8-aligned)
                var read = new List<(string, uint)>(count);
                for (var i = 0; i < count; i++)
                {
                    var sidPtr = Marshal.ReadIntPtr(entry);
                    var attr = (uint)Marshal.ReadInt32(entry, IntPtr.Size);
                    read.Add((new SecurityIdentifier(sidPtr).Value, attr));
                    entry = IntPtr.Add(entry, 2 * IntPtr.Size);   // SID_AND_ATTRIBUTES = PSID (IntPtr) + DWORD padded to pointer size = 2*IntPtr.Size (16 on x64, 8 on x86)
                }
                return (NetPaw.Ipc.CallerPrivilege.TierOf(read), NetPaw.Ipc.CallerPrivilege.IsNetworkLogon(read));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(token); }
    }

    static SecurityIdentifier ThreadTokenUser()
    {
        const uint TokenQuery = 0x0008; const int TokenUserClass = 1;
        if (!OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out var token)) throw new System.ComponentModel.Win32Exception();
        try
        {
            GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var size);
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenUserClass, buf, size, out _)) throw new System.ComponentModel.Win32Exception();
                return new SecurityIdentifier(Marshal.ReadIntPtr(buf));   // TOKEN_USER.User.Sid
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(token); }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenThreadToken(IntPtr thread, uint desiredAccess, bool openAsSelf, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool GetNamedPipeClientComputerNameW(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, [Out] char[] clientComputerName, uint clientComputerNameLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientSessionId);
}
