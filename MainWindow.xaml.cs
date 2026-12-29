using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DiscordQuestRunner;

internal sealed partial class MainWindow : Window
{
    private const int DwmUseImmersiveDarkMode = 20;
    private const long MaxLogBytes = 1024 * 1024;

    private static readonly Color Green = Color.FromRgb(0x23, 0xA5, 0x5A);
    private static readonly Color Amber = Color.FromRgb(0xF0, 0xB2, 0x32);
    private static readonly Color Red = Color.FromRgb(0xF2, 0x3F, 0x43);
    private static readonly Color Grey = Color.FromRgb(0x80, 0x84, 0x8E);
    private static readonly Color Neutral = Color.FromRgb(0x4E, 0x50, 0x58);
    private static readonly Brush StartBrush = new SolidColorBrush(Color.FromRgb(0x58, 0x65, 0xF2));
    private static readonly Brush StopBrush = new SolidColorBrush(Neutral);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly BackgroundDiscord _discord = new();
    private readonly QuestRunner _runner;
    private readonly TrayIcon _tray;
    private readonly string? _onlyQuestId;
    private readonly QuestGroup[] _groups =
    [
        new(QuestState.ReadyToClaim, "Ready to claim", "Claim these in Discord, newest first", Color.FromRgb(0x24, 0x80, 0x46)),
        new(QuestState.UpNext, "Up next", "Runs from top to bottom", Neutral),
        new(QuestState.NeedsAttention, "Needs attention", "To run these sooner, start them yourself in Discord", Color.FromRgb(0x9A, 0x67, 0x00)),
        new(QuestState.DoItYourself, "Do it yourself", "The app cannot run these", Neutral, isExpanded: false),
        new(QuestState.Claimed, "Claimed", "", Neutral, isExpanded: false),
    ];
    private readonly Dictionary<string, QuestCard> _cardsById = [];

