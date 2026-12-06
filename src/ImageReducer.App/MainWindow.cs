using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Platform;
using ImageReducer.Batch;
using static ImageReducer.App.ProfileNames;

namespace ImageReducer.App;

internal sealed partial class MainWindow : Window
{
    private const double BodyFontSize = 12;
    private const double WorkspaceInset = 14;

    private readonly BatchEngine _engine = new();
    private readonly HashSet<string> _excluded = new(PathComparer);
    private readonly List<string> _sources = [];
    private readonly List<SourceFile> _inventory = [];
    private readonly AppState _state;
    private ProfileEntry _saved;
    private ProcessingProfile _profile;
    private bool _recursive;
    private bool _recycleOther;
    private bool _moveOtherImages;
    private bool _moveOtherFiles;
    private string _mode = "copy";
    private string? _output;
    private bool _outputSelected;
    private bool _removeFolders;
    private bool _fixMismatchedExtensions;
    private bool _sourcesExpanded;
    private bool _fileHandlingExpanded;
    private bool _inventoryLoading;
    private string? _inventoryIssue;
    private string? _notice;
    private bool _noticeWarning = true;
    private CancellationTokenSource? _inventoryCancel;
    private CancellationTokenSource? _previewProbeCancel;
    private SourceFile? _focusedSourceFile;
    private StackPanel? _sourceBody;
    private ContentControl? _noticeHost;
    private Button? _previewButton;
    private Button? _reviewButton;
    private ScrollViewer? _mainScroll;
    private TextBlock? _selectionSummary;
    private readonly Palette _colors = new();

    private static readonly StringComparer PathComparer = StringComparer.Ordinal;

