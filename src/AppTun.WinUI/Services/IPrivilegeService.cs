namespace AppTun.WinUI.Services;

internal interface IPrivilegeService
{
    bool IsAdministrator { get; }
    void RestartElevated();
}