    /// <summary>Quests planned since Start was pressed, so the ones that finish still count towards overall progress.</summary>
    private readonly HashSet<string> _plannedIds = [];
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(20) };

    private IReadOnlyList<Quest> _quests = [];
    private CancellationTokenSource? _run;
    private TaskCompletionSource<bool>? _answer;
    private JobStatus? _live;
    private Quest[] _planned = [];
    private string? _startingId;
    private string? _bannerId;
    private ImageSource? _banner;
    private WaitReason? _waitingFor;
    private DateTime _deadlinesChecked;
    private string? _problem;
    private bool _connecting;
    private bool _exiting;
    private bool _refreshing;
    private bool _trayHintShown;

    public MainWindow(string? onlyQuestId)
    {
        _onlyQuestId = onlyQuestId;
        _runner = new(_settings, _discord);

        InitializeComponent();
        _tray = new(ShowWindow, ShowTrayMenu);
        Groups.ItemsSource = _groups;
        OrbsOnly.IsChecked = _settings.OrbsOnly;
        KeepChecking.IsChecked = _settings.KeepChecking;
        PauseForGames.IsChecked = _settings.PauseForGames;
        RepairStartupEntry();

        _runner.Log += WriteLog;
        _runner.QuestsChanged += quests =>
        {
            _quests = quests;
            ShowQuests();
            WarnAboutDeadlines();
        };
        _runner.Progress += OnProgress;
        _runner.NeedsUser += _tray.Notify;
        _runner.QuestStarting += quest =>
        {
            _startingId = quest.Id;
            ShowQuests();
        };
        _runner.QuestEnded += ClearLive;
        _runner.Waiting += reason =>
        {
            _waitingFor = reason;
            ShowQuests();
        };
        _runner.QuestCompleted += quest => _tray.Notify("Quest finished", $"{quest.Name} is ready. Claim {quest.Reward} in Discord.");

        // Keeps claims and the connection state current without a refresh button.
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        IsVisibleChanged += OnVisibleChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var enabled = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmUseImmersiveDarkMode, in enabled, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_exiting)
        {
            return;
        }

        e.Cancel = true;
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray.Notify("Discord Quest Runner is still open", "Find it here in the system tray. Right-click it to exit.");
        }
    }

    public async Task BeginAsync(bool startNow, bool inTray)
    {
        await RefreshAsync();
        _refreshTimer.Start();
        if (startNow)
        {
            await StartAsync();
        }
        else if (inTray)
        {
            _tray.Notify("Discord Quest Runner is ready", "Click here to open it, then press Start.");
        }
    }

    private async void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            ShowQuests();
        }
        else
        {
            ReleaseList();
        }

        // Opens or closes the hidden Discord straight away instead of at the next tick.
        await RefreshAsync();
    }

    /// <summary>Frees the list and its artwork while the app is in the tray. ShowQuests builds them again.</summary>
    private void ReleaseList()
    {
        foreach (var group in _groups)
        {
            group.Update([], 0);
        }

        _cardsById.Clear();
        ShowStatus();

        // The app can sit in the tray for hours, so hand the memory back now, once the window has let go of the pictures.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true));
    }

    private async void OnStartClick(object sender, RoutedEventArgs e) => await ToggleAsync();

    private void OnOrbsOnlyClick(object sender, RoutedEventArgs e)
    {
        _settings.OrbsOnly = OrbsOnly.IsChecked == true;
        SaveSettings();
        _runner.CheckNow();
        ShowQuests();
    }

    private void OnKeepCheckingClick(object sender, RoutedEventArgs e)
    {
        _settings.KeepChecking = KeepChecking.IsChecked == true;
        SaveSettings();
        _runner.CheckNow();
    }

    private void OnPauseForGamesClick(object sender, RoutedEventArgs e)
    {
        _settings.PauseForGames = PauseForGames.IsChecked == true;
        SaveSettings();
    }

    private void OnStartWithWindowsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            StartupEntry.Set(StartWithWindows.IsChecked == true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            WriteLog($"Could not change the Windows startup setting. {ex.Message}");
            StartWithWindows.IsChecked = StartupEntry.IsEnabled;
        }
    }

    private void RepairStartupEntry()
    {
        try
        {
            StartupEntry.Repair();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            WriteLog($"Could not update the Windows startup setting. {e.Message}");
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => ShowSettings();

    private void ShowSettings()
    {
        // It can also be switched off in Task Manager while the app is open.
        StartWithWindows.IsChecked = StartupEntry.IsEnabled;
        SignOutButton.IsEnabled = _settings.SignedIn;
        SettingsPanel.Visibility = Visibility.Visible;
        SettingsDone.Focus();
    }

    private void OnSettingsClose(object sender, RoutedEventArgs e) => SettingsPanel.Visibility = Visibility.Collapsed;

    private async void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        const string text = "Quests stop until you sign in again. Their progress is kept, and your own Discord is not changed.\n\n"
            + "To use a different account, switch to it in your browser first, because Start can sign you in from there.";
        if (!await AskAsync("Sign this app out of Discord?", text, "Sign out"))
        {
            return;
        }

        await StopAsync();
        while (_refreshing)
        {
            await Task.Delay(50);
        }

        // Keeps the timer from opening or closing Discord halfway through.
        _refreshing = true;
        try
        {
            await _runner.SignOutAsync();
            _problem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _problem = $"Could not delete all of the sign-in. {ex.Message}";
            WriteLog(_problem);
        }
        finally
        {
            _refreshing = false;
        }

        _quests = [];
        _cardsById.Clear();
        _plannedIds.Clear();
        ShowQuests();
    }

    /// <summary>Opens the Quests page in the user's own Discord. Discord has no link to a single quest.</summary>
    private void OnRowClick(object sender, RoutedEventArgs e)
    {
        try
        {
            using var opened = Process.Start(new ProcessStartInfo("discord://-/quest-home") { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            WriteLog($"Could not open Discord. {ex.Message}");
        }
    }

    private void SaveSettings()
    {
        try
        {
            _settings.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            const string message = "Your settings could not be saved, so they will only last until you exit.";
            WriteLog($"{message} {e.Message}");
            _tray.Notify("Settings not saved", message);
        }
    }

    private void OnLogClick(object sender, RoutedEventArgs e)
    {
        var show = LogBox.Visibility != Visibility.Visible;
        LogBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LogButton.Content = show ? "Hide activity" : "Show activity";
        LogBox.ScrollToEnd();
    }

    private void OnOverlayConfirm(object sender, RoutedEventArgs e) => _answer?.TrySetResult(true);

    private void OnOverlayCancel(object sender, RoutedEventArgs e) => _answer?.TrySetResult(false);

    private async Task<bool> AskAsync(string title, string text, string confirm, string cancel = "Cancel")
    {
        _answer?.TrySetResult(false);
        var answer = _answer = new();
        ShowWindow();
        OverlayTitle.Text = title;
        OverlayText.Text = text;
        OverlayConfirm.Content = confirm;
        OverlayCancel.Content = cancel;
        Overlay.Visibility = Visibility.Visible;
        OverlayConfirm.Focus();
        try
        {
            return await answer.Task;
        }
        finally
        {
            // A newer question may already be showing.
            if (_answer == answer)
            {
                Overlay.Visibility = Visibility.Collapsed;
            }
        }
    }

    private Task ToggleAsync() => _run is null ? StartAsync() : StopAsync();

    private async Task StopAsync()
    {
        if (_run is null)
        {
            return;
        }

        _answer?.TrySetResult(false);
        await _run.CancelAsync();
        while (_run is not null)
        {
            await Task.Delay(50);
        }
    }

    private async Task StartAsync()
    {
        if (_run is not null)
        {
            return;
        }

        using var run = _run = new();
        _connecting = true;
        _problem = null;
        _plannedIds.Clear();
        ShowStatus();
        try
        {
            await _runner.OpenAsync(run.Token);
            _connecting = false;
            ShowStatus();
            await _runner.RunAsync(_onlyQuestId, run.Token);
        }
        catch (OperationCanceledException)
        {
            WriteLog("Stopped.");
        }
        catch (Exception e) when (e is QuestStoppedException or CdpException or IOException or Win32Exception)
        {
            WriteLog(e.Message);
            _problem = e.Message;
            _tray.Notify("Discord Quest Runner stopped", e.Message);
        }
        finally
        {
            _run = null;
            _connecting = false;
            _waitingFor = null;
            ClearLive();
        }

        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            // Discord is only kept open while quests run or the list is on screen.
            var isOnScreen = IsVisible && WindowState != WindowState.Minimized;
            if (_run is null || _runner.IsIdle)
            {
                if (!isOnScreen || !_settings.SignedIn)
                {
                    _discord.Stop();
                    return;
                }

                if (!_runner.IsConnected && _problem is null)
                {
                    await _runner.OpenAsync(CancellationToken.None);
                }
            }

            if (_runner is { IsConnected: true, IsOpening: false })
            {
                await _runner.RefreshAsync(CancellationToken.None);
            }
        }
        catch (Exception e) when (e is QuestStoppedException or CdpException or IOException or Win32Exception)
        {
            if (_problem != e.Message)
            {
                WriteLog(e.Message);
            }

            if (e is QuestStoppedException)
            {
                _problem = e.Message;
            }
        }
        finally
        {
            _refreshing = false;
            ShowStatus();
        }
    }

    /// <summary>The state and the time left for the whole queue. Used by the tray tooltip and menu.</summary>
    private string GetTraySummary() =>
        _run is not null && Overall.Visibility == Visibility.Visible ? $"{StatusLabel.Text} \u00B7 {OverallFinish.Text}" : StatusLabel.Text;

    private void ShowTrayMenu()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuStyle") };
        menu.Items.Add(new MenuItem
        {
            Style = (Style)FindResource("MenuTitleStyle"),
            Header = "Discord Quest Runner",
            Tag = GetTraySummary(),
        });
        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLineStyle") });
        AddItem("\uE8A7", "Open", ShowWindow);
        AddItem(_run is null ? "\uE768" : "\uE769", _run is null ? "Start" : "Stop", async () => await ToggleAsync());
        AddItem("\uE713", "Settings", () =>
        {
            ShowWindow();
            ShowSettings();
        });
        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLineStyle") });
        AddItem("\uE7E8", "Exit", async () => await ExitAsync());
        TrayMenu.Show(menu);

        void AddItem(string icon, string text, Action action)
        {
            var item = new MenuItem { Style = (Style)FindResource("MenuItemStyle"), Tag = icon, Header = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private async Task ExitAsync()
    {
        _refreshTimer.Stop();
        await StopAsync();
        await _runner.DisposeAsync();
        _discord.Dispose();
        _tray.Dispose();
        _exiting = true;
        Close();
        Application.Current.Shutdown();
    }

    private void OnProgress(Quest quest, JobStatus status)
    {
        _live = status;
        _startingId = null;
        ShowQuests();
    }

    private void ClearLive()
    {
        _live = null;
        _startingId = null;
        ShowQuests();
    }

    private void ShowQuests()
    {
        var matching = _quests.Where(q => !_settings.OrbsOnly || q.Orbs > 0 || q.Id == _live?.Id).ToArray();
        var current = matching.Where(q => !q.IsExpired || q.Completed).ToArray();
        var byState = current.ToLookup(q => QuestGroup.StateOf(q, q.Id == _live?.Id, GetHoldReason(q) is not null));
        var upNext = QuestQueue.Order(byState[QuestState.UpNext], DateTimeOffset.UtcNow);
        foreach (var group in IsVisible ? _groups : [])
        {
            Quest[] quests = group.State switch
            {
                QuestState.UpNext => upNext,
                QuestState.ReadyToClaim => [.. byState[group.State].OrderByDescending(q => q.CompletedAt)],
                QuestState.Claimed => [.. byState[group.State].OrderByDescending(q => q.ClaimedAt)],
                _ => [.. byState[group.State].OrderBy(q => q.ExpiresAt)],
            };
            group.Update([.. quests.Select(GetCard)], quests.Sum(q => q.Orbs));
        }

        ShowOverall([.. byState[QuestState.Running], .. upNext]);
        ShowStatus();
    }

    /// <summary>Progress over everything in this run: the quests it has finished, the one running and the queue.</summary>
    private void ShowOverall(Quest[] planned)
    {
        _planned = planned;
        if (_run is not null)
        {
            _plannedIds.UnionWith(planned.Select(q => q.Id));
        }

        var finished = _quests.Where(q => q.Completed && _plannedIds.Contains(q.Id)).OrderBy(q => q.CompletedAt).ToArray();
        var left = planned.Aggregate(TimeSpan.Zero, (time, q) => time + QuestQueue.Duration(q with { Progress = q.Target - SecondsLeft(q) }));

        Overall.Visibility = finished.Length + planned.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverallProgress.Show(
        [
            .. finished.Select(q => new BarSegment(q.Id, q.Target, q.Target, true, $"{q.Name}\nFinished")),
            .. planned.Select(q => new BarSegment(q.Id, q.Target, q.Target - SecondsLeft(q), false,
                $"{q.Name}\n{TimeText.Rough(TimeSpan.FromSeconds(SecondsLeft(q)))} {(q.Id == _live?.Id ? "left" : "to run")}")),
        ], isPaused: _live is null);
        var earned = finished.Sum(q => q.Orbs);
        var total = earned + planned.Sum(q => q.Orbs);
        OverallText.Text = $"{finished.Length} of {FormatCount(finished.Length + planned.Length)}"
            + (total > 0 ? $"  \u00B7  {earned:N0} of {total:N0} orbs" : "");
        OverallFinish.Text = planned.Length == 0 ? "All finished" : $"{TimeText.Rough(left)} left";
    }

    private double SecondsLeft(Quest quest) => quest.Id == _live?.Id ? Math.Max(0, _live.Target - _live.Progress) : quest.SecondsLeft;

    /// <summary>At most once a day, warns about rewards and quests that are about to be lost.</summary>
    private void WarnAboutDeadlines()
    {
        if (_deadlinesChecked == DateTime.Today)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var matching = _quests.Where(q => !_settings.OrbsOnly || q.Orbs > 0).ToArray();
        var claims = matching.Where(q => q is { Completed: true, Claimed: false } && q.ClaimBy > now && q.ClaimBy < now.AddDays(3)).ToArray();
        Quest[] ending = _run is not null ? [] : [.. matching.Where(q => q is { Completed: false, IsSupported: true, IsExpired: false } && q.ExpiresAt < now.AddDays(1))];
        if (claims.Length > 0)
        {
            _deadlinesChecked = DateTime.Today;
            _tray.Notify("Claim these soon", $"Rewards expiring within 3 days: {string.Join(", ", claims.Select(q => q.Name))}");
        }
        else if (ending.Length > 0)
        {
            _deadlinesChecked = DateTime.Today;
            _tray.Notify("Quests ending soon", $"Ending within a day: {string.Join(", ", ending.Select(q => q.Name))}. Press Start to run them.");
        }
    }

    // Pressing Start gives every quest a fresh try, so nothing is held back while stopped.
    private string? GetHoldReason(Quest quest) => _run is null ? null : _runner.GetHoldReason(quest);

    private QuestCard GetCard(Quest quest)
    {
        if (!_cardsById.TryGetValue(quest.Id, out var card))
        {
            _cardsById[quest.Id] = card = new(quest);
        }

        card.Update(quest, GetHoldReason(quest));
        return card;
    }

    /// <summary>The artwork for the banner, or null until it has loaded.</summary>
    private ImageSource? GetBanner(Quest? quest)
    {
        if (quest?.Id != _bannerId)
        {
            _bannerId = quest?.Id;
            _banner = null;
            if (quest is not null)
            {
                _ = LoadBannerAsync(quest);
            }
        }

        return _banner;
    }

    private async Task LoadBannerAsync(Quest quest)
    {
        var banner = await QuestCard.LoadBannerAsync(quest);
        if (_bannerId == quest.Id)
        {
            _banner = banner;
            ShowStatus();
        }
    }

    private static string FormatCount(int quests) => quests == 1 ? "1 quest" : $"{quests} quests";

    private void ShowStatus()
    {
        // The banner always shows a quest when there is one, so its layout stays the same in every state.
        var quest = _quests.FirstOrDefault(q => q.Id == _live?.Id)
            ?? _quests.FirstOrDefault(q => q.Id == _startingId)
            ?? _planned.FirstOrDefault();
        var hidden = _settings.OrbsOnly ? _quests.Count(q => q is { Orbs: 0, IsSupported: true, Completed: false, IsExpired: false }) : 0;
        var timeLeft = quest is null ? "" : TimeText.Rough(TimeSpan.FromSeconds(SecondsLeft(quest)));
        var (colour, label, title, detail) = this switch
        {
            { _run: not null, _connecting: true, _waitingFor: { } reason } => (Amber, "Getting ready", reason.Title, reason.Detail),
            { _run: not null, _connecting: true } => (Amber, "Getting ready", "Opening Discord in the background", "This takes a few seconds."),
            { _run: not null, _live: not null } when quest is not null => (Green, "Running", quest.Name, $"{timeLeft} left  \u00B7  {quest.Reward}"),
            { _run: not null, _waitingFor: { } reason } => (Amber, "Waiting", reason.Title, reason.Detail),
            { _run: not null, _startingId: not null } when quest is { Enrolled: false } => (
                Amber, "Starting", quest.Name, "Asking Discord to accept it. This can take up to half a minute."),
            { _run: not null } => (Amber, "Starting", quest?.Name ?? "Getting ready", quest is null ? "Looking for quests." : $"{timeLeft} left  \u00B7  {quest.Reward}"),
            { _problem: { } problem } => (Red, "Stopped", "Something needs your attention", problem),
            _ when _settings.SignedIn && _quests.Count > 0 => (Red, "Stopped", quest?.Name ?? (hidden > 0 ? "All orb quests are done" : "All caught up"), quest switch
            {
                null when hidden > 0 => $"{FormatCount(hidden)} with other rewards {(hidden == 1 ? "is" : "are")} hidden. You can include them in Settings.",
                null => "There is nothing left to run.",
                { Progress: > 0 } => $"Paused with {timeLeft} left  \u00B7  {quest.Reward}",
                _ => $"Up next, {timeLeft} to run  \u00B7  {quest.Reward}",
            }),
            _ when _settings.SignedIn => (Grey, "Loading", "Getting your quests", "This takes a few seconds."),
            _ => (Grey, "Welcome", "Sign in to get started", "Press Start and sign in to Discord once. Your own Discord is not changed."),
        };

        var banner = GetBanner(IsVisible ? quest : null);
        if (StatusArt.Tag != banner || StatusArt.Background is null)
        {
            StatusArt.Tag = banner;
            StatusArt.Background = banner is null ? (Brush)FindResource("Panel") : new ImageBrush(banner) { Stretch = Stretch.UniformToFill };
        }

        StatusArt.Opacity = _live is null ? 0.6 : 1;
        StatusShade.Visibility = banner is null ? Visibility.Collapsed : Visibility.Visible;
        StatusProgress.Visibility = quest is null ? Visibility.Hidden : Visibility.Visible;
        StatusProgress.Value = quest is null || quest.Target <= 0 ? 0 : 100 * (quest.Target - SecondsLeft(quest)) / quest.Target;
        StatusProgress.Opacity = _live is null ? 0.5 : 1;
        StatusDot.Fill = StatusLabel.Foreground = new SolidColorBrush(colour);
        StatusLabel.Text = label;
        StatusTitle.Text = title;
        StatusDetail.Text = detail;

        StartButton.Content = _run is null ? "Start" : "Stop";
        StartButton.Background = _run is null ? StartBrush : StopBrush;

        _tray.SetText($"Discord Quest Runner\n{GetTraySummary()}");
        _tray.SetRunning(_run is not null);
    }

    internal void WriteLog(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}";
        LogBox.AppendText(line);
        LogBox.ScrollToEnd();
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            var file = new FileInfo(Path.Combine(AppSettings.Folder, "log.txt"));
            if (file is { Exists: true, Length: > MaxLogBytes })
            {
                file.MoveTo(Path.Combine(AppSettings.Folder, "log.old.txt"), true);
            }

            File.AppendAllText(Path.Combine(AppSettings.Folder, "log.txt"), line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The log on screen is enough if the file is in use.
        }
    }

    internal void ShowWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);
}
