using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ImageReducer.Batch;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private async Task ShowPreferencesAsync()
    {
        var title = T("Preferences");
        var window = NewDialog(title, 1000, 668);
        var theme = _state.Theme;
        var accentTheme = _state.AccentTheme;
        var intensity = _state.ColorIntensity;
        var pictures = AppState.PicturesFolder;
        var input = BuildFolderPreference(window, pictures, isInput: true);
        var output = BuildFolderPreference(window, pictures, isInput: false);
        var sourcesLabel = T("Remember Sources state");
        var fileHandlingLabel = T("Remember Destination state");
        var panelDescription = T("Restore the expanded or collapsed panel.");
        var rememberSources = PreferenceSwitch(sourcesLabel, _state.RememberSourcesPanelState);
        var rememberFileHandling = PreferenceSwitch(fileHandlingLabel, _state.RememberFileHandlingPanelState);
        SetHelp(rememberSources, T("Restore the Sources panel when the app opens. If disabled, the panel starts expanded."));
        SetHelp(rememberFileHandling, T("Restore the Destination panel when the app opens. If disabled, the panel starts expanded."));
        var preventSleep = _state.PreventSleep;
        var background = _state.Background;
        var backgroundLabel = T("Background mode");
        var backgroundOption = PreferenceSwitch(backgroundLabel, background, value => background = value);
        var backgroundHelp = T("Sets image processing to below-normal CPU priority and processes one file at a time.");
        ToolTip.SetTip(backgroundOption, backgroundHelp);
        AutomationProperties.SetHelpText(backgroundOption, backgroundHelp);

        int available = BatchEngine.AvailableCpuCores;
        int maximum = available > 0 ? available : Math.Max(1, _state.MaxCpuCores ?? 1);
        int initialCores = Math.Clamp(_state.MaxCpuCores ?? Math.Max(1, maximum / 2), 1, maximum);
        var cores = Number(T("Maximum CPU cores"), initialCores, 1, maximum, compact: false);
        cores.Width = 124;
        cores.ShowButtonSpinner = true;
        cores.ParsingNumberStyle = NumberStyles.Integer;
        cores.ClipValueToMinMax = true;
        cores.Watermark = initialCores.ToString(CultureInfo.CurrentCulture);
        cores.IsEnabled = available > 0 && _state.LimitCpuCores;
        var limitLabel = T("Limit max usable CPU cores");
        var limit = PreferenceSwitch(limitLabel, _state.LimitCpuCores, enabled => cores.IsEnabled = available > 0 && enabled);
        limit.IsEnabled = available > 0 || _state.LimitCpuCores;
        var limitHelp = available > 0 ? T("Limits the total number of logical processors used by image processing.")
            : T("A processor limit is unavailable on this system.");
        SetHelp(limit, limitHelp);
        SetHelp(cores, limitHelp, showOnDisabled: true);
        int? DraftMaxCpuCores()
        {
            var count = (int)(cores.Value ?? initialCores);
            return available > 0 && (limit.IsChecked == true || count != initialCores) ? count : _state.MaxCpuCores;
        }
        string? DraftFixedFolder(ComboBox mode, TextBox field, bool wasRemembered, string? savedPath)
        {
            if (FolderPreferencePath(field) is { } path)
                return RememberLocation(mode) && !Path.IsPathFullyQualified(path) ? savedPath : path;
            if (RememberLocation(mode) || (!wasRemembered && savedPath is null)) return null;
            return string.IsNullOrEmpty(pictures) ? null : pictures;
        }

        string? DraftInputFolder() => DraftFixedFolder(input.Mode, input.Path, _state.RememberInputFolder, _state.FixedInputFolder);
        string? DraftOutputFolder() => DraftFixedFolder(output.Mode, output.Path, _state.RememberOutputFolder, _state.FixedOutputFolder);
        bool InvalidFixedFolder(ComboBox mode, string? draft, bool wasRemembered, string? savedPath) =>
            !RememberLocation(mode) && (draft is null ? wasRemembered || savedPath is not null : !Path.IsPathFullyQualified(draft));
        bool InputPreferenceModified() => RememberLocation(input.Mode) != _state.RememberInputFolder ||
            DraftInputFolder() != _state.FixedInputFolder;
        bool OutputPreferenceModified() => RememberLocation(output.Mode) != _state.RememberOutputFolder ||
            DraftOutputFolder() != _state.FixedOutputFolder;
        bool PreferencesModified() => theme != _state.Theme || accentTheme != _state.AccentTheme || intensity != _state.ColorIntensity ||
            InputPreferenceModified() || OutputPreferenceModified() ||
            (rememberSources.IsChecked == true) != _state.RememberSourcesPanelState ||
            (rememberFileHandling.IsChecked == true) != _state.RememberFileHandlingPanelState ||
            preventSleep != _state.PreventSleep || background != _state.Background ||
            (limit.IsChecked == true) != _state.LimitCpuCores || DraftMaxCpuCores() != _state.MaxCpuCores;

        var accentSelection = Hint("");
        var accentPicker = BuildAccentPreference(accentTheme, accentSelection, value => accentTheme = value);
        var workspace = Stack(0,
            PreferenceHeading(T("Appearance"), first: true),
            PreferenceRow(T("Appearance mode"), null, AppearanceOptions(T("Appearance mode"), theme, value => theme = value,
                ("system", T("System")), ("light", T("Light")), ("dark", T("Dark"))), minimumHeight: 36),
            Divider(),
            PreferenceRowWithHint(T("Accent color"), accentSelection, accentPicker, minimumHeight: 36),
            Divider(),
            PreferenceRow(T("Color intensity"), null, AppearanceOptions(T("Color intensity"), intensity, value => intensity = value,
                ("high", T("High")), ("mid", T("Mid")), ("low", T("Low"))), minimumHeight: 36),
            Divider(),
            PreferenceHeading(T("Folder locations")),
            input.Content,
            Divider(),
            output.Content,
            Divider(),
            PreferenceHeading(T("Panel state")),
            PreferenceRow(sourcesLabel, panelDescription, rememberSources),
            Divider(),
            PreferenceRow(fileHandlingLabel, panelDescription, rememberFileHandling));
        var preventSleepLabel = T("Prevent idle sleep during conversion");
        var performance = Stack(0,
            PreferenceHeading(T("Performance"), first: true),
            PreferenceRow(preventSleepLabel, null, PreferenceSwitch(preventSleepLabel, preventSleep, value => preventSleep = value)),
            Divider(),
            PreferenceRow(backgroundLabel, backgroundHelp, backgroundOption),
            Divider(),
            PreferenceRow(limitLabel, limitHelp, limit),
            Divider(),
            PreferenceRow(T("Maximum CPU cores"), available > 0 ? F("of {0}", available) : T("Unavailable"), cores));
        var updates = Stack(0,
            PreferenceHeading(T("Updates"), first: true),
            PreferenceRow(F("Installed version {0}", ApplicationUpdates.CurrentVersion), null,
                ActionButton(T("Check for updates"), () => ShowUpdatesAsync(window, PreferencesModified))));
        var sections = new[] { workspace, performance, updates, BuildAbout(window) };
        var tabs = new[] { (T("Workspace"), "display"), (T("Performance"), "cpu"), (T("Updates"), "refresh"), (T("About"), "info") };
        var navigation = new UniformGrid { Columns = 1, VerticalAlignment = VerticalAlignment.Top };
        var navigationButtons = new List<Button>();
        var pages = new Grid();
        foreach (var section in sections)
        {
            var page = Scroll(section);
            page.Padding = new Thickness(25, 18);
            pages.Children.Add(page);
        }

        void SelectPage(int selected)
        {
            for (int i = 0; i < navigationButtons.Count; i++)
            {
                var button = navigationButtons[i];
                var active = i == selected;
                StyleActionButton(button, subtle: !active, active: active);
                button.Padding = new Thickness(9, 6);
                button.MinHeight = 37;
                AutomationProperties.SetItemStatus(button, active ? T("Selected") : "");
                pages.Children[i].IsVisible = active;
            }
        }

        for (int i = 0; i < tabs.Length; i++)
        {
            int index = i;
            var (caption, icon) = tabs[i];
            var tab = ActionButton(caption, () => { SelectPage(index); return Task.CompletedTask; });
            tab.HorizontalAlignment = HorizontalAlignment.Stretch;
            tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            tab.Margin = new Thickness(0, 0, 0, 4);
            var label = Text(caption, 12.5, FontWeight.SemiBold);
            label.ClearValue(TextBlock.ForegroundProperty);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            var tabContent = Across(LineIcon(icon, size: 15, inheritForeground: true), label, "15,*");
            tabContent.ColumnSpacing = 7;
            tab.Content = tabContent;
            ToolTip.SetTip(tab, caption);
            navigationButtons.Add(tab);
            navigation.Children.Add(tab);
        }
        SelectPage(0);
        var save = ActionButton(T("OK"), async () =>
        {
            var inputFolder = DraftInputFolder();
            var outputFolder = DraftOutputFolder();
            if (InvalidFixedFolder(input.Mode, inputFolder, _state.RememberInputFolder, _state.FixedInputFolder) ||
                InvalidFixedFolder(output.Mode, outputFolder, _state.RememberOutputFolder, _state.FixedOutputFolder)) return;

            var outputPreferenceModified = OutputPreferenceModified();
            _state.Theme = theme;
            _state.AccentTheme = accentTheme;
            _state.ColorIntensity = intensity;
            _state.RememberInputFolder = RememberLocation(input.Mode);
            _state.RememberOutputFolder = RememberLocation(output.Mode);
            _state.RememberSourcesPanelState = rememberSources.IsChecked == true;
            _state.RememberFileHandlingPanelState = rememberFileHandling.IsChecked == true;
            _state.SourcesPanelExpanded = !_state.RememberSourcesPanelState || _sourcesExpanded;
            _state.FileHandlingPanelExpanded = !_state.RememberFileHandlingPanelState || _fileHandlingExpanded;
            _state.FixedInputFolder = inputFolder;
            _state.FixedOutputFolder = outputFolder;
            if (!_state.RememberInputFolder) _state.LastSource = null;
            if (!_state.RememberOutputFolder) _state.LastOutput = null;
            _state.PreventSleep = preventSleep;
            _state.Background = background;
            _state.LimitCpuCores = limit.IsChecked == true;
            _state.MaxCpuCores = DraftMaxCpuCores();
            window.Close();
            ApplyTheme();
            await PersistAsync();
            if (outputPreferenceModified) await ApplyPreferredOutputAsync();
        }, primary: true);

        void ValidatePreferences()
        {
            input.Error.IsVisible = InvalidFixedFolder(input.Mode, DraftInputFolder(), _state.RememberInputFolder, _state.FixedInputFolder);
            output.Error.IsVisible = InvalidFixedFolder(output.Mode, DraftOutputFolder(), _state.RememberOutputFolder, _state.FixedOutputFolder);
            save.IsEnabled = !input.Error.IsVisible && !output.Error.IsVisible;
        }
        input.Path.TextChanged += (_, _) => ValidatePreferences();
        input.Mode.SelectionChanged += (_, _) => ValidatePreferences();
        output.Path.TextChanged += (_, _) => ValidatePreferences();
        output.Mode.SelectionChanged += (_, _) => ValidatePreferences();
        ValidatePreferences();

        var sidebar = new Border
        {
            Child = navigation, Background = _colors.Subtle, BorderBrush = _colors.Line,
            Padding = new Thickness(11, 16, 11, 12)
        };
        var settings = new Grid
        {
            Background = _colors.Canvas,
            ColumnDefinitions = new ColumnDefinitions("204,*"),
            RowDefinitions = new RowDefinitions("Auto,*")
        };
        Put(settings, sidebar);
        Put(settings, pages, 1, 1);

        bool? compact = null;
        void UpdateNavigation(double width)
        {
            bool narrow = width < 640;
            if (narrow == compact) return;
            compact = narrow;
            settings.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 204);
            Grid.SetColumnSpan(sidebar, narrow ? 2 : 1);
            Grid.SetRowSpan(sidebar, narrow ? 1 : 2);
            Grid.SetRow(pages, narrow ? 1 : 0);
            Grid.SetRowSpan(pages, narrow ? 1 : 2);
            navigation.Columns = narrow ? tabs.Length : 1;
            sidebar.BorderThickness = narrow ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
            sidebar.Padding = narrow ? new Thickness(10, 7, 10, 3) : new Thickness(11, 16, 11, 12);
            foreach (ScrollViewer page in pages.Children)
                page.Padding = narrow ? new Thickness(15, 11) : new Thickness(25, 18);
        }

        StyleDialogDone(save);
        save.MinWidth = 72;
        save.MinHeight = 32;
        save.Padding = new Thickness(10, 4);
        save.HorizontalAlignment = HorizontalAlignment.Right;
        save.HorizontalContentAlignment = HorizontalAlignment.Center;
        var footer = WorkspaceDialogFooter(save);
        footer.Padding = new Thickness(16, 6);
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Put(layout, settings);
        Put(layout, footer, 0, 1);
        window.SizeChanged += (_, args) => UpdateNavigation(args.NewSize.Width);
        UpdateNavigation(window.Width);
        window.Content = layout;
        await window.ShowDialog(this);
    }

    private Control PreferenceHeading(string label, bool first = false)
    {
        var heading = Text(label, 18, FontWeight.SemiBold, wrap: true);
        heading.Margin = new Thickness(0, first ? 0 : 17, 0, 4);
        AutomationProperties.SetHeadingLevel(heading, 2);
        return heading;
    }

    private Control PreferenceRow(string label, string? description, Control input, double minimumHeight = 58) =>
        PreferenceRowWithHint(label, description is null ? null : Hint(description), input, minimumHeight);

    private Control PreferenceRowWithHint(string label, TextBlock? description, Control input, double minimumHeight)
    {
        var title = Text(label, weight: FontWeight.SemiBold, wrap: true);
        var caption = description is null ? (Control)title : Stack(3, title, description);
        caption.VerticalAlignment = VerticalAlignment.Center;
        input.VerticalAlignment = VerticalAlignment.Center;
        input.HorizontalAlignment = HorizontalAlignment.Right;
        var row = Across(caption, input);
        row.ColumnSpacing = 12;
        row.MinHeight = minimumHeight;
        row.Margin = new Thickness(0, 4);
        return row;
    }

    private ToggleSwitch PreferenceSwitch(string label, bool enabled, Action<bool>? action = null)
    {
        var toggle = new ToggleSwitch
        {
            IsChecked = enabled, OnContent = null, OffContent = null,
            MinHeight = 24, MinWidth = 0, Padding = new Thickness(0)
        };
        AutomationProperties.SetName(toggle, label);
        if (action is not null) toggle.IsCheckedChanged += (_, _) => action(toggle.IsChecked == true);
        return toggle;
    }

    private Control AppearanceOptions(string label, string selected, Action<string> change, params (string Key, string Caption)[] options)
    {
        var grid = new UniformGrid { Columns = options.Length };
        var buttons = new List<Button>();
        foreach (var (key, caption) in options)
        {
            var button = ActionButton(caption, () =>
            {
                selected = key;
                change(key);
                UpdateSelection();
                return Task.CompletedTask;
            });
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetName(button, F("{0} — {1}", label, caption));
            buttons.Add(button);
            grid.Children.Add(button);
        }

        void UpdateSelection()
        {
            for (int i = 0; i < options.Length; i++)
            {
                var active = options[i].Key == selected;
                var button = buttons[i];
                StyleActionButton(button, subtle: !active);
                button.Padding = new Thickness(9, 2);
                button.MinHeight = 25;
                button.CornerRadius = new CornerRadius(4);
                AutomationProperties.SetItemStatus(button, active ? T("Selected") : "");
            }
        }

        UpdateSelection();
        return new Border
        {
            Child = grid, Background = _colors.Subtle, BorderBrush = _colors.Line,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(2)
        };
    }

    private Control BuildAccentPreference(string selected, TextBlock selection, Action<string> change)
    {
        var options = new[]
        {
            ("green", T("Green")), ("orange", T("Orange")), ("blue", T("Blue")),
            ("teal", T("Teal")), ("purple", T("Purple")), ("rose", T("Rose")),
            ("gray", T("Gray")), ("system", T("System"))
        };
        var swatches = Row(4);
        var buttons = new List<Button>();
        foreach (var (key, caption) in options)
        {
            var button = ActionButton(caption, () =>
            {
                selected = key;
                change(key);
                UpdateSelection();
                return Task.CompletedTask;
            });
            var system = key == "system";
            button.Width = system ? 59 : 28;
            button.Height = 30;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            var swatchSize = system ? 11 : 17;
            var swatch = new Border
            {
                Width = swatchSize, Height = swatchSize, Background = new SolidColorBrush(AccentPreview(key)),
                CornerRadius = new CornerRadius(system ? 3 : 9)
            };
            if (system)
            {
                var label = Text(caption, 11);
                label.ClearValue(TextBlock.ForegroundProperty);
                button.Content = Row(4, swatch, label);
            }
            else button.Content = swatch;

            AutomationProperties.SetName(button, F("{0} — {1}", T("Accent color"), caption));
            SetHelp(button, system ? T("Use the Windows accent color.") : caption);
            buttons.Add(button);
            swatches.Children.Add(button);
        }

        void UpdateSelection()
        {
            for (int i = 0; i < options.Length; i++)
            {
                var (key, caption) = options[i];
                var active = selected == key;
                var button = buttons[i];
                StyleActionButton(button, subtle: !active, active: active);
                button.Padding = new Thickness(0);
                button.MinHeight = 0;
                if (active)
                {
                    button.BorderBrush = _colors.ActiveInk;
                    button.Resources["ButtonBorderBrushPointerOver"] = _colors.ActiveInk;
                    button.Resources["ButtonBorderBrushPressed"] = _colors.ActiveInk;
                    selection.Text = caption;
                }
                AutomationProperties.SetItemStatus(button, active ? T("Selected") : "");
            }
        }

        UpdateSelection();
        return new Border
        {
            Child = swatches, Background = _colors.Subtle, BorderBrush = _colors.Line,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(2)
        };
    }

    private Control WorkspaceDialogHeading(Window window, string title, string trail)
    {
        var close = ActionButton(T("Close window"), () => CloseAsync(window));
        close.Content = LineIcon("cross", size: 14, inheritForeground: true);
        close.Width = 34;
        close.Padding = new Thickness(0);
        close.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTip.SetTip(close, T("Close window"));
        var trailLabel = Text(trail, 12, muted: true);
        trailLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(trailLabel, trail);
        var breadcrumb = Across(LineIcon("folder", size: 14), trailLabel, "Auto,*");
        breadcrumb.ColumnSpacing = 7;

        var heading = Text(title, 31, FontWeight.SemiBold, wrap: true);
        AutomationProperties.SetHeadingLevel(heading, 1);
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowSpacing = 7, ColumnSpacing = 10 };
        Put(content, breadcrumb);
        Put(content, heading, 0, 1);
        Put(content, close, 1, 1);
        return new Border { Background = _colors.Canvas, Child = content, Padding = new Thickness(26, 19, 26, 16) };
    }

    private Border WorkspaceDialogFooter(Control content) => new()
    {
        Child = content, Background = _colors.Surface, Padding = new Thickness(26, 12),
        BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 1, 0, 0)
    };

    private void StyleDialogDone(Button button)
    {
        button.Background = _colors.Band;
        button.Foreground = _colors.OnBand;
        button.Resources["ButtonForegroundPointerOver"] = _colors.OnBand;
        button.Resources["ButtonForegroundPressed"] = _colors.OnBand;
        button.Resources["ButtonBackgroundDisabled"] = _colors.Subtle;
        button.Resources["ButtonBackgroundPointerOver"] = _colors.BandTrack;
        button.Resources["ButtonBackgroundPressed"] = _colors.BandTrack;
    }

    private static bool RememberLocation(ComboBox mode) => mode.SelectedIndex == 0;

    private (Control Content, ComboBox Mode, TextBox Path, TextBlock Error) BuildFolderPreference(Window window, string? pictures, bool isInput)
    {
        var title = isInput ? T("Input folder") : T("Output folder");
        var description = isInput ? T("Used when browsing for source files.") : T("Used when browsing for a destination.");
        var pathLabel = isInput ? T("Fixed input folder") : T("Fixed output folder");
        var browseLabel = isInput ? T("Browse for fixed input folder") : T("Browse for fixed output folder");
        var remember = isInput ? _state.RememberInputFolder : _state.RememberOutputFolder;
        var path = isInput ? _state.FixedInputFolder : _state.FixedOutputFolder;
        var mode = Select(title, remember ? "remember" : "fixed", _ => { },
            ("remember", T("Remember last location")), ("fixed", T("Use a fixed folder")));

        var field = new TextBox
        {
            Text = path, Watermark = string.IsNullOrEmpty(pictures) ? T("Pictures") : pictures, MinWidth = 0,
            MinHeight = 33, FontSize = 12, Padding = new Thickness(7, 4), VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(field, pathLabel);
        var browse = ActionButton(T("Browse…"), async () =>
        {
            var provider = window.StorageProvider;
            using var start = await StartFolderAsync(FolderPreferencePath(field), provider);
            var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = browseLabel, AllowMultiple = false, SuggestedStartLocation = start
            });
            foreach (var folder in folders)
            {
                using (folder)
                {
                    if (folder.TryGetLocalPath() is { } local) field.Text = local;
                }
            }
        });
        AutomationProperties.SetName(browse, browseLabel);
        var editor = Across(field, browse);
        editor.ColumnSpacing = 8;
        editor.Margin = new Thickness(0, 0, 0, 8);
        var error = Hint(T("Enter a full folder path."));
        error.Foreground = _colors.Warning;
        error.Margin = new Thickness(0, 0, 0, 8);
        mode.SelectionChanged += (_, _) => editor.IsVisible = !RememberLocation(mode);
        editor.IsVisible = !RememberLocation(mode);
        return (Stack(0, PreferenceRow(title, description, mode), editor, error), mode, field, error);
    }

    private static string? FolderPreferencePath(TextBox field) =>
        string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();

}
