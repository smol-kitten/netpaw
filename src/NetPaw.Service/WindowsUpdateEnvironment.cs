using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using NetPaw.Updates;

namespace NetPaw.ServiceHost;

/// <summary>The Windows side of <see cref="UpdateInstaller"/>: a DACL'd download folder under the service store,
/// one HTTP client that never follows redirects, and a detached msiexec start.</summary>
public sealed class WindowsUpdateEnvironment(string serviceDir, Action<string> log) : IUpdateEnvironment
{
    static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = TimeSpan.FromSeconds(120) };

    public IReadOnlyCollection<X509Certificate2> PinnedRoots => UpdateTrust.PinnedRoots;
    public IReadOnlyCollection<X509Certificate2>? Intermediates => UpdateTrust.Intermediates;

    /// <summary>`service\updates`: same reparse-point and owner rules as the service folder, SYSTEM + Administrators only.</summary>
    public (string? Dir, string Reason) EnsureDownloadDir()
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(serviceDir, "updates"));
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) { var aside = dir.FullName + ".reparse-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"); Directory.Move(dir.FullName, aside); log($"{dir.FullName} was a reparse point; moved to {aside}"); dir.Refresh(); }
            if (dir.Exists)
            {
                var owner = dir.GetAccessControl().GetOwner(typeof(System.Security.Principal.SecurityIdentifier)) as System.Security.Principal.SecurityIdentifier;
                if (owner is null || !(owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid)))
                    return (null, "the updates folder is owned by someone else; not trusted");
                dir.SetAccessControl(ServiceFolder.Acl());
                foreach (var f in dir.GetFiles()) { try { f.Delete(); } catch (IOException) { } }   // a previous run's leftovers
            }
            else dir.Create(ServiceFolder.Acl());
            return (dir.FullName, "ok");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, ex.Message); }
    }

    /// <summary>The longest one download may take, headers and body together.</summary>
    static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(10);

    public async Task<HttpAnswer> Get(string url, CancellationToken ct)
    {
        // HttpClient.Timeout ends with the response headers here (ResponseHeadersRead); this limit covers the body too.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DownloadLimit); ct = limit.Token;
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("NetPaw-service");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)resp.StatusCode;
        if (status is >= 300 and < 400) return new HttpAnswer(status, resp.Headers.Location?.ToString(), []);
        var len = resp.Content.Headers.ContentLength;
        if (len > UpdateTrust.MaxDownload) return new HttpAnswer(status, null, [], len);
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[81920]; int n; long total = 0;
        while ((n = await s.ReadAsync(buf, ct)) > 0) { total += n; if (total > UpdateTrust.MaxDownload) return new HttpAnswer(status, null, [], total); ms.Write(buf, 0, n); }
        return new HttpAnswer(status, null, ms.ToArray(), len);
    }

    /// <summary>
    /// msiexec starts detached after 2 s so the service answers the client before the MSI stops it. The MSI upgrade stops
    /// this service, which is msiexec's parent, so the child is created with CREATE_BREAKAWAY_FROM_JOB | DETACHED_PROCESS:
    /// if the SCM (or anything else) put the service in a job object with kill-on-close, the installer is not in it and
    /// survives the stop (orchestrator review of the plan, m-8383). Breakaway refused (ERROR_ACCESS_DENIED: the job
    /// forbids it) is reported, not worked around with a plain start.
    /// </summary>
    public (int? Pid, string Reason) StartInstaller(string msiPath, string logPath)
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        var line = $"\"{cmd}\" /d /c timeout /t 2 /nobreak >nul & \"{msiexec}\" /i \"{msiPath}\" /qn /norestart /l*v \"{logPath}\"";
        const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000, DETACHED_PROCESS = 0x00000008, CREATE_NO_WINDOW = 0x08000000;
        var si = new STARTUPINFOW { cb = (uint)Marshal.SizeOf<STARTUPINFOW>() };
        if (!CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, false, CREATE_BREAKAWAY_FROM_JOB | DETACHED_PROCESS | CREATE_NO_WINDOW, IntPtr.Zero, Environment.SystemDirectory, ref si, out var pi))
        {
            var err = Marshal.GetLastWin32Error();
            return (null, err == 5 ? "the service's job object forbids breakaway (ERROR_ACCESS_DENIED); the installer would die with the service" : $"CreateProcess failed: Win32 error {err}");
        }
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
        log($"update: installer process {pi.dwProcessId} created outside the service's job (breakaway, detached)");
        return ((int)pi.dwProcessId, "ok");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFOW { public uint cb; public IntPtr lpReserved, lpDesktop, lpTitle; public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public ushort wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? applicationName, string commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION processInformation);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
}
