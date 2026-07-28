using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AppTun.Core.Driver;

internal static class WindowsDriverService
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStop = 0x0020;
    private const uint Delete = 0x00010000;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ScStatusProcessInfo = 0;
    private const uint ServiceStopped = 1;
    private const uint ServiceStopPending = 3;
    private const int ErrorServiceMarkedForDelete = 1072;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceNotActive = 1062;

    public static bool IsRegistered(string serviceName)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var manager = OpenSCManager(null, null, ScManagerConnect); if (manager == IntPtr.Zero) throw LastError("open the Windows service manager");
        try
        {
            var service = OpenService(manager, serviceName, ServiceQueryStatus);
            if (service != IntPtr.Zero) { CloseServiceHandle(service); return true; }
            var error = Marshal.GetLastWin32Error(); if (error is ErrorServiceDoesNotExist or ErrorServiceMarkedForDelete) return false;
            throw Error("query the AppTun driver service", error);
        }
        finally { CloseServiceHandle(manager); }
    }

    public static async Task StopAndDeleteAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var deadline = DateTime.UtcNow + timeout; var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) throw LastError("open the Windows service manager");
        try
        {
            var service = OpenService(manager, serviceName, ServiceQueryStatus | ServiceStop | Delete);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist) return;
                if (error == ErrorServiceMarkedForDelete) { await WaitUntilDeletedAsync(manager, serviceName, deadline, cancellationToken).ConfigureAwait(false); return; }
                throw Error("open the AppTun driver service", error);
            }
            try
            {
                await StopServiceAsync(service, deadline, cancellationToken).ConfigureAwait(false);
                if (!DeleteService(service))
                {
                    var error = Marshal.GetLastWin32Error(); if (error is not ErrorServiceMarkedForDelete and not ErrorServiceDoesNotExist) throw Error("delete the AppTun driver service", error);
                }
            }
            finally { CloseServiceHandle(service); }

            await WaitUntilDeletedAsync(manager, serviceName, deadline, cancellationToken).ConfigureAwait(false);
        }
        finally { CloseServiceHandle(manager); }
    }

    public static async Task StopAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var deadline = DateTime.UtcNow + timeout; var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) throw LastError("open the Windows service manager");
        try
        {
            var service = OpenService(manager, serviceName, ServiceQueryStatus | ServiceStop);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist) return;
                if (error == ErrorServiceMarkedForDelete) { await WaitUntilDeletedAsync(manager, serviceName, deadline, cancellationToken).ConfigureAwait(false); return; }
                throw Error("open the AppTun driver service", error);
            }
            try { await StopServiceAsync(service, deadline, cancellationToken).ConfigureAwait(false); }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public static async Task WaitUntilDeletedAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) throw LastError("open the Windows service manager");
        try { await WaitUntilDeletedAsync(manager, serviceName, DateTime.UtcNow + timeout, cancellationToken).ConfigureAwait(false); }
        finally { CloseServiceHandle(manager); }
    }

    private static async Task WaitUntilDeletedAsync(IntPtr manager, string serviceName, DateTime deadline, CancellationToken cancellationToken)
    {
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var probe = OpenService(manager, serviceName, ServiceQueryStatus);
            if (probe == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist) return;
                if (error == ErrorServiceMarkedForDelete) { await Task.Delay(100, cancellationToken).ConfigureAwait(false); continue; }
                throw Error("confirm removal of the AppTun driver service", error);
            }
            CloseServiceHandle(probe);
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("The AppTun driver service remained registered after the cleanup timeout.");
    }

    private static async Task StopServiceAsync(IntPtr service, DateTime deadline, CancellationToken cancellationToken)
    {
        var status = QueryStatus(service);
        if (status.CurrentState == ServiceStopped) return;
        if (status.CurrentState != ServiceStopPending && !ControlService(service, ServiceControlStop, out _))
        {
            var error = Marshal.GetLastWin32Error(); if (error != ErrorServiceNotActive) throw Error("stop the AppTun driver service", error);
        }
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested(); status = QueryStatus(service); if (status.CurrentState == ServiceStopped) return; await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("The AppTun driver service did not stop before the cleanup timeout.");
    }

    private static ServiceStatusProcess QueryStatus(IntPtr service)
    {
        if (!QueryServiceStatusEx(service, ScStatusProcessInfo, out var status, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _)) throw LastError("query the AppTun driver service");
        return status;
    }

    private static Win32Exception LastError(string operation) => Error(operation, Marshal.GetLastWin32Error());
    private static Win32Exception Error(string operation, int error) => new(error, $"Could not {operation} (Windows error {error}).");

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenService(IntPtr manager, string serviceName, uint desiredAccess);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatusEx(IntPtr service, uint infoLevel, out ServiceStatusProcess status, uint bufferSize, out uint bytesNeeded);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DeleteService(IntPtr service);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr handle);
}
