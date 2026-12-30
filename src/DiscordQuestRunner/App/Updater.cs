using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace DiscordQuestRunner.App;

/// <summary>
/// Finds new versions on GitHub and swaps them in for this file.
/// The new version does the swap itself, once this one has closed: a running single-file app still reads
/// parts of itself from its own path, so replacing the file underneath it could crash it.
/// </summary>
internal static class Updater
{
    public const string ApplyOption = "--apply-update";
    public const string UpdatedOption = "--updated";
    public const string UndoneOption = "--update-undone";

    private const string AssetName = "DiscordQuestRunner.exe";
    private const string ReadyEvent = "DiscordQuestRunner.UpdateReady";
    private const string StartedEvent = "DiscordQuestRunner.UpdateStarted";

    // Comes before the web client, which needs it.
    public static Version CurrentVersion { get; } = typeof(Updater).Assembly.GetName().Version ?? new();

    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(30);

    // Generous, as antivirus can hold up a program it has not seen before.
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly HttpClient Http = CreateClient();

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscordQuestRunner", "Update");
    private static readonly string DownloadedFile = Path.Combine(Folder, AssetName);

    /// <summary>True while a new version is being put in place. It opens the app itself when it is done.</summary>
    public static bool IsBeingApplied
    {
        get
        {
            var found = EventWaitHandle.TryOpenExisting(StartedEvent, out var started);
            started?.Dispose();
            return found;
        }
    }

    private static string ThisFile => Environment.ProcessPath ?? throw new InvalidOperationException("The app's own path is not known.");

