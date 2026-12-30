using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DiscordQuestRunner;

internal static class Program
{
    // Options: --start begins straight away; --tray opens without a window; --quest <id> runs only that quest.
    [STAThread]
    private static void Main(string[] args)
    {
        // Started by the old version to replace it. No window is opened.
        if (args is [Updater.ApplyOption, var target, var oldProcessId, .. var restartArguments])
        {
            Updater.Apply(target, int.Parse(oldProcessId), restartArguments);
            return;
        }

        if (Updater.IsBeingApplied && !args.Contains(Updater.UpdatedOption) && !args.Contains(Updater.UndoneOption))
        {
            return;
        }

        using var mutex = new Mutex(true, "DiscordQuestRunner", out var isFirst);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "DiscordQuestRunner.Show");
        if (!isFirst)
        {
            showSignal.Set();
            return;
        }

        var questIndex = Array.IndexOf(args, "--quest");
        var questId = questIndex >= 0 && questIndex + 1 < args.Length && ulong.TryParse(args[questIndex + 1], out var id)
            ? id.ToString()
            : null;
        var inTray = args.Contains("--tray");

        // Drawing on the graphics card loads its driver, which uses several times more memory than the rest of the app.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow(questId);
        app.DispatcherUnhandledException += (_, e) =>
        {
            window.WriteLog($"Unexpected error: {e.Exception}");
            e.Handled = true;
        };
        app.Startup += async (_, _) =>
        {
            if (!inTray)
            {
                window.Show();
            }

            window.BeginUpdates(args.Contains(Updater.UpdatedOption), args.Contains(Updater.UndoneOption));
            await window.BeginAsync(args.Contains("--start"), inTray);
        };

        var registration = ThreadPool.RegisterWaitForSingleObject(
            showSignal, (_, _) => window.Dispatcher.BeginInvoke(window.ShowWindow), null, Timeout.Infinite, false);
        app.Run();
        registration.Unregister(null);
    }
}
