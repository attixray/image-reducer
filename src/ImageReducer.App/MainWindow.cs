using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ImageReducer.Batch;
using static ImageReducer.App.ProfileNames;

namespace ImageReducer.App;

internal sealed partial class MainWindow : Window
{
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
    private bool _permanent;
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
    private readonly Palette _colors = new();

    private static readonly StringComparer PathComparer = StringComparer.Ordinal;

    public MainWindow()
    {
        Title = F("Image Reducer {0}", ApplicationUpdates.CurrentVersion);
        using (var icon = typeof(MainWindow).Assembly.GetManifestResourceStream("ImageReducer.App.Assets.ImageReducer.ico")!)
            Icon = new WindowIcon(icon);
        Width = 1256;
        Height = 865;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI, Arial");
        FontSize = 13;
        _state = AppState.Load(out _notice);
        _sourcesExpanded = !_state.RememberSourcesPanelState || _state.SourcesPanelExpanded;
        _fileHandlingExpanded = !_state.RememberFileHandlingPanelState || _state.FileHandlingPanelExpanded;
        _mode = _state.LastMode is "move" or "inplace" ? _state.LastMode : "copy";
        _output = DefaultOutputFolder;
        _saved = AllProfiles.FirstOrDefault(item => SameName(item.Rules.Name, _state.ActiveProfile)) ?? AllProfiles.First();
        _profile = _saved.Rules;
        _recursive = _saved.Recursive;
        _recycleOther = _saved.RecycleOther;
        _moveOtherImages = _saved.MoveOtherImages;
        _moveOtherFiles = _saved.MoveOtherFiles;
        ApplyTheme();
        WindowsWindowBehavior.FollowTitleBarTheme(this);
        ActualThemeVariantChanged += (_, _) => RenderWorkspace();
        Closed += (_, _) =>
        {
            _inventoryCancel?.Cancel();
            _previewProbeCancel?.Cancel();
        };
        Opened += RecoverOnStartup;
        RenderWorkspace();
    }

    private IEnumerable<ProfileEntry> AllProfiles => Presets.All.Select(ProfileEntry.FromPreset).Concat(_state.Profiles);
    private bool Modified => _saved != CurrentProfile;
    private ProfileEntry CurrentProfile => new(_profile, _recursive, _recycleOther, _moveOtherImages, _moveOtherFiles);
    private bool IsCustom => _state.Profiles.Any(profile => SameName(profile.Rules.Name, _saved.Rules.Name));

    private void ApplyTheme() => RequestedThemeVariant = _state.Theme switch
    {
        "light" => ThemeVariant.Light,
        "dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default
    };

    private void RenderWorkspace()
    {
        var offset = _mainScroll?.Offset ?? default;
        _colors.Apply(ActualThemeVariant == ThemeVariant.Dark);
        Background = _colors.Canvas;
        Foreground = _colors.Text;

        _noticeHost = new ContentControl { Margin = new Thickness(18, 10, 18, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        RefreshNotice();

        var setup = BuildSetup();
        setup.Margin = new Thickness(18, 12, 18, 16);
        _mainScroll = new ScrollViewer { Content = setup, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (offset.Y > 0)
        {
            var scroll = _mainScroll;
            scroll.Loaded += (_, _) => scroll.Offset = offset;
        }

        _reviewButton = ActionButton(T("Start conversion…"), ReviewAsync, primary: true, icon: "checklist");
        _reviewButton.HorizontalAlignment = HorizontalAlignment.Right;
        _reviewButton.HotKey = new KeyGesture(Key.Enter, KeyModifiers.Control);
        var preferences = ActionButton(T("Preferences"), ShowPreferencesAsync, icon: "settings", subtle: true);
        preferences.HorizontalAlignment = HorizontalAlignment.Left;
        preferences.HotKey = new KeyGesture(Key.OemComma, KeyModifiers.Control);
        var footer = new Border
        {
            Child = Across(preferences, _reviewButton), Padding = new Thickness(18, 8), Background = _colors.Surface,
            BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 1, 0, 0)
        };
        var workspace = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Put(workspace, _noticeHost);
        Put(workspace, _mainScroll, 0, 1);
        Put(workspace, footer, 0, 2);
        Content = workspace;
        UpdateRuleStatus();
    }

    private Control BuildSetup()
    {
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("1.25*,*"), ColumnSpacing = 14,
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
            var stacked = width < 810;
            Grid.SetColumnSpan(files, stacked ? 2 : 1);
            Grid.SetColumn(rules, stacked ? 0 : 1);
            Grid.SetColumnSpan(rules, stacked ? 2 : 1);
            Grid.SetRow(rules, stacked ? 1 : 0);
            layout.RowSpacing = stacked ? 14 : 0;
        }
        ArrangeCards((ClientSize.Width > 0 ? ClientSize.Width : Width) - 36);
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
            _inventoryLoading ? T("Listing source files…") : null;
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

    private TextBlock Text(string? text, double size = 13, FontWeight? weight = null, bool muted = false, bool wrap = false)
        => new()
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeight.Normal,
            Foreground = muted ? _colors.Muted : _colors.Text, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
        };

    private TextBlock Hint(string text) => Text(text, 12, muted: true, wrap: true);

    private Border Surface(Control content, Thickness? padding = null) => new()
    {
        Child = content, Padding = padding ?? new Thickness(15), Background = _colors.Surface,
        BorderBrush = _colors.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11),
        VerticalAlignment = VerticalAlignment.Top
    };

