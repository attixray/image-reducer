using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using ImageReducer.Batch;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private void SetWorkflowContent(Window window, string title, BatchSettings settings, Control body, Control footer,
        Action? minimize = null)
    {
        if (OperatingSystem.IsWindows())
        {
            window.ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            window.ExtendClientAreaTitleBarHeightHint = 0;
            window.ExtendClientAreaToDecorationsHint = true;
            window.Bind(PaddingProperty, window.GetObservable(OffScreenMarginProperty));
        }
        window.Background = _colors.Canvas;
        window.MinWidth = Math.Min(window.Width, 500);
        window.MinHeight = Math.Min(window.Height, 460);

        Button CaptionButton(string name, string icon, Action action)
        {
            var button = ActionButton(name, () => { action(); return Task.CompletedTask; });
            button.Content = LineIcon(icon, size: 15, inheritForeground: true);
            button.Width = 34;
            button.Padding = new Thickness(0);
            SetHelp(button, name);
            return button;
        }

        var source = settings.Sources.Count == 1 ? DisplayName(settings.Sources[0]) : F("{0:N0} sources", settings.Sources.Count);
        var context = Row(7, LineIcon("folder", size: 14), Hint(source), Hint("/"), Hint(ModeLabel(settings.Mode)));
        if (settings.Sources.Count == 1) ToolTip.SetTip(context, settings.Sources[0]);
        var titleText = Text(title, 30, FontWeight.SemiBold, wrap: true);
        var heading = new Border
        {
            Child = Stack(5, context, titleText),
            Background = Brushes.Transparent
        };
        if (OperatingSystem.IsWindows())
        {
            heading.PointerPressed += (_, args) =>
            {
                if (args.GetCurrentPoint(heading).Properties.IsLeftButtonPressed) window.BeginMoveDrag(args);
            };
        }
        var close = CaptionButton(T("Close window"), "cross", window.Close);
        var caption = minimize is null ? (Control)close :
            Row(6, CaptionButton(T("Minimize window"), "minimize", minimize), close);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var header = new Border { Child = Across(heading, caption), Padding = new Thickness(24, 19, 24, 13) };
        var content = new Border { Child = Scroll(body), Padding = new Thickness(24, 0, 24, 15) };
        var actions = new Border
        {
            Child = footer, Padding = new Thickness(24, 10), Background = _colors.Surface,
            BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 1, 0, 0)
        };
        // Give the virtualized tables a finite viewport even when the outer content needs to scroll.
        const double minimumBodyHeight = 425;
        body.Height = minimumBodyHeight;
        content.SizeChanged += (_, args) =>
        {
            double height = Math.Max(minimumBodyHeight, args.NewSize.Height - content.Padding.Bottom);
            if (Math.Abs(body.Height - height) > 0.25) body.Height = height;
        };
        layout.SizeChanged += (_, args) =>
        {
            var inset = args.NewSize.Width < 600 ? 13 : 24;
            header.Padding = new Thickness(inset, 19, inset, 13);
            content.Padding = new Thickness(inset, 0, inset, 15);
            actions.Padding = new Thickness(inset, 10);
            titleText.FontSize = args.NewSize.Width < 540 ? 25 : 30;
        };
        Put(layout, header);
        Put(layout, content, 0, 1);
        Put(layout, actions, 0, 2);
        window.Content = new Border { Child = layout, BorderBrush = _colors.Line, BorderThickness = new Thickness(1) };
    }

    private Button WorkflowButton(string label, Func<Task> action, string? icon = null, bool danger = false)
    {
        var button = ActionButton(label, action, primary: !danger, icon: icon, danger: danger);
        if (!danger)
        {
            button.Background = _colors.Band;
            button.Foreground = _colors.OnBand;
            button.Resources["ButtonForegroundPointerOver"] = _colors.OnBand;
            button.Resources["ButtonForegroundPressed"] = _colors.OnBand;
            button.Resources["ButtonBackgroundPointerOver"] = _colors.BandTrack;
            button.Resources["ButtonBackgroundPressed"] = _colors.Band;
        }
        return button;
    }

    private Control WorkflowFooter(string icon, Control note, params Control[] buttons)
    {
        var message = Across(LineIcon(icon, size: 15), note, "22,*");
        var footer = Across(message, Row(8, buttons));
        footer.ColumnSpacing = 10;
        return footer;
    }

    private Border WorkflowBox(Control child, IBrush background, Thickness padding) => new()
    {
        Child = child, Background = background, Padding = padding, CornerRadius = new CornerRadius(8),
        BorderBrush = _colors.Line, BorderThickness = new Thickness(1), ClipToBounds = true
    };

    private Border WorkflowBand(Control child) => new()
    {
        Child = child, Background = _colors.Band, Padding = new Thickness(19, 15),
        CornerRadius = new CornerRadius(8)
    };

    private TextBlock BandText(string? value, double size = 12, FontWeight? weight = null, IBrush? ink = null)
    {
        var text = Text(value, size, weight);
        text.Foreground = ink ?? _colors.OnBand;
        return text;
    }

    private Control WorkflowFacts(params (string Label, TextBlock Value, string? Help)[] facts)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", facts.Select(_ => "*"))) };
        for (var index = 0; index < facts.Length; index++)
        {
            var (label, value, help) = facts[index];
            var tile = new Border
            {
                Child = Stack(2, Text(label, 11, muted: true, wrap: true), value),
                Padding = new Thickness(13, 9), BorderBrush = _colors.Line,
                BorderThickness = new Thickness(index == 0 ? 0 : 1, 0, 0, 0)
            };
            if (help is not null) SetHelp(tile, help);
            Put(row, tile, index);
        }
        return WorkflowBox(row, _colors.Surface, new Thickness(0));
    }

    private Control WorkflowTable(string columns, ListBox list, string[] headings, int rightAlignedColumns = 1, bool hasActions = false)
    {
        var numericEnd = headings.Length - (hasActions ? 1 : 0);
        var labels = headings.Select((heading, index) =>
        {
            var label = Text(heading.ToUpper(System.Globalization.CultureInfo.CurrentCulture), 10, FontWeight.SemiBold, muted: true);
            if (index >= numericEnd - rightAlignedColumns && index < numericEnd) label.TextAlignment = TextAlignment.Right;
            return (Control)label;
        }).ToArray();
        var header = new Border
        {
            Background = _colors.Subtle, Child = WorkflowColumns(columns, labels), Padding = new Thickness(12, 6),
            BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 0, 0, 1)
        };
        // Reserve the scrollbar gutter in the heading as well as in the list rows.
        header.Padding = new Thickness(12, 6, 24, 6);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Put(grid, header);
        Put(grid, list, 0, 1);
        return WorkflowBox(grid, _colors.Surface, new Thickness(0));
    }

    private static Grid WorkflowColumns(string columns, params Control[] cells)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 10 };
        for (var index = 0; index < cells.Length; index++) Put(row, cells[index], index);
        return row;
    }

    private static string FormatSizePercent(long inputBytes, long? outputBytes) =>
        inputBytes > 0 && outputBytes is long bytes ? F("{0:P1}", (double)bytes / inputBytes) : "—";

    private TextBlock WorkflowBytes(string value)
    {
        var text = Text(value, 12);
        text.TextAlignment = TextAlignment.Right;
        return text;
    }

    private Control WorkflowFile(string path, string name, bool image = false, PlanRow? thumbnail = null)
    {
        var text = Text(name, 13, FontWeight.SemiBold);
        ToolTip.SetTip(text, path);
        var icon = new Border
        {
            Width = 36, Height = 25, Background = _colors.Subtle, CornerRadius = new CornerRadius(4),
            Child = LineIcon(image ? "image" : "file", size: 14), VerticalAlignment = VerticalAlignment.Center
        };
        if (thumbnail is not null && image) AttachVisibleReviewThumbnail(icon, thumbnail);
        var cell = Across(icon, text, "36,*");
        cell.ColumnSpacing = 8;
        return cell;
    }

    private Control WorkflowStorageBand(long deliveredInput, long written, long savings)
    {
        var detail = deliveredInput > 0
            ? F("{0:P1} change across delivered files", -(double)savings / deliveredInput)
            : T("No files delivered");
        if (savings > 0) detail = F("{0:P1} smaller across delivered files", (double)savings / deliveredInput);
        var summary = Stack(0, BandText(T("LOGICAL FILE-SIZE SAVINGS"), 10, FontWeight.Bold, _colors.BandMuted),
            BandText(FormatBytes(savings), 43, FontWeight.SemiBold, savings >= 0 ? _colors.Lime : null),
            BandText(detail, ink: _colors.BandMuted));
        var scale = Math.Max(1L, Math.Max(deliveredInput, written));
        Control StorageBar(string caption, long bytes, IBrush fill)
        {
            var bar = WorkflowProgressBar(fill);
            bar.IsIndeterminate = false;
            bar.Maximum = scale;
            bar.Value = bytes;
            var value = BandText(FormatBytes(bytes), 12, FontWeight.SemiBold);
            value.TextAlignment = TextAlignment.Right;
            return WorkflowColumns("112,*,76", BandText(caption), bar, value);
        }

        var bars = Stack(7, StorageBar(T("Delivered inputs"), deliveredInput, _colors.BandMuted),
            StorageBar(T("Delivered outputs"), written, _colors.Lime));
        bars.VerticalAlignment = VerticalAlignment.Center;
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14, RowSpacing = 9 };
        Put(layout, summary);
        Put(layout, bars, 1);
        bool compact = false;
        layout.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 600;
            if (compact == narrow) return;
            compact = narrow;
            layout.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,*");
            layout.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
            Grid.SetColumn(bars, narrow ? 0 : 1);
            Grid.SetRow(bars, narrow ? 1 : 0);
        };
        return WorkflowBand(layout);
    }

    private ProgressBar WorkflowProgressBar(IBrush fill)
    {
        var bar = new ProgressBar
        {
            Height = 8, Background = _colors.BandTrack, Foreground = fill,
            CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center
        };
        bar.Resources["ProgressBarBackground"] = _colors.BandTrack;
        bar.Resources["ProgressBarForeground"] = fill;
        return bar;
    }
}
