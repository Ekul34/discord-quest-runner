using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiscordQuestRunner.UI;

internal sealed record BarSegment(string Id, double Length, double Done, bool IsFinished, string Tip);

/// <summary>A progress bar with one segment per quest, each as wide as the time the quest takes.</summary>
internal sealed class SegmentedBar : Grid
{
    private const double Gap = 3;
    private static readonly Brush Track = CreateBrush(0x3F, 0x41, 0x47);
    private static readonly Brush Active = CreateBrush(0x58, 0x65, 0xF2);
    private static readonly Brush Paused = CreateBrush(0x6D, 0x72, 0x9A);
    private static readonly Brush Finished = CreateBrush(0x23, 0xA5, 0x5A);

    private string[] _ids = [];

    public void Show(IReadOnlyList<BarSegment> segments, bool isPaused)
    {
        // Only rebuilt when the quests change, so an open tooltip is not closed by every update.
        if (!_ids.SequenceEqual(segments.Select(s => s.Id)))
        {
            _ids = [.. segments.Select(s => s.Id)];
            Children.Clear();
            ColumnDefinitions.Clear();
            for (var i = 0; i < segments.Count; i++)
            {
                ColumnDefinitions.Add(new() { MinWidth = 7 });
                var segment = CreateSegment(isLast: i == segments.Count - 1);
                SetColumn(segment, i);
                Children.Add(segment);
            }
        }

        for (var i = 0; i < segments.Count; i++)
        {
            var (_, length, done, isFinished, tip) = segments[i];
            ColumnDefinitions[i].Width = new(Math.Max(1, length), GridUnitType.Star);

            var segment = (Grid)Children[i];
            segment.ToolTip = tip;
            var fill = (Border)segment.Children[1];
            fill.Background = isFinished ? Finished : isPaused ? Paused : Active;
            fill.Visibility = done > 0 ? Visibility.Visible : Visibility.Collapsed;
            segment.ColumnDefinitions[0].Width = new(Math.Max(0, done), GridUnitType.Star);
            segment.ColumnDefinitions[1].Width = new(Math.Max(0, length - done), GridUnitType.Star);
        }
    }

    private static Grid CreateSegment(bool isLast)
    {
        // The transparent background makes the space above and below the line show the tooltip too.
        var segment = new Grid { Background = Brushes.Transparent, Margin = new(0, 0, isLast ? 0 : Gap, 0) };
        segment.ColumnDefinitions.Add(new());
        segment.ColumnDefinitions.Add(new());
        ToolTipService.SetInitialShowDelay(segment, 150);

        var track = new Border { Background = Track, Height = 8, CornerRadius = new(3) };
        SetColumnSpan(track, 2);
        segment.Children.Add(track);
        segment.Children.Add(new Border { Height = 8, CornerRadius = new(3) });
        return segment;
    }

    private static SolidColorBrush CreateBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