    public MainWindow()
    {
        Title = F("Image Reducer {0}", ApplicationUpdates.CurrentVersion);
        using (var icon = typeof(MainWindow).Assembly.GetManifestResourceStream("ImageReducer.App.Assets.ImageReducer.ico")!)
            Icon = new WindowIcon(icon);
        var screen = Screens.Primary;
        Width = Math.Min(1380, screen is null ? 1380 : screen.WorkingArea.Width / screen.Scaling - 24);
        Height = Math.Min(930, screen is null ? 930 : screen.WorkingArea.Height / screen.Scaling - 48);
        MinWidth = Math.Min(560, Width);
        MinHeight = Math.Min(460, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI, Arial");
        FontSize = BodyFontSize;
        _state = AppState.Load(out _notice);
        _sourcesExpanded = !_state.RememberSourcesPanelState || _state.SourcesPanelExpanded;
        _fileHandlingExpanded = !_state.RememberFileHandlingPanelState || _state.FileHandlingPanelExpanded;
        _fixMismatchedExtensions = _state.RememberFileHandlingPanelState && _state.FixMismatchedExtensions;
        _mode = _state.LastMode is "move" or "inplace" ? _state.LastMode : "copy";
        _output = DefaultOutputFolder;
        _saved = AllProfiles.FirstOrDefault(item => SameName(item.Rules.Name, _state.ActiveProfile)) ?? AllProfiles.First();
        _profile = _saved.Rules;
        _recursive = _saved.Recursive;
        _recycleOther = _saved.RecycleOther;
        _moveOtherImages = _saved.MoveOtherImages;
        _moveOtherFiles = _saved.MoveOtherFiles;
        StartFollowingSystemAccent();
        ApplyTheme();
        if (OperatingSystem.IsWindows())
        {
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = 42;
            ExtendClientAreaToDecorationsHint = true;
            Bind(PaddingProperty, this.GetObservable(OffScreenMarginProperty));
        }
        WindowsWindowBehavior.FollowTitleBarTheme(this);
        ActualThemeVariantChanged += (_, _) => ApplyAccentTheme();
        Closed += (_, _) =>
        {
            _inventoryCancel?.Cancel();
            _previewProbeCancel?.Cancel();
            ClearFocusedImagePane();
            ClearSourcePreviews();
            StopFollowingSystemAccent();
        };
        Opened += RecoverOnStartup;
        RenderWorkspace();
    }

    private IEnumerable<ProfileEntry> AllProfiles => Presets.All.Select(ProfileEntry.FromPreset).Concat(_state.Profiles);
    private bool Modified => _saved != CurrentProfile;
    private ProfileEntry CurrentProfile => new(_profile, _recursive, _recycleOther, _moveOtherImages, _moveOtherFiles);
    private bool IsCustom => _state.Profiles.Any(profile => SameName(profile.Rules.Name, _saved.Rules.Name));

    private void ApplyTheme()
    {
        RequestedThemeVariant = Appearance.Mode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        ApplyAccentTheme();
    }

    private void RenderWorkspace()
    {
        var offset = _mainScroll?.Offset ?? default;
        ApplyAccentTheme();
        Background = _colors.Canvas;
        Foreground = _colors.Text;

        _noticeHost = new ContentControl { Margin = new Thickness(WorkspaceInset, 0, WorkspaceInset, 10), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        RefreshNotice();

        _visibleSummary = Text(null, 12);
        _visibleSummary.Foreground = _colors.BandMuted;
        var setup = BuildSetup();
        setup.Margin = new Thickness(WorkspaceInset, WorkspaceInset, WorkspaceInset, 16);
        _mainScroll = new ScrollViewer { Content = setup, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (offset.Y > 0)
        {
            var scroll = _mainScroll;
            scroll.Loaded += (_, _) => scroll.Offset = offset;
        }

        _reviewButton = ActionButton(T("Review and convert…"), ReviewAsync, primary: true, icon: "arrow");
        _reviewButton.Background = _colors.Lime;
        _reviewButton.Foreground = _colors.OnLime;
        _reviewButton.Resources["ButtonForegroundPointerOver"] = _colors.OnLime;
        _reviewButton.Resources["ButtonForegroundPressed"] = _colors.OnLime;
        _reviewButton.Resources["ButtonBackgroundPointerOver"] = _colors.LimeHover;
        _reviewButton.Resources["ButtonBackgroundPressed"] = _colors.LimePressed;
        _reviewButton.Resources["ButtonBackgroundDisabled"] = _colors.BandTrack;
        _reviewButton.Resources["ButtonForegroundDisabled"] = _colors.BandMuted;
        _reviewButton.Padding = new Thickness(16, 8);
        _reviewButton.HorizontalAlignment = HorizontalAlignment.Right;
        _reviewButton.HotKey = new KeyGesture(Key.Enter, KeyModifiers.Control);
        _selectionSummary = Text(null, 14, FontWeight.SemiBold);
        _selectionSummary.Foreground = _colors.OnBand;
        var countIcon = new Border
        {
            Width = 32, Height = 32, Background = _colors.BandTrack, CornerRadius = new CornerRadius(6),
            Child = LineIcon("checklist", _colors.Lime, 17)
        };
        var counts = new WrapPanel
        {
            ItemSpacing = 16, LineSpacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { _visibleSummary, _selectionSummary }
        };
        var selection = Across(countIcon, counts, "Auto,*");
        selection.ColumnSpacing = 10;
        var footerRow = Across(selection, _reviewButton);
        footerRow.ColumnSpacing = 10;
        var footer = new Border
        {
            Child = footerRow, Padding = new Thickness(WorkspaceInset, 12), Background = _colors.Band
        };
        var workspace = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Background = _colors.Canvas };
        Put(workspace, BuildWorkspaceTitleBar());
        Put(workspace, _noticeHost, 0, 1);
        Put(workspace, _mainScroll, 0, 2);
        Put(workspace, footer, 0, 3);
        Content = workspace;
        RefreshBatchSummary();
        UpdateRuleStatus();
    }

    private Control BuildWorkspaceTitleBar()
    {
        var brand = Text(T("Image Reducer"), 16, FontWeight.SemiBold);
        brand.Foreground = _colors.OnBand;
        var version = Text(ApplicationUpdates.CurrentVersion, 11);
        version.Foreground = _colors.BandMuted;
        var emblem = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(5), Background = _colors.Lime,
            Child = LineIcon("image", _colors.OnLime, 17)
        };
        var dragArea = new Border
        {
            Child = Row(9, emblem, brand, version), Background = Brushes.Transparent, Padding = new Thickness(17, 0)
        };
        var preferences = ActionButton(T("Preferences"), ShowPreferencesAsync, subtle: true);
        preferences.Content = LineIcon("settings", _colors.OnBand, 17);
        preferences.Width = 39;
        preferences.Height = 32;
        preferences.Padding = new Thickness(0);
        preferences.HorizontalContentAlignment = HorizontalAlignment.Center;
        preferences.Resources["ButtonBackgroundPointerOver"] = _colors.BandTrack;
        preferences.Resources["ButtonBackgroundPressed"] = _colors.BandTrack;
        preferences.HotKey = new KeyGesture(Key.OemComma, KeyModifiers.Control);
        SetHelp(preferences, T("Preferences"));
        var actions = Row(4, preferences);
        if (OperatingSystem.IsWindows())
        {
            Win32Properties.SetNonClientHitTestResult(dragArea, Win32Properties.Win32HitTestValue.Caption);
            Win32Properties.SetNonClientHitTestResult(preferences, Win32Properties.Win32HitTestValue.Client);
            var captions = new CaptionButtons { Foreground = _colors.OnBand };
            captions.Resources["CaptionButtonForeground"] = _colors.OnBand;
            captions.Resources["CaptionButtonBackground"] = _colors.BandTrack;
            captions.AttachedToVisualTree += (_, _) => captions.Attach(this);
            captions.DetachedFromVisualTree += (_, _) => captions.Detach();
            actions.Children.Add(captions);
        }
        return new Border { Background = _colors.Band, Height = 42, Child = Across(dragArea, actions) };
    }

    private void RefreshBatchSummary()
    {
        if (_selectionSummary is null) return;
        var count = _inventory.Count - _excluded.Count;
        _selectionSummary.Text = _inventoryLoading ? T("Listing source files…") :
            count > 0 ? F("{0}  ·  {1}", count == 1 ? T("1 file selected") : F("{0:N0} files selected", count),
                FormatBytes(_inventory.Where(f => f.Included).Sum(f => f.Bytes))) :
            T("No files selected");
    }

    private Control BuildSetup()
    {
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("1.75*,*"), ColumnSpacing = 16,
            RowDefinitions = new RowDefinitions("Auto,Auto"), VerticalAlignment = VerticalAlignment.Top
        };
        var sources = BuildSources();
        var handling = BuildHandling();
        var files = Stack(14, sources, handling);
        var rules = BuildRules();
        Put(layout, files);
        Put(layout, rules, 1);
        void ArrangeCards(double width)
        {
            var stacked = width < 975;
            Grid.SetColumnSpan(files, stacked ? 2 : 1);
            Grid.SetColumn(rules, stacked ? 0 : 1);
            Grid.SetColumnSpan(rules, stacked ? 2 : 1);
            Grid.SetRow(rules, stacked ? 1 : 0);
            layout.RowSpacing = stacked ? 14 : 0;
        }
        ArrangeCards((ClientSize.Width > 0 ? ClientSize.Width : Width) - 44);
        layout.SizeChanged += (_, args) => ArrangeCards(args.NewSize.Width);
        layout.LayoutUpdated += (_, _) =>
        {
            if (!_sourcesExpanded || _mainScroll is not { } scroll || !ReferenceEquals(scroll.Content, layout) || scroll.Viewport.Height <= 0) return;
            var available = scroll.Viewport.Height - layout.Margin.Top - layout.Margin.Bottom - files.Spacing - handling.Bounds.Height;
            if (Grid.GetRow(rules) == 1) available -= rules.Bounds.Height + layout.RowSpacing;
            FitSourceHeight(sources, available);
        };
        return layout;
    }

