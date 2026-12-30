using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;

namespace DiscordQuestRunner.UI;

internal enum QuestState
{
    Running,
    ReadyToClaim,
    UpNext,
    NeedsAttention,
    DoItYourself,
    Claimed,
}

/// <summary>One heading in the list and the quests under it.</summary>
internal sealed class QuestGroup(QuestState state, string title, string hint, Color colour, bool isExpanded = true) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public QuestState State { get; } = state;
    public string Title { get; } = title;
    public string Hint { get; } = hint;
    public Brush Colour { get; } = new SolidColorBrush(colour);
    public bool IsExpanded { get; set; } = isExpanded;
    public ObservableCollection<QuestCard> Quests { get; } = [];
    public bool HasQuests => Quests.Count > 0;
    public int Count => Quests.Count;
    public string OrbTotal { get; private set; } = "";

    public void Update(IReadOnlyList<QuestCard> quests, int orbs)
    {
        if (!Quests.SequenceEqual(quests))
        {
            Quests.Clear();
            foreach (var quest in quests)
            {
                Quests.Add(quest);
            }
        }

        OrbTotal = orbs > 0 ? $"{orbs:N0} orbs" : "";
        PropertyChanged?.Invoke(this, new(null));
    }

    public static QuestState StateOf(Quest quest, bool isRunning, bool isHeld) => quest switch
    {
        { Claimed: true } => QuestState.Claimed,
        { Completed: true } => QuestState.ReadyToClaim,
        _ when isRunning => QuestState.Running,
        { IsSupported: false } => QuestState.DoItYourself,
        _ => isHeld ? QuestState.NeedsAttention : QuestState.UpNext,
    };
}
