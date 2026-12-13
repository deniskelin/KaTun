using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AppTun.Core.Configuration;
using AppTun.Core.Runtime;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AppTun.WinUI.Services;

internal sealed class WindowsTerminalProcessTreeService : ITerminalProcessTreeService
{
    private const uint CreateNewConsole = 0x00000010;
    private const uint CreateSuspended = 0x00000004;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int JobObjectBasicAccountingInformationClass = 1;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessTerminate = 0x0001;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, TerminalJobSession> _sessions = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;

    public int ActiveSessionCount
    {
        get { lock (_gate) return _sessions.Count; }
    }

    public bool IsWindowsTerminalAvailable => ResolveWindowsTerminalPath() is not null;
    public event EventHandler<int>? ActiveSessionCountChanged;

    public bool IsShellAvailable(TerminalShellKind shell) => ResolveShellPath(shell) is not null;

    public bool TryGetServerId(uint processId, out Guid serverId)
    {
        serverId = Guid.Empty;
        if (processId == 0) return false;
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid) return false;

        lock (_gate)
        {
            foreach (var session in _sessions.Values)
            {
                if (session.Job.IsInvalid ||
                    !IsProcessInJob(process, session.Job, out var isMember) ||
                    !isMember)
                    continue;
                serverId = session.ServerId;
                return true;
            }
        }
        return false;
    }

    public async Task<TerminalOpenMode> LaunchAsync(TerminalLaunchRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var executable = ResolveShellPath(request.Shell)
            ?? throw new FileNotFoundException("The selected terminal shell is not installed.");

        if (request.OpenMode == TerminalOpenMode.WindowsTerminal &&
            IsWindowsTerminalAvailable &&
            ResolveShellPath(TerminalShellKind.WindowsPowerShell) is not null)
        {
            try
            {
                await LaunchWithWindowsTerminalAsync(request, executable, cancellationToken).ConfigureAwait(false);
                return TerminalOpenMode.WindowsTerminal;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                throw;
            }
            catch
            {
                // Fall back to the system default console when Windows Terminal cannot host the session.
            }
        }

        LaunchWithSystemDefault(request, executable);
        return TerminalOpenMode.SystemDefault;
    }

    private void LaunchWithSystemDefault(TerminalLaunchRequest request, string executable)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw Win32("create a terminal Job Object");
        var sessionId = Guid.NewGuid();
        var session = new TerminalJobSession(sessionId, request.ServerId, job);
        try
        {
            ConfigureJob(job);
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            var commandLine = new StringBuilder(BuildCommandLine(executable, request.Shell));
            if (!CreateProcess(
                    executable,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CreateNewConsole | CreateSuspended,
                    IntPtr.Zero,
                    null,
                    ref startup,
                    out var processInfo))
                throw Win32("start the proxy terminal");

            using var process = new SafeFileHandle(processInfo.Process, true);
            using var thread = new SafeFileHandle(processInfo.Thread, true);
            if (!AssignProcessToJobObject(job, process))
                throw Win32("assign the proxy terminal to its process tree");

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _sessions.Add(sessionId, session);
            }
            RaiseCountChanged();

            if (ResumeThread(thread) == uint.MaxValue)
                throw Win32("resume the proxy terminal");
            session.MonitorTask = MonitorSessionAsync(session, _disposeCts.Token);
        }
        catch
        {
            var removed = false;
            lock (_gate) removed = _sessions.Remove(sessionId);
            try { if (!job.IsInvalid) TerminateJobObject(job, 1); } catch { }
            job.Dispose();
            if (removed) RaiseCountChanged();
            throw;
        }
    }

    private async Task LaunchWithWindowsTerminalAsync(
        TerminalLaunchRequest request,
        string shellPath,
        CancellationToken cancellationToken)
    {
        var windowsTerminal = ResolveWindowsTerminalPath()
            ?? throw new FileNotFoundException(
                "Windows Terminal is not installed or its command alias is unavailable.");
        var bootstrap = ResolveShellPath(TerminalShellKind.WindowsPowerShell)
            ?? throw new FileNotFoundException("Windows PowerShell is required to initialize Windows Terminal.");
        var pipeName = $"apptun-terminal-{Guid.NewGuid():N}";
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw Win32("create a terminal Job Object");
        var sessionId = Guid.NewGuid();
        var session = new TerminalJobSession(sessionId, request.ServerId, job);
        var added = false;

        try
        {
            ConfigureJob(job);
            using var pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var encodedCommand = BuildWindowsTerminalBootstrapCommand(pipeName, token, shellPath, request.Shell);
            var startInfo = new ProcessStartInfo(windowsTerminal)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-w");
            startInfo.ArgumentList.Add("new");
            startInfo.ArgumentList.Add("new-tab");
            startInfo.ArgumentList.Add("--title");
            startInfo.ArgumentList.Add("AppTun Proxy");
            startInfo.ArgumentList.Add("--suppressApplicationTitle");
            var startingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(startingDirectory))
            {
                startInfo.ArgumentList.Add("--startingDirectory");
                startInfo.ArgumentList.Add(startingDirectory);
            }
            startInfo.ArgumentList.Add(bootstrap);
            startInfo.ArgumentList.Add("-NoLogo");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(encodedCommand);
            using var launcher = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows Terminal did not start.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, true, 1024, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };
                var suppliedToken = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (!TokensEqual(token, suppliedToken))
                    throw new InvalidDataException("Windows Terminal returned an invalid session token.");
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var bootstrapProcessId) ||
                    bootstrapProcessId == 0)
                    throw Win32("identify the Windows Terminal bootstrap process");
                using var bootstrapProcess = OpenProcess(
                    ProcessSetQuota | ProcessTerminate | ProcessQueryLimitedInformation,
                    false,
                    bootstrapProcessId);
                if (bootstrapProcess.IsInvalid)
                    throw Win32("open the Windows Terminal bootstrap process");
                if (!AssignProcessToJobObject(job, bootstrapProcess))
                    throw Win32("assign the Windows Terminal tab to its proxy process tree");

                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _sessions.Add(sessionId, session);
                    added = true;
                }
                RaiseCountChanged();
                await writer.WriteLineAsync("ASSIGNED".AsMemory(), timeout.Token).ConfigureAwait(false);
                session.MonitorTask = MonitorSessionAsync(session, _disposeCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Windows Terminal did not initialize the proxy tab in time.");
            }
        }
        catch
        {
            if (added)
            {
                lock (_gate) _sessions.Remove(sessionId);
                RaiseCountChanged();
            }
            try { if (!job.IsInvalid && !job.IsClosed) TerminateJobObject(job, 1); } catch { }
            job.Dispose();
            throw;
        }
    }

    private static string BuildWindowsTerminalBootstrapCommand(
        string pipeName,
        string token,
        string shellPath,
        TerminalShellKind shell)
    {
        var shellArguments = shell == TerminalShellKind.Cmd ? "" : " -NoLogo";
        var script =
            "$ErrorActionPreference='Stop';" +
            "$pipe=$null;" +
            "try{" +
            $"$pipe=[System.IO.Pipes.NamedPipeClientStream]::new('.','{EscapePowerShell(pipeName)}',[System.IO.Pipes.PipeDirection]::InOut,[System.IO.Pipes.PipeOptions]::None);" +
            "$pipe.Connect(8000);" +
            "$writer=[System.IO.StreamWriter]::new($pipe,[System.Text.UTF8Encoding]::new($false),1024,$true);$writer.AutoFlush=$true;" +
            "$reader=[System.IO.StreamReader]::new($pipe,[System.Text.Encoding]::UTF8,$true,1024,$true);" +
            $"$writer.WriteLine('{EscapePowerShell(token)}');" +
            "if($reader.ReadLine() -ne 'ASSIGNED'){throw 'AppTun rejected the terminal session.'}" +
            "}catch{[Console]::Error.WriteLine('[AppTun] '+$_.Exception.Message);Start-Sleep -Seconds 4;exit 1}" +
            "finally{if($null -ne $pipe){$pipe.Dispose()}};" +
            "$Host.UI.RawUI.WindowTitle='AppTun Proxy';" +
            "Write-Host '[AppTun Proxy] Only this tab and its child processes use the selected proxy.';" +
            $"& '{EscapePowerShell(shellPath)}'{shellArguments};" +
            "$exitCode=if($null -eq $LASTEXITCODE){0}else{$LASTEXITCODE};exit $exitCode;";
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    private static string EscapePowerShell(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static bool TokensEqual(string expected, string? supplied)
    {
        if (supplied is null) return false;
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        return expectedBytes.Length == suppliedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
    }

    public async Task CloseAllAsync(CancellationToken cancellationToken = default)
    {
        TerminalJobSession[] sessions;
        lock (_gate) sessions = _sessions.Values.ToArray();
        if (sessions.Length == 0) return;

        lock (_gate)
            foreach (var session in sessions) session.Closing = true;

        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.Job.IsInvalid && !session.Job.IsClosed && !TerminateJobObject(session.Job, 0))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 6) throw new Win32Exception(error, "Windows could not close a proxy terminal process tree.");
            }
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (sessions.Any(session => QueryActiveProcessCount(session.Job) > 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("One or more proxy terminal process trees did not close in time.");
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        var changed = false;
        lock (_gate)
        {
            foreach (var session in sessions)
            {
                if (!_sessions.Remove(session.Id)) continue;
                session.Job.Dispose();
                changed = true;
            }
        }
        if (changed) RaiseCountChanged();
    }

    private async Task MonitorSessionAsync(TerminalJobSession session, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && !session.Closing)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                if (session.Closing) return;
                if (QueryActiveProcessCount(session.Job) != 0) continue;
                var removed = false;
                lock (_gate)
                {
                    if (!session.Closing && _sessions.Remove(session.Id))
                    {
                        session.Job.Dispose();
                        removed = true;
                    }
                }
                if (removed) RaiseCountChanged();
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"Proxy terminal monitor failed: {ex}");
        }
    }

    private void RaiseCountChanged()
    {
        var count = ActiveSessionCount;
        var handlers = ActiveSessionCountChanged;
        if (handlers is null) return;
        foreach (EventHandler<int> handler in handlers.GetInvocationList())
            try { handler(this, count); } catch { }
    }

    private static void ConfigureJob(SafeFileHandle job)
    {
        var limits = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };
        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, buffer, (uint)size))
                throw Win32("configure the proxy terminal process tree");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static uint QueryActiveProcessCount(SafeFileHandle job)
    {
        if (job.IsInvalid || job.IsClosed) return 0;
        if (!QueryInformationJobObject(
                job,
                JobObjectBasicAccountingInformationClass,
                out JobObjectBasicAccountingInformationData information,
                (uint)Marshal.SizeOf<JobObjectBasicAccountingInformationData>(),
                IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 6) return 0;
            throw new Win32Exception(error, "Windows could not inspect a proxy terminal process tree.");
        }
        return information.ActiveProcesses;
    }

    private static string BuildCommandLine(string executable, TerminalShellKind shell)
    {
        const string title = "AppTun Proxy";
        const string banner = "[AppTun Proxy] Process-tree routing is active.";
        var arguments = shell switch
        {
            TerminalShellKind.Cmd => $"/K \"title {title} & echo {banner}\"",
            TerminalShellKind.WindowsPowerShell or TerminalShellKind.PowerShell7 =>
                $"-NoLogo -NoExit -Command \"$Host.UI.RawUI.WindowTitle = '{title}'; Write-Host '{banner}'\"",
            _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, "Choose one terminal shell.")
        };
        return $"\"{executable}\" {arguments}";
    }

    private static string? ResolveShellPath(TerminalShellKind shell)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var path = shell switch
        {
            TerminalShellKind.Cmd => Path.Combine(windows, "System32", "cmd.exe"),
            TerminalShellKind.WindowsPowerShell =>
                Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
            TerminalShellKind.PowerShell7 => ResolvePowerShell7Path(),
            _ => null
        };
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    private static string? ResolvePowerShell7Path()
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\pwsh.exe");
            if (key?.GetValue(null) is string registered && File.Exists(registered)) return registered;
        }
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var common = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
        if (File.Exists(common)) return common;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "pwsh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return null;
    }

    private static string? ResolveWindowsTerminalPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var alias = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
        if (File.Exists(alias)) return alias;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "wt.exe");
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return null;
    }

    private static Win32Exception Win32(string operation) =>
        new(Marshal.GetLastWin32Error(), $"Windows could not {operation}.");

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { await CloseAllAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { _disposeCts.Cancel(); _disposeCts.Dispose(); }
    }

    private sealed class TerminalJobSession(Guid id, Guid serverId, SafeFileHandle job)
    {
        public Guid Id { get; } = id;
        public Guid ServerId { get; } = serverId;
        public SafeFileHandle Job { get; } = job;
        public bool Closing { get; set; }
        public Task? MonitorTask { get; set; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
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
        public ushort Reserved2;
        public IntPtr Reserved2Pointer;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicAccountingInformationData
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job,
        int informationClass,
        IntPtr information,
        uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(
        SafeFileHandle process,
        SafeFileHandle job,
        [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        SafeFileHandle job,
        int informationClass,
        out JobObjectBasicAccountingInformationData information,
        uint informationLength,
        IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(
        SafePipeHandle pipe,
        out uint clientProcessId);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
}