    private void UpdateWorkspaceActions()
    {
        var busy = _recovering ? T("Checking for interrupted operations…") :
            _inventoryLoading ? T("Listing source files…") : _deletingSource ? T("Deleting a source file…") : null;
        if (_reviewButton is not null)
        {
            _reviewButton.IsEnabled = busy is null && !_reviewing && _sources.Count > 0;
            SetHelp(_reviewButton, busy ?? (_sources.Count == 0 ? T("Add a source folder or file first.") :
                T("Open Review changes and approve the conversion while the selected files are scanned.")), showOnDisabled: true);
        }
        if (_previewButton is not null)
        {
            _previewButton.IsEnabled = PreviewSource is not null;
            SetHelp(_previewButton, busy ?? (_previewButton.IsEnabled
                ? T("Compare the focused image with the output from the current profile.")
                : T("Select a supported image in Sources.")), showOnDisabled: true);
        }
    }

    private void Notice(string? value, bool warning = true)
    {
        _notice = value;
        _noticeWarning = warning;
        RefreshNotice();
    }

    private void RefreshNotice()
    {
        if (_noticeHost is null) return;
        _noticeHost.IsVisible = !string.IsNullOrWhiteSpace(_notice);
        if (!_noticeHost.IsVisible)
        {
            _noticeHost.Content = null;
            return;
        }
        var ink = _noticeWarning ? _colors.Warning : _colors.Success;
        var label = Text(_notice, 12, FontWeight.SemiBold, wrap: true);
        label.Foreground = ink;
        var message = Across(LineIcon(_noticeWarning ? "shield" : "check", ink, 15), label, "23,*");
        var dismiss = ActionButton(T("Dismiss notification"), () =>
        {
            Notice(null);
            return Task.CompletedTask;
        }, subtle: true);
        dismiss.Content = LineIcon("cross", size: 14, inheritForeground: true);
        dismiss.Padding = new Thickness(5);
        dismiss.MinHeight = 25;
        SetHelp(dismiss, T("Dismiss notification"));
        var row = Across(message, dismiss);
        row.ColumnSpacing = 8;
        _noticeHost.Content = new Border
        {
            Child = row, BorderBrush = ink, BorderThickness = new Thickness(1), Background = _colors.Subtle,
            CornerRadius = new CornerRadius(6), Padding = new Thickness(5, 3)
        };
    }

