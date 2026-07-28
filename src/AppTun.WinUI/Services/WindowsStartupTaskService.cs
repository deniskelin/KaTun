using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AppTun.Core.Configuration;

namespace AppTun.WinUI.Services;

internal enum StartupTaskState
{
    Disabled,
    Enabled,
    NeedsRepair,
    Unavailable
}

internal sealed class WindowsStartupTaskService
{
    private const string AutoStartArgument = "--autostart";
    private const string ConfigureArgument = "--configure-startup";
    private readonly string _executablePath;
    private readonly string _workingDirectory;
    private readonly string _userSid;
    private readonly string _taskName;

    public WindowsStartupTaskService(string? installationDirectory = null)
    {
        _executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("The application executable path is unavailable.");
        _workingDirectory = Path.GetFullPath(
            installationDirectory ?? AppPaths.GetCurrentInstallationDirectory());
        using var identity = WindowsIdentity.GetCurrent();
        _userSid = identity.User?.Value
            ?? throw new InvalidOperationException("The current Windows user SID is unavailable.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_userSid)))[..12];
        _taskName = $"AppTun Startup {hash}";
    }

    public StartupTaskState GetState()
    {
        dynamic? service = null;
        dynamic? folder = null;
        dynamic? task = null;
        try
        {
            service = CreateScheduler();
            folder = service.GetFolder("\\");
            try { task = folder.GetTask(_taskName); }
            catch (Exception ex) when ((uint)ex.HResult == 0x80070002)
            {
                return StartupTaskState.Disabled;
            }
            dynamic definition = task.Definition;
            if (!definition.Settings.Enabled) return StartupTaskState.Disabled;
            dynamic actions = definition.Actions;
            if (actions.Count != 1) return StartupTaskState.NeedsRepair;
            dynamic action = actions.Item(1);
            var path = (string)action.Path;
            var arguments = ((string)action.Arguments).Trim();
            var workingDirectory = (string)action.WorkingDirectory;
            return File.Exists(_executablePath) &&
                   PathsEqual(path, _executablePath) &&
                   PathsEqual(workingDirectory, _workingDirectory) &&
                   string.Equals(arguments, AutoStartArgument, StringComparison.Ordinal)
                ? StartupTaskState.Enabled
                : StartupTaskState.NeedsRepair;
        }
        catch (Exception ex) when ((uint)ex.HResult == 0x80070002)
        {
            return StartupTaskState.Disabled;
        }
        catch
        {
            return StartupTaskState.Unavailable;
        }
        finally
        {
            ReleaseCom(task);
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    public async Task ConfigureAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (IsAdministrator)
        {
            ConfigureDirect(enabled, _userSid);
            return;
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo(_executablePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = _workingDirectory
            }
        };
        process.StartInfo.ArgumentList.Add(ConfigureArgument);
        process.StartInfo.ArgumentList.Add(enabled ? "enable" : "disable");
        process.StartInfo.ArgumentList.Add(_userSid);
        try
        {
            process.Start();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("The administrator permission request was canceled.", ex);
        }
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The elevated startup task helper failed.");
    }

    public static bool TryHandleElevatedCommand(string[] arguments, out int exitCode)
    {
        exitCode = 0;
        var index = Array.FindIndex(arguments, item =>
            string.Equals(item, ConfigureArgument, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        if (index + 2 >= arguments.Length)
        {
            exitCode = 2;
            return true;
        }

        try
        {
            var requestedSid = arguments[index + 2];
            using var identity = WindowsIdentity.GetCurrent();
            var currentSid = identity.User?.Value;
            var administrator = new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
            if (!administrator ||
                !string.Equals(currentSid, requestedSid, StringComparison.OrdinalIgnoreCase))
            {
                exitCode = 5;
                return true;
            }

            var service = new WindowsStartupTaskService();
            service.ConfigureDirect(
                string.Equals(arguments[index + 1], "enable", StringComparison.OrdinalIgnoreCase),
                requestedSid);
        }
        catch
        {
            exitCode = 1;
        }
        return true;
    }

    private void ConfigureDirect(bool enabled, string requestedSid)
    {
        dynamic? service = null;
        dynamic? folder = null;
        try
        {
            service = CreateScheduler();
            folder = service.GetFolder("\\");
            if (!enabled)
            {
                try { folder.DeleteTask(_taskName, 0); }
                catch (Exception ex) when ((uint)ex.HResult == 0x80070002) { }
                return;
            }

            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "Starts AppTun for the current user at Windows logon.";
            definition.Principal.UserId = requestedSid;
            definition.Principal.LogonType = 3;
            definition.Principal.RunLevel = 1;
            definition.Settings.Enabled = true;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            definition.Settings.MultipleInstances = 2;

            dynamic trigger = definition.Triggers.Create(9);
            trigger.UserId = requestedSid;
            trigger.Enabled = true;

            dynamic action = definition.Actions.Create(0);
            action.Path = _executablePath;
            action.Arguments = AutoStartArgument;
            action.WorkingDirectory = _workingDirectory;

            folder.RegisterTaskDefinition(_taskName, definition, 6, null, null, 3, null);
            ReleaseCom(action);
            ReleaseCom(trigger);
            ReleaseCom(definition);
        }
        finally
        {
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    private static dynamic CreateScheduler()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new PlatformNotSupportedException("Windows Task Scheduler is unavailable.");
        dynamic service = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Windows Task Scheduler could not be created.");
        service.Connect();
        return service;
    }

    private static bool PathsEqual(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}
