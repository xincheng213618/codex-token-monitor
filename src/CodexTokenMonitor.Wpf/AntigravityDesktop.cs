using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace CodexTokenMonitor;

internal sealed class AntigravityDesktop : IAntigravityDesktop
{
    private const string ExecutableName = "Antigravity.exe";
    private const string ProcessName = "Antigravity";
    private const uint TokenQuery = 0x0008;
    private const uint DetachedProcess = 0x00000008;
    private const uint CloseWindowMessage = 0x0010;
    private static readonly string[] OtherClientNames =
        ["agy", "Antigravity IDE", "language_server", "language_server_windows_x64", "language_server_windows_arm64"];
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ForcedShutdownTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ShutdownPollInterval = TimeSpan.FromMilliseconds(400);

    private readonly int sessionId;
    private readonly SecurityIdentifier user;
    private readonly string backendPath;

    private AntigravityDesktop(string executablePath, int sessionId, SecurityIdentifier user)
    {
        ExecutablePath = executablePath;
        this.sessionId = sessionId;
        this.user = user;
        backendPath = GetBackendPath(executablePath);
    }

    public string ExecutablePath { get; }
    public bool IsRunning => ReadDesktopProcesses(sessionId, user).Contains(ExecutablePath);

    // This is a last-login hint, not a credential. Ignore it when the desktop is closed.
    public static string? ReadLoginHint()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } sid || ReadDesktopProcesses(process.SessionId, sid).Count == 0)
                return null;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Antigravity", "app_storage.json");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadLoginHint(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    internal static string? ReadLoginHint(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("agy.onboarding.lastLoginUsername", out var email) &&
            email.ValueKind == JsonValueKind.String ? GeminiCliQuotaReader.NormalizeEmail(email.GetString()) : null;
    }

    public static AntigravityDesktop Find()
    {
        using var currentProcess = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
        var session = currentProcess.SessionId;
        var running = ReadDesktopProcesses(session, user).Where(IsDesktopInstallation).ToArray();
        if (running.Length > 1)
            throw new InvalidOperationException("检测到多个 Antigravity 桌面版安装正在运行，请只保留要切换的实例。");

        var installed = running.FirstOrDefault() ?? new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Antigravity", ExecutableName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Antigravity", ExecutableName),
        }.FirstOrDefault(IsDesktopInstallation);

        return installed is not null
            ? new AntigravityDesktop(installed, session, user)
            : throw new InvalidOperationException("找不到 Antigravity 桌面版，请打开 Antigravity 后重试。");
    }

    public async Task StopAsync()
    {
        CheckForOtherClients();
        CheckForOtherDesktopInstances();

        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < ShutdownTimeout && (IsRunning || IsDesktopBackendRunning()))
        {
            ReadClientProcesses(ProcessName, sessionId, user, ExecutablePath, RequestWindowClose);
            await Task.Delay(ShutdownPollInterval).ConfigureAwait(false);
        }

        if (IsRunning || IsDesktopBackendRunning())
            await StopRemainingProcessesAsync().ConfigureAwait(false);

        EnsureStopped();
    }

    private async Task StopRemainingProcessesAsync()
    {
        if (!IsDesktopInstallation(ExecutablePath))
            throw new InvalidOperationException("Antigravity 安装已变化，请完全退出后重试。");

        var elapsed = Stopwatch.StartNew();
        while (IsRunning || IsDesktopBackendRunning())
        {
            if (elapsed.Elapsed >= ForcedShutdownTimeout)
                throw new InvalidOperationException("未能关闭 Antigravity。请从系统托盘完全退出后重试。");

            CheckForOtherClients();
            CheckForOtherDesktopInstances();
            ReadClientProcesses(ProcessName, sessionId, user, ExecutablePath, static process => process.Kill());

            // Stop the desktop first so it cannot start another backend during shutdown.
            if (!IsRunning)
                ReadClientProcesses("language_server", sessionId, user, backendPath, static process => process.Kill());

            await Task.Delay(ShutdownPollInterval).ConfigureAwait(false);
        }
    }

    private static void RequestWindowClose(Process process)
    {
        if (process.CloseMainWindow()) return;

        // A native Electron modal can disable the main window. Close the app's dialog first.
        var processId = (uint)process.Id;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != processId || !IsWindowVisible(window)) return true;

            var windowClass = new StringBuilder(16);
            if (GetClassName(window, windowClass, windowClass.Capacity) > 0 && windowClass.ToString() == "#32770")
                PostMessage(window, CloseWindowMessage, UIntPtr.Zero, IntPtr.Zero);

            return true;
        }, IntPtr.Zero);
    }

    public void EnsureStopped()
    {
        if (ReadDesktopProcesses(sessionId, user).Count > 0 || IsDesktopBackendRunning())
            throw new InvalidOperationException("Antigravity 仍在运行，请完全退出后重试。");

        CheckForOtherClients();
    }

    public void Start()
    {
        if (!IsDesktopInstallation(ExecutablePath))
            throw new InvalidOperationException("Antigravity 安装路径已变更，请手动打开 Antigravity。");

        // Electron keeps logging after the monitor or its launcher's console has exited.
        // Start without inheriting the parent's standard handles or console.
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(ExecutablePath, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, false, DetachedProcess,
                IntPtr.Zero, Path.GetDirectoryName(ExecutablePath)!, ref startup, out var process))
            throw new InvalidOperationException("无法重新打开 Antigravity，请手动启动。");
        CloseHandle(process.Thread);
        CloseHandle(process.Process);
    }

    private bool IsDesktopBackendRunning() =>
        ReadClientProcesses("language_server", sessionId, user).Contains(backendPath);

    private void CheckForOtherDesktopInstances()
    {
        if (ReadDesktopProcesses(sessionId, user).Any(path => !Matches(path, ExecutablePath)))
            throw new InvalidOperationException("请退出其他 Antigravity 实例后再切换账号。");
    }

    private void CheckForOtherClients()
    {
        foreach (var name in OtherClientNames)
        {
            var instances = ReadClientProcesses(name, sessionId, user);
            var competing = name.StartsWith("language_server", StringComparison.Ordinal)
                ? instances.Any(path => !Matches(path, backendPath) && IsAntigravityBackend(path))
                : instances.Count > 0;

            if (competing)
                throw new InvalidOperationException("请先退出 Antigravity CLI、IDE 或使用 Antigravity 的其他客户端，再切换桌面版账号。");
        }
    }

    private static HashSet<string> ReadDesktopProcesses(int session, SecurityIdentifier user) =>
        ReadClientProcesses(ProcessName, session, user);

    private static HashSet<string> ReadClientProcesses(
        string name,
        int session,
        SecurityIdentifier user,
        string? targetPath = null,
        Action<Process>? operation = null)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != session || !IsOwnedBy(process, user))
                        continue;

                    var path = process.MainModule?.FileName;
                    if (path is null)
                        throw new Win32Exception();

                    paths.Add(path);
                    if (targetPath is not null && Matches(path, targetPath))
                        operation?.Invoke(process);
                }
                catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && process.HasExited)
                {
                    // The process ended between enumeration and inspection.
                }
                catch (Exception error) when (error is Win32Exception or System.Security.SecurityException)
                {
                    throw new InvalidOperationException("无法检查 Antigravity 进程，请完全退出相关客户端后重试。");
                }
            }
        }

        return paths;
    }

    private static bool IsOwnedBy(Process process, SecurityIdentifier user)
    {
        if (!OpenProcessToken(process.SafeHandle, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User is { } owner && user.Equals(owner);
    }

    private static bool IsAntigravityBackend(string path) =>
        path.Contains("antigravity", StringComparison.OrdinalIgnoreCase) ||
        path.Contains(".gemini", StringComparison.OrdinalIgnoreCase);

    private static bool IsDesktopInstallation(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Matches(Path.GetFileName(path), ExecutableName) ||
            !File.Exists(path) || !File.Exists(GetBackendPath(path)))
            return false;

        try
        {
            var product = FileVersionInfo.GetVersionInfo(path);
            return Matches(product.ProductName, "Antigravity") &&
                   (Matches(product.CompanyName, "Google") || Matches(product.CompanyName, "Google LLC"));
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static string GetBackendPath(string executablePath) =>
        Path.Combine(Path.GetDirectoryName(executablePath)!, "resources", "bin", "language_server.exe");

    private static bool Matches(string? left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort ReservedSize;
        public IntPtr ReservedBuffer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, IntPtr commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags,
        IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool WindowEnumerator(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowEnumerator callback, IntPtr parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
}