    private static void SetHelp(Control control, string help, bool showOnDisabled = false)
    {
        ToolTip.SetTip(control, help);
        ToolTip.SetShowOnDisabled(control, showOnDisabled);
        AutomationProperties.SetHelpText(control, help);
    }

    private static string T(string text) => UiText.Get(text);
    private static string F(string format, params object?[] values) => string.Format(T(format), values);

    private TextBlock Text(string? text, double size = BodyFontSize, FontWeight? weight = null, bool muted = false, bool wrap = false)
        => new()
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeight.Normal,
            Foreground = muted ? _colors.Muted : _colors.Text, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
        };

    private TextBlock Hint(string text) => Text(text, muted: true, wrap: true);

    private Border Surface(Control content, Thickness? padding = null) => new()
    {
        Child = content, Padding = padding ?? new Thickness(15), Background = _colors.Surface,
        BorderBrush = _colors.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11),
        VerticalAlignment = VerticalAlignment.Top
    };

    private Border Divider() => new() { Height = 1, Background = _colors.Line };

    private Control SectionTitle(string label, string icon) => Row(8, LineIcon(icon, _colors.Accent), Text(label, 18, FontWeight.SemiBold));

    private Border WorkspacePanel(string label, string icon, Control body, bool expanded, Func<bool, Task> expansionChanged,
        Control? headerActions = null, Control? headerDetails = null,
        HorizontalAlignment headerActionsAlignment = HorizontalAlignment.Right)
    {
        var chevron = LineIcon("right", size: 14, inheritForeground: true);
        var rotation = new RotateTransform();
        chevron.RenderTransform = rotation;
        var toggle = ActionButton(label, subtle: true);
        var heading = Row(8, SectionTitle(label, icon));
        if (headerDetails is not null) heading.Children.Add(headerDetails);
        toggle.Content = null;
        heading.IsHitTestVisible = false;
        heading.Margin = new Thickness(3, 0, 0, 0);
        chevron.IsHitTestVisible = false;
        chevron.Margin = new Thickness(0, 0, 4, 0);
        toggle.HorizontalAlignment = HorizontalAlignment.Stretch;
        toggle.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        toggle.Padding = new Thickness(3, 4);

        void SetExpansion(bool open)
        {
            body.IsVisible = open;
            rotation.Angle = open ? 90 : 0;
            var action = open ? F("Collapse {0}", label) : F("Expand {0}", label);
            AutomationProperties.SetName(toggle, action);
            SetHelp(toggle, action);
        }

        SetExpansion(expanded);
        toggle.Click += async (_, _) =>
        {
            var open = !body.IsVisible;
            SetExpansion(open);
            await expansionChanged(open);
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumnSpan(toggle, 3);
        Put(header, toggle);
        Put(header, heading);
        Put(header, chevron, 2);
        if (headerActions is not null)
        {
            headerActions.HorizontalAlignment = headerActionsAlignment;
            Put(header, headerActions, 1);
        }
        return Surface(Stack(9, header, body), new Thickness(14, 10, 14, 12));
    }

    private Control LineIcon(string key, IBrush? stroke = null, int size = 17, bool inheritForeground = false)
    {
        var path = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(Icons[key]) };
        if (inheritForeground)
            path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, path.GetObservable(TextElement.ForegroundProperty));
        else
            path.Stroke = stroke ?? _colors.Muted;
        path.StrokeThickness = 1.6;
        path.StrokeJoin = PenLineJoin.Round;
        path.StrokeLineCap = PenLineCap.Round;
        return new Viewbox
        {
            Width = size, Height = size, Child = new Canvas { Width = 24, Height = 24, Children = { path } },
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
    }


    private Button ActionButton(string label, Func<Task>? action = null, bool primary = false, string? icon = null,
        bool subtle = false, bool active = false, bool danger = false)
    {
        var title = Text(label, 12.5, FontWeight.SemiBold);
        title.ClearValue(TextBlock.ForegroundProperty);
        var result = new Button { Content = icon is null ? title : Row(7, LineIcon(icon, size: 15, inheritForeground: true), title) };
        StyleActionButton(result, primary, subtle, active, danger);
        AutomationProperties.SetName(result, label);
        if (action is not null)
        {
            result.Click += async (_, _) =>
            {
                try { await action(); }
                catch (Exception exception) { await ShowMessageAsync(T("Image Reducer"), exception.Message); }
            };
        }
        return result;
    }

    private void StyleActionButton(Button button, bool primary = false, bool subtle = false, bool active = false, bool danger = false)
    {
        var foreground = primary || danger ? _colors.OnAccent : active ? _colors.ActiveInk : _colors.Text;
        var (background, hover, pressed) = (danger, primary, active) switch
        {
            (true, _, _) => (_colors.DangerFill, _colors.DangerHover, _colors.DangerPressed),
            (_, true, _) => (_colors.Accent, _colors.AccentHover, _colors.AccentPressed),
            (_, _, true) => (_colors.Active, _colors.ActiveHover, _colors.ActivePressed),
            _ => (subtle ? Brushes.Transparent : _colors.Surface, _colors.ButtonHover, _colors.ButtonPressed)
        };
        var border = primary || danger || subtle || active ? Brushes.Transparent : _colors.Line;
        button.Foreground = foreground;
        button.Background = background;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        button.CornerRadius = new CornerRadius(6);
        button.MinHeight = 33;
        button.Padding = new Thickness(10, 6);
        button.VerticalAlignment = VerticalAlignment.Center;
        // Fluent applies these brushes to the content presenter during interaction.
        button.Resources["ButtonBackgroundPointerOver"] = hover;
        button.Resources["ButtonBackgroundPressed"] = pressed;
        button.Resources["ButtonBorderBrushPointerOver"] = border;
        button.Resources["ButtonBorderBrushPressed"] = border;
        button.Resources["ButtonForegroundPointerOver"] = foreground;
        button.Resources["ButtonForegroundPressed"] = foreground;
        button.Resources["ButtonForegroundDisabled"] = _colors.Muted;
    }

    private static StackPanel Stack(double spacing, params Control[] controls)
    {
        var stack = new StackPanel { Spacing = spacing };
        foreach (var control in controls) stack.Children.Add(control);
        return stack;
    }

    private static StackPanel Row(double spacing, params Control[] controls)
    {
        var row = Stack(spacing, controls);
        row.Orientation = Orientation.Horizontal;
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    private static Grid Across(Control left, Control right, string columns = "*,Auto")
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns) };
        Put(grid, left, 0);
        Put(grid, right, 1);
        return grid;
    }

    private static void Put(Grid grid, Control control, int column = 0, int row = 0)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    private static readonly Dictionary<string, string> Icons = new()
    {
        ["arrow"] = "M 3,12 L 20,12 M 14,6 L 20,12 L 14,18",
        ["resize"] = "M 3,10 L 3,4 L 9,4 M 4,5 L 10,11 M 21,14 L 21,20 L 15,20 M 20,19 L 14,13",
        ["savings"] = "M 3,4 L 3,20 L 21,20 M 6,7 L 11,12 L 14,9 L 21,16 M 16,16 L 21,16 L 21,11",
        ["layers"] = "M 3,7 L 12,3 L 21,7 L 12,12 Z M 3,12 L 12,17 L 21,12 M 3,17 L 12,22 L 21,17",
        ["zoom"] = "M 16,16 L 21,21 M 17,10 A 7,7 0 1 1 3,10 A 7,7 0 0 1 17,10 M 7,10 L 13,10 M 10,7 L 10,13",
        ["link"] = "M 8,16 L 16,8 M 9,7 L 12,4 A 5,5 0 0 1 19,11 L 16,14 M 15,17 L 12,20 A 5,5 0 0 1 5,13 L 8,10",
        ["hand"] = "M 8,12 L 8,6 Q 9,3 11,6 L 11,10 L 11,4 Q 12,1 14,4 L 14,10 L 14,6 Q 16,3 17,6 L 17,11 L 17,9 Q 19,7 20,9 L 20,15 Q 20,21 15,21 L 12,21 Q 9,21 8,18 L 4,13 Q 3,9 6,11 L 8,13 Z",
        ["display"] = "M 3,4 L 21,4 L 21,17 L 3,17 Z M 12,17 L 12,21 M 7,21 L 17,21",
        ["cpu"] = "M 6,6 L 18,6 L 18,18 L 6,18 Z M 9,2 L 9,6 M 15,2 L 15,6 M 9,18 L 9,22 M 15,18 L 15,22 M 2,9 L 6,9 M 2,15 L 6,15 M 18,9 L 22,9 M 18,15 L 22,15",
        ["refresh"] = "M 20,4 L 20,10 L 14,10 M 20,10 A 8,8 0 1 0 19,17",
        ["info"] = "M 21,12 A 9,9 0 1 1 3,12 A 9,9 0 0 1 21,12 M 12,11 L 12,17 M 12,7 L 12,8",
        ["compare"] = "M 3,5 L 21,5 L 21,19 L 3,19 Z M 12,3 L 12,21 M 5,15 L 8,12 L 11,15 M 14,13 L 17,10 L 20,14",
        ["folder"] = "M 3,7 L 3,5 L 9,5 L 11,8 L 21,8 L 21,19 L 3,19 Z",
        ["openFolder"] = "M 3,19 L 3,5 L 9,5 L 11,8 L 20,8 L 20,11 M 3,19 L 7,11 L 22,11 L 18,19 Z",
        ["sliders"] = "M 4,6 L 12,6 M 16,6 L 20,6 M 4,12 L 7,12 M 11,12 L 20,12 M 4,18 L 12,18 M 16,18 L 20,18 M 12,4 L 16,4 L 16,8 L 12,8 Z M 7,10 L 11,10 L 11,14 L 7,14 Z M 12,16 L 16,16 L 16,20 L 12,20 Z",
        ["checklist"] = "M 3,6 L 5,8 L 8,4 M 11,6 L 21,6 M 3,12 L 5,14 L 8,10 M 11,12 L 21,12 M 3,18 L 5,20 L 8,16 M 11,18 L 21,18",
        ["settings"] = "M 10,2.5 L 14,2.5 L 14.8,5.2 L 16.8,6.3 L 19.6,5.7 L 21.6,9.1 L 19.6,11 L 19.6,13 L 21.6,14.9 L 19.6,18.3 L 16.8,17.7 L 14.8,18.8 L 14,21.5 L 10,21.5 L 9.2,18.8 L 7.2,17.7 L 4.4,18.3 L 2.4,14.9 L 4.4,13 L 4.4,11 L 2.4,9.1 L 4.4,5.7 L 7.2,6.3 L 9.2,5.2 Z M 9,12 A 3,3 0 1 0 15,12 A 3,3 0 1 0 9,12",
        ["plus"] = "M 12,5 L 12,19 M 5,12 L 19,12",
        ["cross"] = "M 6,6 L 18,18 M 18,6 L 6,18",
        ["minimize"] = "M 4,12 L 20,12",
        ["more"] = "M 3.5,12 A 1.5,1.5 0 1 0 6.5,12 A 1.5,1.5 0 1 0 3.5,12 M 10.5,12 A 1.5,1.5 0 1 0 13.5,12 A 1.5,1.5 0 1 0 10.5,12 M 17.5,12 A 1.5,1.5 0 1 0 20.5,12 A 1.5,1.5 0 1 0 17.5,12",
        ["tag"] = "M 3,4 L 12,4 L 21,13 L 13,21 L 3,11 Z M 6.5,8 A 1.5,1.5 0 1 0 9.5,8 A 1.5,1.5 0 1 0 6.5,8",
        ["shield"] = "M 12,3 L 20,6 L 20,11 Q 20,17 12,21 Q 4,17 4,11 L 4,6 Z M 8,12 L 11,15 L 16,9",
        ["image"] = "M 3,4 L 21,4 L 21,20 L 3,20 Z M 3,16 L 9,10 L 13,14 L 16,11 L 21,17 M 15,8 L 16,8",
        ["check"] = "M 5,12 L 9,16 L 19,6",
        ["file"] = "M 5,3 L 15,3 L 19,7 L 19,21 L 5,21 Z M 15,3 L 15,7 L 19,7 M 8,12 L 16,12 M 8,16 L 16,16",
        ["left"] = "M 14,6 L 8,12 L 14,18",
        ["right"] = "M 10,6 L 16,12 L 10,18",
        ["down"] = "M 6,9 L 12,15 L 18,9"
    };

    internal static Color LightAccent { get; } = Color.Parse("#15803D");
    internal static Color DarkAccent { get; } = Color.Parse("#4ADE80");

    private sealed partial class Palette
    {
        private readonly List<(SolidColorBrush Brush, Color Light, Color Dark, bool Semantic)> _brushes = [];
        public IBrush Canvas { get; }
        public IBrush Surface { get; }
        public IBrush Subtle { get; }
        public IBrush Line { get; }
        public IBrush Text { get; }
        public IBrush Muted { get; }
        public IBrush ButtonHover { get; }
        public IBrush ButtonPressed { get; }
        public IBrush Accent { get; }
        public IBrush AccentHover { get; }
        public IBrush AccentPressed { get; }
        public IBrush OnAccent { get; }
        public IBrush Active { get; }
        public IBrush ActiveHover { get; }
        public IBrush ActivePressed { get; }
        public IBrush ActiveInk { get; }
        public IBrush ModifiedFill { get; }
        public IBrush ModifiedInk { get; }
        public IBrush DangerFill { get; }
        public IBrush DangerHover { get; }
        public IBrush DangerPressed { get; }
        public IBrush Warning { get; }
        public IBrush Success { get; }
        public IBrush Band { get; }
        public IBrush OnBand { get; }
        public IBrush BandMuted { get; }
        public SolidColorBrush BandTrack { get; }
        public SolidColorBrush CompareFrame { get; } = new();
        public SolidColorBrush Lime { get; }
        public IBrush OnLime { get; }
        public IBrush LimeHover { get; }
        public IBrush LimePressed { get; }

        public Palette()
        {
            Canvas = Pair("#F4F5F7", "#141619");
            Surface = Pair("#FFFFFF", "#1E2024");
            Subtle = Pair("#ECEEF2", "#181A1E");
            Line = Pair("#DCDFE6", "#2E323A");
            Text = Pair("#16181D", "#F3F4F6");
            Muted = Pair("#59606D", "#9BA3B0");
            ButtonHover = Pair("#E4E7ED", "#2A2D34");
            ButtonPressed = Pair("#D6DAE2", "#343842");
            Accent = Pair(LightAccent, DarkAccent);
            AccentHover = Pair("#1B9347", "#86EFAC");
            AccentPressed = Pair("#14532D", "#22C55E");
            OnAccent = Pair("#FFFFFF", "#052010");
            Active = Pair("#E6F4EC", "#193524");
            ActiveHover = Pair("#D5ECE0", "#21442F");
            ActivePressed = Pair("#C3E3D2", "#285239");
            ActiveInk = Pair("#15803D", "#6EE7A0");
            ModifiedFill = Pair("#FEF3C7", "#3A2D0B", semantic: true);
            ModifiedInk = Pair("#92400E", "#FCD34D", semantic: true);
            DangerFill = Pair("#C93B3B", "#F87171", semantic: true);
            DangerHover = Pair("#B32D2D", "#FCA5A5", semantic: true);
            DangerPressed = Pair("#992323", "#EF4444", semantic: true);
            Warning = Pair("#9A5B00", "#FBBF24", semantic: true);
            Success = Pair("#15803D", "#4ADE80", semantic: true);
            LimePressed = Pair("#84CC16", "#84CC16");
            LimeHover = Pair("#BEF264", "#BEF264");
            OnLime = Pair("#122408", "#122408");
            Lime = Pair("#A3E635", "#A3E635");
            BandTrack = Pair("#2C3039", "#252932");
            BandMuted = Pair("#A1A8B5", "#A1A8B5");
            OnBand = Pair("#F4F6F8", "#F4F6F8");
            Band = Pair("#181A1F", "#101216");
        }

        private SolidColorBrush Pair(string light, string dark, bool semantic = false) => Pair(Color.Parse(light), Color.Parse(dark), semantic);

        private SolidColorBrush Pair(Color light, Color dark, bool semantic = false)
        {
            var brush = new SolidColorBrush(light);
            _brushes.Add((brush, light, dark, semantic));
            return brush;
        }

        public void Apply(bool dark, string accentTheme, HslColor? systemHue, string intensity)
        {
            var tints = ResolveTints(accentTheme, systemHue, dark);
            foreach (var entry in _brushes)
            {
                var color = dark ? entry.Dark : entry.Light;
                if (tints is not null && tints.TryGetValue(entry.Brush, out var tint)) color = tint;
                if (!entry.Semantic) color = WithIntensity(color, intensity);
                if (entry.Brush.Color != color) entry.Brush.Color = color;
            }
            // Accent the frame while keeping the area behind the image neutral.
            CompareFrame.Color = Blend(BandTrack.Color, Lime.Color, .14);
        }
    }
}
