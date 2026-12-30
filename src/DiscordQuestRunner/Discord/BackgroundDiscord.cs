using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscordQuestRunner.Discord;

/// <summary>
/// A second, hidden session of the classic Discord app, with its own sign-in, next to the user's own Discord.
/// It runs from Discord's own folder: run from anywhere else, Discord's updater points the user's shortcuts there.
/// </summary>
internal sealed partial class BackgroundDiscord : IDisposable
{
    private const int HideWindow = 0;
    private const int ShowNormal = 1;

    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscordQuestRunner", "Discord");
    private static readonly string InstallFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");

    private readonly nint _job = CreateKillOnCloseJob();
    private Process? _process;
    private bool _shown;

    /// <summary>The debugging port of the running copy. A new free one is used each time.</summary>
    public int? Port { get; private set; }

    public bool IsRunning => _process is { HasExited: false };

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        Stop();
        var exe = FindExecutable()
            ?? throw new QuestStoppedException("This app needs the classic Discord app, which is not installed on this PC.");
        WriteSettings();

        var port = FindFreePort();
        var startInfo = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false };
        startInfo.Environment["DISCORD_USER_DATA_DIR"] = DataFolder;
        foreach (var argument in (string[])["--multi-instance", $"--user-data-dir={DataFolder}", $"--remote-debugging-port={port}", "--mute-audio", "--start-minimized"])
        {
            startInfo.ArgumentList.Add(argument);
        }

        _shown = false;
        _process = Process.Start(startInfo) ?? throw new IOException("The hidden copy of Discord did not start.");
        AssignProcessToJobObject(_job, _process.Handle);
        Port = port;
        _ = KeepHiddenAsync(_process);
    }

    /// <summary>Shows the window, for signing in or a captcha.</summary>
    public void Show()
    {
        _shown = true;
        foreach (var window in FindWindows(visible: false))
        {
            ShowWindow(window, ShowNormal);
            SetForegroundWindow(window);
        }
    }

    public void Hide()
    {
        _shown = false;
        HideWindows();
    }

    public void Stop()
    {
        Port = null;
        if (_process is null)
        {
            return;
        }

        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It has already closed.
        }

        _process.Dispose();
        _process = null;
    }

    /// <summary>Closes the copy and deletes its sign-in and everything else it has saved.</summary>
    public async Task DeleteDataAsync()
    {
        Stop();
        for (var i = 0; Directory.Exists(DataFolder); i++)
        {
            try
            {
                Directory.Delete(DataFolder, recursive: true);
            }
            catch (Exception e) when (i < 20 && e is IOException or UnauthorizedAccessException)
            {
                // Its files stay in use for a moment after it closes.
                await Task.Delay(250);
            }
        }
    }

    public void Dispose()
    {
        Stop();
        CloseHandle(_job);
    }

    /// <summary>Windows can appear at any point while Discord starts, so they are hidden as they come.</summary>
    private async Task KeepHiddenAsync(Process process)
    {
        while (_process == process && IsRunning)
        {
            if (!_shown)
            {
                HideWindows();
            }

            await Task.Delay(process.StartTime > DateTime.Now.AddSeconds(-30) ? 50 : 1000);
        }
    }

    private void HideWindows()
    {
        foreach (var window in FindWindows(visible: true))
        {
            ShowWindow(window, HideWindow);
        }
    }

    private List<nint> FindWindows(bool visible)
    {
        List<nint> windows = [];
        if (!IsRunning)
        {
            return windows;
        }

        var processId = (uint)_process!.Id;
        EnumWindows((window, parameter) =>
        {
            _ = GetWindowThreadProcessId(window, out var owner);
            if (owner == processId && IsWindowVisible(window) == visible && (visible || GetWindowTextLength(window) > 0) && IsMainWindow(window))
            {
                windows.Add(window);
            }

            return true;
        }, 0);
        return windows;
    }

    // Discord's hidden helper windows must stay hidden; its real ones use this class.
    private static unsafe bool IsMainWindow(nint window)
    {
        Span<char> name = stackalloc char[64];
        fixed (char* buffer = name)
        {
            var length = GetClassName(window, buffer, name.Length);
            return name[..length].SequenceEqual("Chrome_WidgetWin_1");
        }
    }

    /// <summary>Stops the copy from updating itself, starting with Windows or adding a second tray icon.</summary>
    private static void WriteSettings()
    {
        var path = Path.Combine(DataFolder, "discord", "settings.json");
        JsonObject settings;
        try
        {
            settings = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            settings = [];
        }

        settings["SKIP_HOST_UPDATE"] = true;
        settings["OPEN_ON_STARTUP"] = false;
        settings["MINIMIZE_TO_TRAY"] = false;
        settings["START_MINIMIZED"] = true;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, settings.ToJsonString());
    }

    private static string? FindExecutable() =>
        !Directory.Exists(InstallFolder)
            ? null
            : Directory.EnumerateDirectories(InstallFolder, "app-*")
                .Select(x => (
                    Exe: Path.Combine(x, "Discord.exe"),
                    Version: Version.TryParse(Path.GetFileName(x)["app-".Length..], out var version) ? version : new Version()))
                .Where(x => File.Exists(x.Exe))
                .OrderByDescending(x => x.Version)
                .Select(x => x.Exe)
                .FirstOrDefault();

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Windows closes everything in this job when the app ends, even if it crashes.</summary>
    private static unsafe nint CreateKillOnCloseJob()
    {
        const int extendedLimitInformation = 9;
        const uint killOnJobClose = 0x2000;
        var job = CreateJobObject(0, 0);
        var limits = new ExtendedLimits { LimitFlags = killOnJobClose };
        SetInformationJobObject(job, extendedLimitInformation, &limits, (uint)sizeof(ExtendedLimits));
        return job;
    }

    private delegate bool EnumWindowsCallback(nint window, nint parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumWindows([MarshalAs(UnmanagedType.FunctionPtr)] EnumWindowsCallback callback, nint parameter);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    private static partial int GetWindowTextLength(nint window);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static unsafe partial int GetClassName(nint window, char* name, int length);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW")]
    private static partial nint CreateJobObject(nint attributes, nint name);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(nint job, int type, void* information, uint length);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION. Only the flags are used.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct ExtendedLimits
    {
        [FieldOffset(16)]
        public uint LimitFlags;
    }
}
