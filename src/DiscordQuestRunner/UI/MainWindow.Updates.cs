using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace DiscordQuestRunner.UI;

internal sealed partial class MainWindow
{
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromDays(1) };

    /// <summary>Reports how an update went, then looks for a new one now and once a day.</summary>
    public async void BeginUpdates(bool wasUpdated, bool wasUndone)
    {
        ShowUpdate();
        if (wasUpdated)
        {
            WriteLog($"Updated to version {Updater.CurrentVersion.ToString(3)}.");
        }
        else if (wasUndone)
        {
            const string message = "The new version did not open, so the one you had was put back.";
            WriteLog(message);
            _tray.Notify("Update undone", message);
        }

        await Updater.FinishAsync();
        _updateTimer.Tick += async (_, _) => await CheckForUpdateAsync();
        _updateTimer.Start();
        await CheckForUpdateAsync();
    }

    /// <summary>Returns the problem if GitHub could not be asked.</summary>
    private async Task<string?> CheckForUpdateAsync()
    {
        if (_download is not null)
        {
            return null;
        }

        try
        {
            var known = _update?.Version;
            _update = await Updater.CheckAsync();
            if (_update is not null && _update.Version != known && !IsVisible)
            {
                _tray.Notify("Update available", $"Version {_update.Version} is ready to download. Click here to open the app.");
            }

            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException)
        {
            return e.Message;
        }
        finally
        {
            ShowUpdate();
        }
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e)
    {
        if (_update is not null)
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            await UpdateAsync();
            return;
        }

        CheckButton.IsEnabled = false;
        VersionDetail.Text = "Checking\u2026";
        var problem = await CheckForUpdateAsync();
        CheckButton.IsEnabled = true;
        VersionDetail.Text = problem is not null ? $"Could not check. {problem}"
            : _update is not null ? $"Version {_update.Version} is available."
            : "You have the latest version.";
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e) => await UpdateAsync();

    /// <summary>Downloads the new version and restarts into it. While it downloads, the same button cancels it.</summary>
    private async Task UpdateAsync()
    {
        if (_download is not null)
        {
            await _download.CancelAsync();
            return;
        }

        if (_update is not { } update)
        {
            return;
        }

        if (!Updater.CanReplaceThisFile())
        {
            const string text = "The app is not allowed to change files in the folder it is in. You can download the new version yourself, or move the app to another folder and try again.";
            if (await AskAsync($"Update to version {update.Version}", text, "Open download page"))
            {
                using var opened = Process.Start(new ProcessStartInfo(update.PageUrl) { UseShellExecute = true });
            }

            return;
        }

        var size = Math.Ceiling(update.Size / 1024d / 1024d);
        if (!await AskAsync($"Update to version {update.Version}?", $"This downloads {size:N0} MB, then restarts the app. Your sign-in, settings and quest progress are kept.", "Update")
            || _download is not null)
        {
            return;
        }

        using var download = _download = new();
        try
        {
            ShowUpdate(0);
            var progress = new Progress<double>(x =>
            {
                if (_download == download && !download.IsCancellationRequested)
                {
                    ShowUpdate(x);
                }
            });
            await Updater.DownloadAsync(update, progress, download.Token);
            download.Token.ThrowIfCancellationRequested();

            UpdateButton.IsEnabled = CheckButton.IsEnabled = false;
            UpdateButton.Content = "Restarting\u2026";
            await Updater.HandOverAsync(GetRestartArguments());
            await ExitAsync();
        }
        catch (OperationCanceledException)
        {
            WriteLog("Update cancelled.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            var message = $"Could not update, so nothing was changed. {e.Message}";
            WriteLog(message);
            _tray.Notify("Update failed", message);
        }
        finally
        {
            _download = null;
            UpdateButton.IsEnabled = CheckButton.IsEnabled = true;
            ShowUpdate();
        }
    }

    /// <summary>Carries on after the restart the way the app is now.</summary>
    private IEnumerable<string> GetRestartArguments()
    {
        if (_run is not null)
        {
            yield return "--start";
        }

        if (!IsVisible)
        {
            yield return "--tray";
        }

        if (_onlyQuestId is not null)
        {
            yield return "--quest";
            yield return _onlyQuestId;
        }
    }

    private void ShowUpdate(double? progress = null)
    {
        VersionText.Text = $"Version {Updater.CurrentVersion.ToString(3)}";
        if (_download is not null && progress is null)
        {
            return;
        }

        UpdateButton.Visibility = _update is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.Content = progress is null ? $"Update to {_update?.Version}" : $"Downloading {progress:P0}  \u00B7  Cancel";
        CheckButton.Content = progress is not null ? "Cancel download" : _update is null ? "Check for updates" : "Update";
    }
}