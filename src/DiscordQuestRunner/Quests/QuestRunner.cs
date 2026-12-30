namespace DiscordQuestRunner.Quests;

/// <summary>Picks quests, starts them and follows them to completion. Claiming is always left to the user.</summary>
internal sealed class QuestRunner(AppSettings settings, BackgroundDiscord discord) : IAsyncDisposable
{
    private const string Engine = "window.__questRunner";
    private const string BrokenByUpdate = "A Discord update seems to have changed something this app relies on, so quests cannot run until the app is updated.";
    private const int MaxErrorsInARow = 3;
    private const int MaxRefusalsInARow = 3;
    private const int MaxStartAttempts = 3;
    private static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartRetryDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan BrowserCheckLimit = TimeSpan.FromSeconds(20);
    private static readonly string EngineScript = LoadEngineScript();

    private readonly Dictionary<string, string> _failures = [];
    private readonly Dictionary<string, Refusal> _refusals = [];
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _openLock = new(1, 1);
    private TaskCompletionSource _wake = new();
    private DateTimeOffset _startsPausedUntil;
    private DateTimeOffset _lastStartAttempt;
    private Quest? _pendingStart;
    private string? _captchaQuestId;
    private int _refusalsInARow;
    private int _errorsInARow;
    private CdpClient? _client;

    public bool IsConnected => _client is { IsConnected: true };

    /// <summary>True while Discord is loading or the user is signing in, when there are no quests to read yet.</summary>
    public bool IsOpening => _openLock.CurrentCount == 0;

    /// <summary>True while waiting for the next hourly check, when Discord does not have to be open.</summary>
    public bool IsIdle { get; private set; }

    public event Action<string>? Log;
    public event Action<IReadOnlyList<Quest>>? QuestsChanged;
    public event Action<Quest, JobStatus>? Progress;
    public event Action<Quest>? QuestStarting;
    public event Action? QuestEnded;
    public event Action<Quest>? QuestCompleted;
    public event Action<string, string>? NeedsUser;

    /// <summary>Raised with the reason when the run is waiting, and with null when it carries on.</summary>
    public event Action<WaitReason?>? Waiting;

    /// <summary>Ends the wait for the next hourly check, for when the settings change.</summary>
    public void CheckNow() => _wake.TrySetResult();

    /// <summary>Why a quest is being held back, or null if it is in the queue.</summary>
    public string? GetHoldReason(Quest quest)
    {
        if (quest is { Completed: true } or { IsSupported: false })
        {
            return null;
        }

        if (_failures.TryGetValue(quest.Id, out var failure))
        {
            return $"Skipped: {failure}";
        }

        if (quest.Enrolled)
        {
            return null;
        }

        if (quest.Id == _captchaQuestId)
        {
            return "Solve the captcha in Discord to start this";
        }

        var now = DateTimeOffset.UtcNow;
        if (quest.Id == _pendingStart?.Id)
        {
            var isLastTry = _refusals.GetValueOrDefault(quest.Id)?.Attempts + 1 >= MaxStartAttempts;
            var retryIn = _lastStartAttempt + AnswerLimit + StartRetryDelay - now;
            return $"No answer from Discord yet, asked {TimeText.Ago(_lastStartAttempt)}. "
                + (isLastTry ? "This is the last try" : $"Trying again in {TimeText.Rough(retryIn)}");
        }

        if (_refusals.TryGetValue(quest.Id, out var refusal))
        {
            return refusal.Attempts >= MaxStartAttempts ? $"{refusal.Reason}, after {refusal.Attempts} tries. Start it yourself in Discord"
                : now < refusal.RetryAt ? $"{refusal.Reason}. Trying again in {TimeText.Rough(refusal.RetryAt - now)}"
                : null;
        }

        return now >= _startsPausedUntil ? null
            : _captchaQuestId is not null ? "Waiting for the captcha in Discord"
            : $"On hold for {TimeText.Rough(_startsPausedUntil - now)}";
    }

    /// <summary>Opens the hidden copy of Discord, and shows it if the user has to sign in.</summary>
    public async Task OpenAsync(CancellationToken ct)
    {
        await _openLock.WaitAsync(ct);
        try
        {
            if (IsConnected)
            {
                return;
            }

            if (!settings.SignedIn)
            {
                await ClearUnfinishedSignInAsync();
            }

            discord.Start();
            await SignInAsync(ct);
        }
        finally
        {
            Waiting?.Invoke(null);
            _openLock.Release();
        }
    }

