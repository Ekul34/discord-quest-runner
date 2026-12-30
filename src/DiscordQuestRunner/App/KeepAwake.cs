using System.Runtime.InteropServices;

namespace DiscordQuestRunner.App;

/// <summary>Stops the PC going to sleep while a quest runs. The screen can still turn off.</summary>
internal sealed partial class KeepAwake : IDisposable
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;

    private KeepAwake()
    {
    }

    // Windows ties this to the calling thread, so begin and dispose on the UI thread.
    public static KeepAwake Begin()
    {
        _ = SetThreadExecutionState(Continuous | SystemRequired);
        return new();
    }

    public void Dispose() => _ = SetThreadExecutionState(Continuous);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}