    private Border Divider() => new() { Height = 1, Background = _colors.Line };

    private Control SectionTitle(string label, string icon) => Row(8, LineIcon(icon), Text(label, 16, FontWeight.SemiBold));

    private Border WorkspacePanel(string label, string icon, Control body, bool expanded, Func<bool, Task> expansionChanged,
        Control? headerActions = null)
    {
        var chevron = LineIcon("right", size: 14, inheritForeground: true);
        var rotation = new RotateTransform();
        chevron.RenderTransform = rotation;
        var toggle = ActionButton(label, subtle: true);
        toggle.Content = Row(6, chevron, SectionTitle(label, icon));
        toggle.HorizontalAlignment = HorizontalAlignment.Stretch;
        toggle.HorizontalContentAlignment = HorizontalAlignment.Left;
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
        var header = headerActions is null ? (Control)toggle : Across(toggle, headerActions);
        return Surface(Stack(13, header, body));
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
        ["shield"] = "M 12,3 L 20,6 L 20,11 Q 20,17 12,21 Q 4,17 4,11 L 4,6 Z M 8,12 L 11,15 L 16,9",
        ["image"] = "M 3,4 L 21,4 L 21,20 L 3,20 Z M 3,16 L 9,10 L 13,14 L 16,11 L 21,17 M 15,8 L 16,8",
        ["check"] = "M 5,12 L 9,16 L 19,6",
        ["file"] = "M 5,3 L 15,3 L 19,7 L 19,21 L 5,21 Z M 15,3 L 15,7 L 19,7 M 8,12 L 16,12 M 8,16 L 16,16",
        ["left"] = "M 14,6 L 8,12 L 14,18",
        ["right"] = "M 10,6 L 16,12 L 10,18",
        ["down"] = "M 6,9 L 12,15 L 18,9"
    };

    internal static Color LightAccent { get; } = Color.Parse("#755C53");
    internal static Color DarkAccent { get; } = Color.Parse("#BFA599");

    private sealed class Palette
    {
        private readonly List<(SolidColorBrush Brush, Color Light, Color Dark)> _brushes = [];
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

        public Palette()
        {
            Canvas = Pair("#F5F5F5", "#1B1B1D");
            Surface = Pair("#FFFFFF", "#262628");
            Subtle = Pair("#F3F3F4", "#303033");
            Line = Pair("#D9D9DC", "#454549");
            Text = Pair("#252527", "#EFEFF0");
            Muted = Pair("#5B5B61", "#BFBFC4");
            ButtonHover = Pair("#DEDEE2", "#3A3A3F");
            ButtonPressed = Pair("#D3D3D8", "#48484E");
            Accent = Pair(LightAccent, DarkAccent);
            AccentHover = Pair("#634A42", "#CEB5AA");
            AccentPressed = Pair("#543E37", "#A98B7F");
            OnAccent = Pair("#FFFFFF", "#252122");
            Active = Pair("#EAE5E3", "#3D3532");
            ActiveHover = Pair("#E0D6D2", "#4D403C");
            ActivePressed = Pair("#D6C8C1", "#5A4A44");
            ActiveInk = Pair("#664E46", "#DDC9C0");
            ModifiedFill = Pair("#FFF1BC", "#403409");
            ModifiedInk = Pair("#755300", "#FFE065");
            DangerFill = Pair("#864E4A", "#D69E98");
            DangerHover = Pair("#753E3A", "#E6ADA7");
            DangerPressed = Pair("#64322F", "#BE847E");
            Warning = Pair("#735B34", "#D9BF95");
            Success = Pair("#39654C", "#9BC7AF");
        }

        private SolidColorBrush Pair(string light, string dark) => Pair(Color.Parse(light), Color.Parse(dark));

        private SolidColorBrush Pair(Color light, Color dark)
        {
            var brush = new SolidColorBrush(light);
            _brushes.Add((brush, light, dark));
            return brush;
        }

        public void Apply(bool dark)
        {
            foreach (var entry in _brushes)
                entry.Brush.Color = dark ? entry.Dark : entry.Light;
        }
    }
}
