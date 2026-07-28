using System.Diagnostics;
using System.Security.Principal;
using Microsoft.UI.Xaml;

namespace AppTun.WinUI.Services;

internal sealed class WindowsPrivilegeService : IPrivilegeService
{
    private readonly string _workingDirectory;

    public WindowsPrivilegeService(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _workingDirectory = Path.GetFullPath(workingDirectory);
    }

    public bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public void RestartElevated()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("The application executable path is unavailable.");
        Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = _workingDirectory
        });
        Application.Current.Exit();
    }
}
