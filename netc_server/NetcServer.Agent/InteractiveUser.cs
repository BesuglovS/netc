using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace NetcServer.Agent;

/// <summary>
/// Контекст активного интерактивного пользователя (ученика) для агента, запущенного от SYSTEM
/// в сессии ученика. Профильные пути и HKCU берутся у пользователя сессии, а не у SYSTEM.
/// </summary>
public static class InteractiveUser
{
    private const uint TOKEN_QUERY = 0x0008;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int TokenUser = 1;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenImpersonation = 2;
    private const int WTSUserName = 5;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001;

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingTokenHandle, uint desiredAccess,
        IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newTokenHandle);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr tokenHandle);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass,
        out IntPtr buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserProfileDirectoryW(IntPtr token, StringBuilder profileDir, ref int size);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? applicationName,
        StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ImpersonateLoggedOnUser(IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool RevertToSelf();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr readPipe, out IntPtr writePipe,
        ref SECURITY_ATTRIBUTES pipeAttributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        ref SECURITY_ATTRIBUTES securityAttributes, uint creationDisposition, uint flagsAndAttributes,
        IntPtr templateFile);

    private sealed class UserInfo
    {
        public string Sid = "";
        public string UserName = "";
        public string ProfileDirectory = "";
        public string LocalAppData = "";
        public string RoamingAppData = "";
    }

    private static readonly Lazy<bool> SystemContext = new(DetectSystemContext);
    private static readonly Lazy<UserInfo> Info = new(Resolve);

    public static bool IsSystemContext => SystemContext.Value;
    public static string Sid => Info.Value.Sid;
    public static string UserName => Info.Value.UserName;
    public static string ProfileDirectory => Info.Value.ProfileDirectory;
    public static string LocalAppData => Info.Value.LocalAppData;
    public static string RoamingAppData => Info.Value.RoamingAppData;
    public static string StartupDirectory =>
        Path.Combine(RoamingAppData, @"Microsoft\Windows\Start Menu\Programs\Startup");
    public static string LocalTemp => Path.Combine(LocalAppData, "Temp");

    private static bool DetectSystemContext()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
        }
        catch { return false; }
    }

    private static uint GetTargetSessionId()
    {
        try
        {
            int current = Process.GetCurrentProcess().SessionId;
            if (current > 0) return (uint)current;
        }
        catch { }
        uint active = WTSGetActiveConsoleSessionId();
        return active == 0xFFFFFFFF ? 0 : active;
    }

    private static string GetSidFromToken(IntPtr token)
    {
        try
        {
            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out int needed);
            if (needed <= 0) return "";
            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, TokenUser, buffer, needed, out _)) return "";
                IntPtr sidPtr = Marshal.ReadIntPtr(buffer);
                if (sidPtr == IntPtr.Zero) return "";
                return new SecurityIdentifier(sidPtr).Value;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch { return ""; }
    }

    private static string GetProfileFromToken(IntPtr token, string sid)
    {
        try
        {
            int size = 1024;
            var sb = new StringBuilder(size);
            if (GetUserProfileDirectoryW(token, sb, ref size) && sb.Length > 0)
                return sb.ToString();
            if (size > 1024)
            {
                sb = new StringBuilder(size);
                if (GetUserProfileDirectoryW(token, sb, ref size) && sb.Length > 0)
                    return sb.ToString();
            }
        }
        catch { }

        try
        {
            if (!string.IsNullOrEmpty(sid))
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
                if (key?.GetValue("ProfileImagePath") is string path && !string.IsNullOrWhiteSpace(path))
                    return Environment.ExpandEnvironmentVariables(path);
            }
        }
        catch { }
        return "";
    }

    private static string GetSessionUserName(uint sessionId)
    {
        try
        {
            if (WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTSUserName,
                    out IntPtr buf, out _) && buf != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(buf) ?? ""; }
                finally { WTSFreeMemory(buf); }
            }
        }
        catch { }
        return "";
    }

    private static UserInfo Resolve()
    {
        if (!IsSystemContext)
        {
            string sid = "";
            try { using var id = WindowsIdentity.GetCurrent(); sid = id.User?.Value ?? ""; } catch { }
            return new UserInfo
            {
                Sid = sid,
                UserName = Environment.UserName,
                ProfileDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            };
        }

        uint session = GetTargetSessionId();
        if (session != 0 && WTSQueryUserToken(session, out IntPtr token))
        {
            try
            {
                string sid = GetSidFromToken(token);
                string profile = GetProfileFromToken(token, sid);
                string user = GetSessionUserName(session);
                if (string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(sid))
                {
                    try { user = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value.Split('\\').Last(); }
                    catch { }
                }
                if (!string.IsNullOrWhiteSpace(sid) && !string.IsNullOrWhiteSpace(profile))
                {
                    return new UserInfo
                    {
                        Sid = sid,
                        UserName = string.IsNullOrWhiteSpace(user) ? Environment.UserName : user,
                        ProfileDirectory = profile,
                        LocalAppData = Path.Combine(profile, "AppData", "Local"),
                        RoamingAppData = Path.Combine(profile, "AppData", "Roaming")
                    };
                }
            }
            finally { CloseHandle(token); }
        }

        // Резерв: если токен сессии недоступен, используем текущий профиль.
        return new UserInfo
        {
            Sid = "",
            UserName = Environment.UserName,
            ProfileDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        };
    }

    public static RegistryKey? OpenCurrentUserSubKey(string subKey, bool writable)
    {
        string sub = (subKey ?? "").TrimStart('\\');
        if (!IsSystemContext)
        {
            try { return Registry.CurrentUser.OpenSubKey(sub, writable); }
            catch { return null; }
        }
        try
        {
            string sid = Sid;
            if (string.IsNullOrWhiteSpace(sid)) return null;
            return Registry.Users.OpenSubKey(sid + (sub.Length > 0 ? "\\" + sub : ""), writable);
        }
        catch { return null; }
    }

    public static RegistryKey? CreateCurrentUserSubKey(string subKey)
    {
        string sub = (subKey ?? "").TrimStart('\\');
        if (!IsSystemContext)
        {
            try { return Registry.CurrentUser.CreateSubKey(sub); }
            catch { return null; }
        }
        try
        {
            string sid = Sid;
            if (string.IsNullOrWhiteSpace(sid)) return null;
            return Registry.Users.CreateSubKey(sid + (sub.Length > 0 ? "\\" + sub : ""));
        }
        catch { return null; }
    }

    public static T RunImpersonated<T>(Func<T> action)
    {
        if (!IsSystemContext) return action();
        uint session = GetTargetSessionId();
        if (session == 0 || !WTSQueryUserToken(session, out IntPtr token)) return action();
        IntPtr imp = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation,
                    TokenImpersonation, out imp))
                return action();
            if (!ImpersonateLoggedOnUser(imp)) return action();
            try { return action(); }
            finally { RevertToSelf(); }
        }
        catch { return action(); }
        finally
        {
            if (imp != IntPtr.Zero) CloseHandle(imp);
            CloseHandle(token);
        }
    }

    public static void RunImpersonated(Action action) => RunImpersonated<object?>(() => { action(); return null; });

    private static string BuildCommandLine(string fileName, IEnumerable<string>? arguments)
    {
        var sb = new StringBuilder();
        sb.Append(QuoteArg(fileName));
        if (arguments is not null)
        {
            foreach (string arg in arguments)
            {
                sb.Append(' ');
                sb.Append(QuoteArg(arg));
            }
        }
        return sb.ToString();
    }

    private static string QuoteArg(string? arg)
    {
        arg ??= "";
        if (arg.Length == 0) return "\"\"";
        if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') backslashes++;
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static bool OpenInteractiveUserToken(out IntPtr token)
    {
        token = IntPtr.Zero;
        uint session = GetTargetSessionId();
        if (session == 0) return false;
        try { return WTSQueryUserToken(session, out token); }
        catch { return false; }
    }

    /// <summary>Запуск процесса в сессии ученика от его имени (браузер и т.п.).</summary>
    public static Process? StartProcess(string fileName, IEnumerable<string>? arguments = null, string? workingDirectory = null)
    {
        if (!IsSystemContext)
        {
            var psi = new ProcessStartInfo { FileName = fileName, UseShellExecute = false };
            if (arguments is not null)
                foreach (string a in arguments) psi.ArgumentList.Add(a);
            if (!string.IsNullOrWhiteSpace(workingDirectory)) psi.WorkingDirectory = workingDirectory;
            return Process.Start(psi);
        }

        if (!OpenInteractiveUserToken(out IntPtr userToken)) return null;
        IntPtr env = IntPtr.Zero;
        try
        {
            bool haveEnv = CreateEnvironmentBlock(out env, userToken, false);
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = (int)STARTF_USESHOWWINDOW,
                wShowWindow = 1
            };
            string cwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? workingDirectory : AppContext.BaseDirectory;
            string line = BuildCommandLine(fileName, arguments);
            bool ok = CreateProcessAsUserW(userToken, fileName, new StringBuilder(line), IntPtr.Zero,
                IntPtr.Zero, false, CREATE_UNICODE_ENVIRONMENT, haveEnv ? env : IntPtr.Zero, cwd,
                ref si, out PROCESS_INFORMATION pi);
            if (!ok) return null;
            try { return Process.GetProcessById(pi.dwProcessId); }
            catch { return null; }
            finally { CloseHandle(pi.hThread); CloseHandle(pi.hProcess); }
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(userToken);
        }
    }

    public sealed record ProcessRunResult(bool Ok, int ExitCode, string StdOut, string StdErr, bool TimedOut, string Error);

    /// <summary>Запуск консольного процесса от имени ученика с перехватом stdout/stderr.</summary>
    public static async Task<ProcessRunResult> RunProcessAsync(string fileName, IReadOnlyList<string> arguments,
        string? workingDirectory, int timeoutMs, CancellationToken ct)
    {
        if (!IsSystemContext)
        {
            return await RunProcessCurrentUserAsync(fileName, arguments, workingDirectory, timeoutMs, ct).ConfigureAwait(false);
        }

        IntPtr userToken = IntPtr.Zero;
        IntPtr env = IntPtr.Zero;
        IntPtr outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        IntPtr errRead = IntPtr.Zero, errWrite = IntPtr.Zero;
        IntPtr nul = IntPtr.Zero;
        try
        {
            if (!OpenInteractiveUserToken(out userToken))
                return new ProcessRunResult(false, -1, "", "", false, "нет токена сессии ученика");

            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true
            };
            if (!CreatePipe(out outRead, out outWrite, ref sa, 0) ||
                !CreatePipe(out errRead, out errWrite, ref sa, 0))
                return new ProcessRunResult(false, -1, "", "", false, "CreatePipe: " + Marshal.GetLastWin32Error());

            SetHandleInformation(outRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(errRead, HANDLE_FLAG_INHERIT, 0);
            nul = CreateFileW("NUL", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, ref sa, OPEN_EXISTING, 0, IntPtr.Zero);

            bool haveEnv = CreateEnvironmentBlock(out env, userToken, false);
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = (int)(STARTF_USESHOWWINDOW | STARTF_USESTDHANDLES),
                wShowWindow = 0,
                hStdInput = nul == IntPtr.Zero || nul == new IntPtr(-1) ? IntPtr.Zero : nul,
                hStdOutput = outWrite,
                hStdError = errWrite
            };
            string cwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? workingDirectory : AppContext.BaseDirectory;
            string line = BuildCommandLine(fileName, arguments);
            bool ok = CreateProcessAsUserW(userToken, fileName, new StringBuilder(line), IntPtr.Zero,
                IntPtr.Zero, true, CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
                haveEnv ? env : IntPtr.Zero, cwd, ref si, out PROCESS_INFORMATION pi);
            if (!ok)
                return new ProcessRunResult(false, -1, "", "", false,
                    "CreateProcessAsUser: " + Marshal.GetLastWin32Error());

            CloseHandle(pi.hThread);
            IntPtr hProcessRaw = pi.hProcess;
            CloseHandle(outWrite); outWrite = IntPtr.Zero;
            CloseHandle(errWrite); errWrite = IntPtr.Zero;
            if (nul != IntPtr.Zero) { CloseHandle(nul); nul = IntPtr.Zero; }

            Process? proc = null;
            try { proc = Process.GetProcessById(pi.dwProcessId); } catch { }

            var outSafe = new Microsoft.Win32.SafeHandles.SafeFileHandle(outRead, ownsHandle: true);
            outRead = IntPtr.Zero;
            var errSafe = new Microsoft.Win32.SafeHandles.SafeFileHandle(errRead, ownsHandle: true);
            errRead = IntPtr.Zero;

            using var outStream = new FileStream(outSafe, FileAccess.Read, 4096, isAsync: false);
            using var errStream = new FileStream(errSafe, FileAccess.Read, 4096, isAsync: false);
            using var outReader = new StreamReader(outStream, Encoding.UTF8);
            using var errReader = new StreamReader(errStream, Encoding.UTF8);

            Task<string> outTask = outReader.ReadToEndAsync();
            Task<string> errTask = errReader.ReadToEndAsync();

            bool timedOut = false;
            int exitCode = -1;
            if (proc is not null)
            {
                using (proc)
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(Math.Max(1, timeoutMs));
                    try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        timedOut = !ct.IsCancellationRequested;
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
                    }
                    try { exitCode = proc.ExitCode; } catch { }
                }
            }
            else
            {
                // Процесс уже завершился до открытия объекта Process.
                try { WaitForSingleObject(hProcessRaw, (uint)Math.Max(1, timeoutMs)); } catch { }
                if (GetExitCodeProcess(hProcessRaw, out uint code)) exitCode = unchecked((int)code);
                timedOut = false;
            }
            if (hProcessRaw != IntPtr.Zero) CloseHandle(hProcessRaw);

            string so = "", se = "";
            try { so = await outTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            try { se = await errTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            return new ProcessRunResult(true, exitCode, so, se, timedOut, timedOut ? "timeout" : "");
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(false, -1, "", "", false, ex.Message);
        }
        finally
        {
            if (outRead != IntPtr.Zero) CloseHandle(outRead);
            if (outWrite != IntPtr.Zero) CloseHandle(outWrite);
            if (errRead != IntPtr.Zero) CloseHandle(errRead);
            if (errWrite != IntPtr.Zero) CloseHandle(errWrite);
            if (nul != IntPtr.Zero) CloseHandle(nul);
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    private static async Task<ProcessRunResult> RunProcessCurrentUserAsync(string fileName,
        IReadOnlyList<string> arguments, string? workingDirectory, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string a in arguments) psi.ArgumentList.Add(a);
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
                psi.WorkingDirectory = workingDirectory;
            using var p = new Process { StartInfo = psi };
            if (!p.Start()) return new ProcessRunResult(false, -1, "", "", false, "не удалось запустить процесс");
            Task<string> soTask = p.StandardOutput.ReadToEndAsync();
            Task<string> seTask = p.StandardError.ReadToEndAsync();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Max(1, timeoutMs));
            bool timedOut = false;
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                try { p.Kill(entireProcessTree: true); } catch { }
            }
            string so = "", se = "";
            try { so = await soTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
            try { se = await seTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
            int code = -1; try { code = p.ExitCode; } catch { }
            return new ProcessRunResult(true, code, so, se, timedOut, timedOut ? "timeout" : "");
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(false, -1, "", "", false, ex.Message);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }
}
