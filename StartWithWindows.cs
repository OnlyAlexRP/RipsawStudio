using Microsoft.Win32;
using Windows.ApplicationModel;

namespace RipsawStudio;

/// <summary>
/// Opening Ripsaw Studio when Windows starts. Windows holds this setting, not settings.json:
/// it can also be changed in Task Manager or Settings, so it is read back from there each time.
/// The Store build is an MSIX package, which cannot use the Run key: it declares a startup task
/// in its manifest instead, with the id below, and only the user can enable it, through this API.
/// </summary>
internal static class StartWithWindows
{
    public enum State { Off, On, TurnedOffInWindows }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Ripsaw Studio";
    public const string TaskId = "RipsawStudioStartup";   // AppxManifest: uap5:StartupTask TaskId
    private const string Argument = "--startup";

    /// <summary>This launch was Windows starting the app with the session, not the user opening it.</summary>
    public static bool LaunchedByIt()
    {
        if (Environment.GetCommandLineArgs().Contains(Argument)) return true;
        if (!UpdateChecker.IsStoreInstall) return false;
        try { return AppInstance.GetActivatedEventArgs()?.Kind == Windows.ApplicationModel.Activation.ActivationKind.StartupTask; }
        catch { return false; }
    }

    public static async Task<State> GetAsync()
    {
        if (UpdateChecker.IsStoreInstall) return Map((await StartupTask.GetAsync(TaskId)).State);
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        // An entry left by a copy in another folder does not start this one.
        return key?.GetValue(ValueName) is string command && command.Contains(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            ? State.On : State.Off;
    }

    public static async Task<State> SetAsync(bool on)
    {
        if (UpdateChecker.IsStoreInstall)
        {
            var task = await StartupTask.GetAsync(TaskId);
            if (on) return Map(await task.RequestEnableAsync());
            task.Disable();
            return Map(task.State);
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(ValueName, $"\"{Application.ExecutablePath}\" {Argument}");
        else key.DeleteValue(ValueName, false);
        return on ? State.On : State.Off;
    }

    private static State Map(StartupTaskState state) => state switch
    {
        StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy => State.On,
        StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy => State.TurnedOffInWindows,
        _ => State.Off,
    };
}