    /// <summary>Discord only checks the user's browser for a sign-in once, and remembers that it has. Starting afresh makes it check again.</summary>
    private async Task ClearUnfinishedSignInAsync()
    {
        try
        {
            await discord.DeleteDataAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The user can still sign in to the Discord window.
        }
    }

    /// <summary>
    /// Shows Discord's window. Discord has to be told as well, or it takes itself to be hidden and leaves the window blank.
    /// Returns false if it could not be told.
    /// </summary>
    private async Task<bool> ShowDiscordAsync(CancellationToken ct)
    {
        discord.Show();
        try
        {
            return await Client.EvaluateAsync<bool>("(DiscordNative.window.showInactive(), true)", ct);
        }
        catch (CdpException)
        {
            return false;
        }
    }

    /// <summary>Signs the hidden copy of Discord out and deletes its data. The app's own settings are kept.</summary>
    public async Task SignOutAsync()
    {
        await _openLock.WaitAsync();
        try
        {
            settings.SignedIn = false;
            settings.Save();
            var endedByDiscord = false;
            try
            {
                endedByDiscord = IsConnected && await Client.EvaluateAsync<bool>($"{Engine}.signOut()", CancellationToken.None, awaitPromise: true);
            }
            catch (CdpException)
            {
                // Deleting the data below still signs this PC out.
            }

            await discord.DeleteDataAsync();
            Log?.Invoke(endedByDiscord ? "Signed out." : "Signed out on this PC. Discord could not be told, so it may still be listed under Devices in your Discord settings.");
        }
        finally
        {
            _openLock.Release();
        }
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        var giveUpAt = DateTimeOffset.UtcNow + OpenLimit;
        var isSigningIn = false;
        DateTimeOffset? checkingBrowserSince = null;
        EngineState? state = null;
        while (true)
        {
            string? path = null;
            var hasSignInForm = false;
            try
            {
                if (await ConnectAsync(ct))
                {
                    path = await Client.EvaluateAsync<string>("location.pathname", ct);
                    hasSignInForm = await Client.EvaluateAsync<bool>("!!document.querySelector('input[type=\"password\"]')", ct);
                    state = await Client.EvaluateAsync<EngineState>(EngineScript, ct);
                }
            }
            catch (CdpException)
            {
                // Discord is still loading, or was closed; both are handled below.
            }

            if (state is { Ready: true } && path is not null)
            {
                break;
            }

            if (isSigningIn && !discord.IsRunning)
            {
                throw new QuestStoppedException("The sign-in window was closed. Press Start to try again.");
            }

            if (path is not null && (path.StartsWith("/login", StringComparison.Ordinal) || path.StartsWith("/register", StringComparison.Ordinal)))
            {
                // Discord first opens a page in the user's browser, which can sign it in. It shows its own form if that fails.
                if (checkingBrowserSince is null)
                {
                    checkingBrowserSince = DateTimeOffset.UtcNow;
                    Waiting?.Invoke(new("Checking your browser", "If you are signed in to Discord there, it can sign you in here too. Allow it if your browser asks."));
                }

                if (!isSigningIn && (hasSignInForm || DateTimeOffset.UtcNow - checkingBrowserSince > BrowserCheckLimit) && await ShowDiscordAsync(ct))
                {
                    isSigningIn = true;
                    if (settings.SignedIn)
                    {
                        // Discord has signed the user out, so the next start should be a fresh one.
                        settings.SignedIn = false;
                        settings.Save();
                    }

                    const string message = "Sign in to the Discord window that just opened. You only need to do this once.";
                    Log?.Invoke(message);
                    NeedsUser?.Invoke("Sign in to Discord", message);
                    Waiting?.Invoke(new("Sign in to Discord", message));
                }

                giveUpAt = DateTimeOffset.UtcNow + OpenLimit;
            }

            if (DateTimeOffset.UtcNow > giveUpAt)
            {
                throw new QuestStoppedException(state is { Missing.Length: > 0 }
                    ? $"{BrokenByUpdate} (Not found: {string.Join(", ", state.Missing)}.)"
                    : "The hidden copy of Discord did not finish loading. Check your internet connection, then press Start.");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        if (isSigningIn)
        {
            discord.Hide();
            Log?.Invoke("Signed in.");
        }

        if (!settings.SignedIn)
        {
            settings.SignedIn = true;
            settings.Save();
        }

        await Client.EvaluateAsync<bool>($"{Engine}.quieten()", ct);
    }

    private async Task<bool> ConnectAsync(CancellationToken ct)
    {
        await _connectLock.WaitAsync(ct);
        try
        {
            if (IsConnected)
            {
                return true;
            }

            if (_client is not null)
            {
                await _client.DisposeAsync();
                _client = null;
            }

            _client = discord.Port is { } port ? await CdpClient.TryConnectAsync(port, ct) : null;
            return _client is not null;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task<IReadOnlyList<Quest>> RefreshAsync(CancellationToken ct)
    {
        await EnsureEngineAsync(ct);
        Quest[] quests;
        try
        {
            quests = await Client.EvaluateAsync<Quest[]>($"{Engine}.list()", ct) ?? [];
        }
        catch (CdpException e) when (e.Message.StartsWith("TypeError", StringComparison.Ordinal))
        {
            throw new QuestStoppedException($"{BrokenByUpdate} (Quest details: {e.Message})");
        }

        QuestsChanged?.Invoke(quests);
        return quests;
    }

    /// <summary>Runs quests until none are left, or keeps checking for new ones when that setting is on.</summary>
    public async Task RunAsync(string? onlyQuestId, CancellationToken ct)
    {
        ResetFailures();
        await OpenAsync(ct);

        // A copy of the app that closed unexpectedly can leave a quest running in Discord.
        await StopCurrentAsync();
        try
        {
            while (true)
            {
                try
                {
                    await RunUntilNoneLeftAsync(onlyQuestId, ct);
                }
                catch (CdpDisconnectedException)
                {
                    Log?.Invoke("The hidden copy of Discord closed; opening it again.");
                    await OpenAsync(ct);
                    continue;
                }

                if (!settings.KeepChecking || onlyQuestId is not null)
                {
                    Log?.Invoke("No more quests to run.");
                    return;
                }

                var minutes = Math.Max(5, settings.CheckIntervalMinutes);
                var message = $"Nothing to run. Looking for new quests every {TimeText.Rough(TimeSpan.FromMinutes(minutes))}.";
                Log?.Invoke(message);
                Waiting?.Invoke(new("All caught up", message));
                IsIdle = true;
                _wake = new();
                var checkDue = Task.Delay(TimeSpan.FromMinutes(minutes), ct);
                var ended = await Task.WhenAny(checkDue, _wake.Task);
                IsIdle = false;
                ct.ThrowIfCancellationRequested();
                Waiting?.Invoke(null);
                await OpenAsync(ct);
                if (ended == checkDue)
                {
                    ResetFailures();
                }
            }
        }
        finally
        {
            IsIdle = false;
            await StopCurrentAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        _connectLock.Dispose();
    }

    private CdpClient Client => _client ?? throw new CdpDisconnectedException();

    private async Task RunUntilNoneLeftAsync(string? onlyQuestId, CancellationToken ct)
    {
        var askedUser = false;
        string? pausedFor = null;
        while (true)
        {
            await SettlePendingStartAsync(ct);
            var quests = await RefreshAsync(ct);
            if (await Client.EvaluateAsync<DateTimeOffset?>($"{Engine}.suspendedUntil()", ct) is { } suspendedUntil && suspendedUntil > DateTimeOffset.UtcNow)
            {
                throw new QuestStoppedException($"Discord has suspended quests on your account for another {TimeText.Rough(suspendedUntil - DateTimeOffset.UtcNow)}, so the app has stopped.");
            }

            if (_captchaQuestId is not null && quests.Any(q => q.Id == _captchaQuestId && q.Enrolled))
            {
                discord.Hide();
                _captchaQuestId = null;
                _startsPausedUntil = default;
            }

            var candidates = GetCandidates(quests, onlyQuestId);
            if (candidates.Length == 0)
            {
                return;
            }

            var game = settings.PauseForGames ? await Client.EvaluateAsync<string>($"{Engine}.realGame()", ct) : null;
            if (game is not null)
            {
                if (pausedFor != game)
                {
                    pausedFor = game;
                    Log?.Invoke($"Paused while you play {game}.");
                }

                Waiting?.Invoke(new($"Paused while you play {game}", "Quests carry on when you close it. You can turn this off in Settings."));
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                continue;
            }

            pausedFor = null;
            if (QuestQueue.Order(candidates.Where(CanRun), DateTimeOffset.UtcNow).FirstOrDefault() is { } next)
            {
                askedUser = false;
                Waiting?.Invoke(null);
                await RunQuestAsync(next, ct);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                continue;
            }

            if (_pendingStart is not null)
            {
                Waiting?.Invoke(new("Waiting for Discord", $"It has not accepted {_pendingStart.Name} yet. This can take several minutes."));
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                continue;
            }

            // Only quests Discord has not let the app start are left. They run as soon as the user starts them.
            if (!askedUser)
            {
                askedUser = true;
                var message = $"Press Accept Quest or Watch in Discord to run: {string.Join(", ", candidates.Select(q => q.Name))}";
                Log?.Invoke(message);
                NeedsUser?.Invoke("Start your quests in Discord", message);
            }

            Waiting?.Invoke(new("Waiting for you", "Start the quests under Needs attention in Discord, and they will run from there."));
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private Quest[] GetCandidates(IEnumerable<Quest> quests, string? onlyQuestId) =>
        [.. quests
            .Where(q => q is { IsSupported: true, Completed: false, IsExpired: false })
            .Where(q => onlyQuestId is null ? !settings.OrbsOnly || q.Orbs > 0 : q.Id == onlyQuestId)
            .Where(q => !_failures.ContainsKey(q.Id))];

    private bool CanRun(Quest quest)
    {
        if (quest.Enrolled)
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        return _pendingStart is null
            && now >= _startsPausedUntil
            && (!_refusals.TryGetValue(quest.Id, out var refusal) || (refusal.Attempts < MaxStartAttempts && now >= refusal.RetryAt));
    }

    private void ResetFailures()
    {
        _failures.Clear();
        _refusals.Clear();
        _startsPausedUntil = default;
        _captchaQuestId = null;
        _pendingStart = null;
        _refusalsInARow = 0;
        _errorsInARow = 0;
    }

    private async Task RunQuestAsync(Quest quest, CancellationToken ct)
    {
        QuestStarting?.Invoke(quest);
        try
        {
            // Quests are only accepted here, right before they run.
            if (!quest.Enrolled && !await TryAcceptAsync(quest, ct))
            {
                return;
            }

            using (KeepAwake.Begin())
            {
                await FollowQuestAsync(quest, ct);
            }

            _errorsInARow = 0;
        }
        catch (Exception e) when (e is QuestFailedException or CdpException and not CdpDisconnectedException)
        {
            Log?.Invoke($"Skipping {quest.Name}: {e.Message}");
            _failures[quest.Id] = e.Message;
            await StopCurrentAsync();
            if (++_errorsInARow >= MaxErrorsInARow)
            {
                throw new QuestStoppedException($"Stopped after {MaxErrorsInARow} quests in a row failed. Last error: {e.Message}");
            }
        }
        finally
        {
            QuestEnded?.Invoke();
        }
    }

    private async Task FollowQuestAsync(Quest quest, CancellationToken ct)
    {
        Log?.Invoke($"Running {quest.Name} ({quest.TypeName}, about {Math.Ceiling(quest.SecondsLeft / 60)} min).");
        await Client.EvaluateAsync<bool>($"{Engine}.run('{quest.Id}')", ct);

        var lastProgress = -1d;
        var lastChange = DateTimeOffset.UtcNow;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);

            JobStatus? status;
            try
            {
                status = await Client.EvaluateAsync<JobStatus>($"{Engine}?.status()", ct);
            }
            catch (CdpException e) when (e is not CdpDisconnectedException)
            {
                status = null;
            }

            if (status is not null)
            {
                await SettlePendingStartAsync(ct);
            }

            // The engine is gone after Discord refreshes, and stops itself if the PC slept.
            // Discord keeps the progress, so the main loop picks the quest up again.
            if (status is null or { Cancelled: true })
            {
                Log?.Invoke($"{quest.Name} was interrupted; resuming.");
                return;
            }

            if (settings.PauseForGames && status is { RealGame: not null, Finished: false, Error: null })
            {
                await StopCurrentAsync();
                return;
            }

            if (status.Error is not null)
            {
                throw new QuestFailedException(status.Error);
            }

            if (status.Progress > lastProgress)
            {
                lastProgress = status.Progress;
                lastChange = DateTimeOffset.UtcNow;
                Progress?.Invoke(quest, status);
            }

            if (status.Finished)
            {
                await ConfirmCompletedAsync(quest, ct);
                return;
            }

            if (DateTimeOffset.UtcNow - lastChange > StallLimit)
            {
                throw new QuestFailedException($"no progress for {StallLimit.TotalMinutes} minutes.");
            }
        }
    }

    private async Task ConfirmCompletedAsync(Quest quest, CancellationToken ct)
    {
        for (var i = 0; i < 15; i++)
        {
            if ((await RefreshAsync(ct)).Any(q => q.Id == quest.Id && q.Completed))
            {
                Log?.Invoke($"Finished {quest.Name}. Claim it in Discord.");
                QuestCompleted?.Invoke(quest);
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw new QuestFailedException("it ran to the end, but Discord has not marked it as complete.");
    }

    private async Task<bool> TryAcceptAsync(Quest quest, CancellationToken ct)
    {
        if (!await WaitForClearPageAsync(ct))
        {
            _startsPausedUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
            return false;
        }

        Log?.Invoke($"Starting {quest.Name} in Discord.");
        _lastStartAttempt = DateTimeOffset.UtcNow;
        if (!await Client.EvaluateAsync<bool>($"{Engine}.accept('{quest.Id}')", ct))
        {
            RecordRefusal(quest, "The start button was not found");
            return false;
        }

        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            if ((await GetPageAsync(ct)).Captcha)
            {
                // Left open on purpose: only the user should answer it.
                _captchaQuestId = quest.Id;
                _startsPausedUntil = DateTimeOffset.MaxValue;
                var message = $"Discord is asking for a captcha to start {quest.Name}. Please solve it in the window that just opened.";
                Log?.Invoke(message);
                await ShowDiscordAsync(ct);
                NeedsUser?.Invoke("Solve a captcha", message);
                return false;
            }

            if (await CloseErrorAsync(ct))
            {
                await ClosePlayerAsync(quest, ct);
                RecordRefusal(quest, "Discord returned an error");
                return false;
            }

            if ((await RefreshAsync(ct)).Any(q => q.Id == quest.Id && q.Enrolled))
            {
                // Starting a video quest opens its player, which is not needed.
                if ((await GetPageAsync(ct)).Dialog is not null)
                {
                    await Client.PressEscapeAsync(ct);
                }

                _refusals.Remove(quest.Id);
                _refusalsInARow = 0;
                return true;
            }
        }

        _pendingStart = quest;
        Log?.Invoke($"Discord has not answered about {quest.Name} yet; carrying on with other quests meanwhile.");
        return false;
    }

    /// <summary>Backs off after a refusal: each quest is tried a few times, and several refusals in a row pause all new starts.</summary>
    private void RecordRefusal(Quest quest, string reason)
    {
        var attempts = _refusals.GetValueOrDefault(quest.Id)?.Attempts + 1 ?? 1;
        var retryAt = DateTimeOffset.UtcNow + StartRetryDelay;
        _refusals[quest.Id] = new(attempts, retryAt, reason);

        var next = attempts < MaxStartAttempts ? $"will try again in {TimeText.Rough(StartRetryDelay)}" : "you will need to start it yourself";
        Log?.Invoke($"Could not start {quest.Name}: {reason}; {next}.");

        if (++_refusalsInARow >= MaxRefusalsInARow)
        {
            _refusalsInARow = 0;
            _startsPausedUntil = retryAt;
            Log?.Invoke($"Several starts were refused, so no new quests will be started for {TimeText.Rough(StartRetryDelay)}.");
        }
    }

    /// <summary>Closes Discord's general error popup. Other dialogs, such as claims and captchas, are left alone.</summary>
    private Task<bool> CloseErrorAsync(CancellationToken ct) =>
        Client.EvaluateAsync<bool>($"{Engine}.closeError()", ct);

    /// <summary>Closes the video player the app opened by trying to start a quest.</summary>
    private Task<bool> ClosePlayerAsync(Quest quest, CancellationToken ct) =>
        Client.EvaluateAsync<bool>($"{Engine}.closePlayer('{quest.Id}')", ct);

    /// <summary>
    /// Discord can take many minutes to answer a start. Only one is ever outstanding, so slow answers do not pile up requests.
    /// </summary>
    private async Task SettlePendingStartAsync(CancellationToken ct)
    {
        if (_pendingStart is not { } quest)
        {
            return;
        }

        var wasRefused = await CloseErrorAsync(ct);
        if ((await RefreshAsync(ct)).Any(q => q.Id == quest.Id && q.Enrolled))
        {
            Log?.Invoke($"Discord has now accepted {quest.Name}.");
            await ClosePlayerAsync(quest, ct);
            _refusals.Remove(quest.Id);
            _refusalsInARow = 0;
        }
        else if (wasRefused)
        {
            await ClosePlayerAsync(quest, ct);
            RecordRefusal(quest, "Discord returned an error");
        }
        else if (DateTimeOffset.UtcNow - _lastStartAttempt > AnswerLimit)
        {
            RecordRefusal(quest, "Discord did not answer");
        }
        else
        {
            return;
        }

        _pendingStart = null;
    }

    /// <summary>Opens the Quests page. Returns false if the user has a dialog open, so a claim in progress is never interrupted.</summary>
    private async Task<bool> WaitForClearPageAsync(CancellationToken ct)
    {
        if (await CloseErrorAsync(ct))
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        for (var i = 0; (await GetPageAsync(ct)).Dialog is not null; i++)
        {
            if (i == 0)
            {
                Log?.Invoke("Waiting for the open dialog in Discord to be closed.");
            }
            else if (i == 15)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        if ((await GetPageAsync(ct)).OnQuestPage)
        {
            return true;
        }

        await Client.EvaluateAsync<bool>($"{Engine}.openQuestPage()", ct);
        for (var i = 0; i < 15; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            if ((await GetPageAsync(ct)).OnQuestPage)
            {
                return true;
            }
        }

        Log?.Invoke("Could not open the Quests page in Discord; will try again shortly.");
        return false;
    }

    private async Task<PageState> GetPageAsync(CancellationToken ct) =>
        await Client.EvaluateAsync<PageState>($"{Engine}.page()", ct) ?? throw new CdpException("Discord's page is not ready.");

    private async Task EnsureEngineAsync(CancellationToken ct)
    {
        string[] missing = [];
        for (var i = 0; i < 45; i++)
        {
            try
            {
                var state = await Client.EvaluateAsync<EngineState>(EngineScript, ct);
                if (state is { Ready: true })
                {
                    return;
                }

                missing = state?.Missing ?? [];
            }
            catch (CdpException e) when (e is not CdpDisconnectedException)
            {
                // Discord is still loading.
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        throw new QuestStoppedException(missing.Length > 0
            ? $"{BrokenByUpdate} (Not found: {string.Join(", ", missing)}.)"
            : "Discord has not loaded any quests. Check that you are logged in.");
    }

    private async Task StopCurrentAsync()
    {
        if (!IsConnected)
        {
            return;
        }

        try
        {
            await Client.EvaluateAsync<object>($"{Engine}?.stop()", CancellationToken.None);
        }
        catch (CdpException e)
        {
            Log?.Invoke($"Could not stop cleanly: {e.Message}");
        }
    }

    private static string LoadEngineScript()
    {
        using var stream = typeof(QuestRunner).Assembly.GetManifestResourceStream("engine.js")
            ?? throw new InvalidOperationException("engine.js is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record Refusal(int Attempts, DateTimeOffset RetryAt, string Reason);
}

/// <summary>One quest failed; the others can still run.</summary>
internal sealed class QuestFailedException(string message) : Exception(message);

/// <summary>The run cannot continue without the user.</summary>
internal sealed class QuestStoppedException(string message) : Exception(message);