    /// <summary>Returns null when this is the latest version.</summary>
    public static async Task<AvailableUpdate?> CheckAsync()
    {
        var feed = typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(x => x.Key == "UpdateFeed").Value;
        Release? release;
        try
        {
            release = await Http.GetFromJsonAsync<Release>(feed, JsonOptions);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (TaskCanceledException e)
        {
            throw new HttpRequestException("GitHub did not answer.", e);
        }

        return FindUpdate(release, CurrentVersion);
    }

    internal static AvailableUpdate? FindUpdate(Release? release, Version current)
    {
        if (!Version.TryParse(release?.TagName.TrimStart('v'), out var version) || version <= current)
        {
            return null;
        }

        // Without a fingerprint to check it against, a download is never used.
        const string prefix = "sha256:";
        return release!.Assets.FirstOrDefault(x => x.Name == AssetName) is { Digest: { } digest } asset && digest.StartsWith(prefix, StringComparison.Ordinal)
            ? new(version, asset.BrowserDownloadUrl, asset.Size, digest[prefix.Length..], release.HtmlUrl)
            : null;
    }

    /// <summary>False when the app is in a folder it may not change, such as Program Files.</summary>
    public static bool CanReplaceThisFile()
    {
        try
        {
            using var test = new FileStream($"{ThisFile}.new", FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Downloads the new version, checks it and puts it next to this file. Nothing is replaced yet.</summary>
    public static async Task DownloadAsync(AvailableUpdate update, IProgress<double> progress, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            await DownloadFileAsync(update, progress, ct);
            await Task.Run(() => File.Copy(DownloadedFile, $"{ThisFile}.new", overwrite: true), ct);
        }
        catch
        {
            TryDelete(DownloadedFile);
            TryDelete($"{ThisFile}.new");
            throw;
        }
    }

    /// <summary>Starts the new version, which waits for this one to close. If it cannot start, this version simply carries on.</summary>
    public static async Task HandOverAsync(IEnumerable<string> restartArguments)
    {
        try
        {
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEvent);
            using var process = Start(DownloadedFile, [ApplyOption, ThisFile, $"{Environment.ProcessId}", .. restartArguments]);
            if (!await Task.Run(() => WaitForSignal(ready, process)))
            {
                Stop(process);
                throw new IOException("The new version did not start.");
            }
        }
        catch (Exception e)
        {
            TryDelete($"{ThisFile}.new");
            TryDelete(DownloadedFile);
            if (e is System.ComponentModel.Win32Exception)
            {
                throw new IOException("Windows could not start the new version.", e);
            }

            throw;
        }
    }

    /// <summary>Runs in the new version: replaces the old file, starts the new one, and undoes it all if that does not open.</summary>
    public static void Apply(string target, int oldProcessId, string[] restartArguments)
    {
        try
        {
            using var started = new EventWaitHandle(false, EventResetMode.ManualReset, StartedEvent);
            if (!WaitForOldVersion(oldProcessId))
            {
                TryDelete($"{target}.new");
                AppLog.Write("The update was called off, because the old version did not close.");
                return;
            }

            Retry(() => File.Move(target, $"{target}.old", overwrite: true));
            try
            {
                Retry(() => File.Move($"{target}.new", target));
                using var process = Start(target, [UpdatedOption, .. restartArguments]);
                if (WaitForSignal(started, process))
                {
                    return;
                }

                Stop(process);
                AppLog.Write("The new version did not open.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                AppLog.Write($"The new version could not be put in place. {e.Message}");
            }

            Retry(() => File.Move($"{target}.old", target, overwrite: true));
            using var restored = Start(target, [UndoneOption]);
        }
        catch (Exception e)
        {
            // There is no window here to show anything in.
            AppLog.Write($"The update failed. {e}");
        }
    }

    /// <summary>Tells the update that this version has opened, then deletes what it left behind.</summary>
    public static async Task FinishAsync()
    {
        if (EventWaitHandle.TryOpenExisting(StartedEvent, out var started))
        {
            started.Set();
            started.Dispose();
        }

        // The files stay in use until the process that did the swap has closed.
        for (var i = 0; i < 20 && !(TryDelete($"{ThisFile}.old") & TryDelete($"{ThisFile}.new") & TryDelete(DownloadedFile)); i++)
        {
            await Task.Delay(500);
        }
    }

    private static async Task DownloadFileAsync(AvailableUpdate update, IProgress<double> progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stall.CancelAfter(StallLimit);
            using var response = await Http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var file = File.Create(DownloadedFile);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            var total = 0L;
            var percent = -1;
            while (true)
            {
                stall.CancelAfter(StallLimit);
                int read;
                try
                {
                    read = await source.ReadAsync(buffer, stall.Token);
                }
                catch (IOException e)
                {
                    throw new IOException("The connection was lost.", e);
                }

                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
                if (total > update.Size)
                {
                    break;
                }

                if ((int)(100 * total / update.Size) is var now && now != percent)
                {
                    percent = now;
                    progress.Report(now / 100d);
                }
            }

            if (total != update.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The download was incomplete or damaged.");
            }
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The download stopped responding.", e);
        }
    }

    private static bool WaitForOldVersion(int processId)
    {
        Process? old = null;
        try
        {
            old = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            // It has already closed.
        }

        using (old)
        {
            if (EventWaitHandle.TryOpenExisting(ReadyEvent, out var ready))
            {
                ready.Set();
                ready.Dispose();
            }

            return old?.WaitForExit(StartLimit) ?? true;
        }
    }

    private static bool WaitForSignal(EventWaitHandle signal, Process process)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < StartLimit)
        {
            if (signal.WaitOne(200))
            {
                return true;
            }

            if (process.HasExited)
            {
                return signal.WaitOne(0);
            }
        }

        return false;
    }

    private static Process Start(string file, IEnumerable<string> arguments) =>
        Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file) })
            ?? throw new IOException($"{Path.GetFileName(file)} did not start.");

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // It has already closed.
        }
    }

    /// <summary>Antivirus and Windows can hold on to a program's file for a moment after it closes.</summary>
    private static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (i < 40 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static HttpClient CreateClient()
    {
        // Only covers the wait for an answer. A download may take as long as it needs, as long as it keeps moving.
        var client = new HttpClient { Timeout = StallLimit };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"DiscordQuestRunner/{CurrentVersion.ToString(3)}");
        return client;
    }

    internal sealed record Release(string TagName, string HtmlUrl, Asset[] Assets);

    internal sealed record Asset(string Name, long Size, string? Digest, string BrowserDownloadUrl);
}

internal sealed record AvailableUpdate(Version Version, string Url, long Size, string Sha256, string PageUrl);
