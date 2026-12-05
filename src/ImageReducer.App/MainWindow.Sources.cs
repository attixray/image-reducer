using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using System.ComponentModel;
using ImageReducer.Batch.Files;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private const int SourceRowHeight = 32;
    private const double SourceMinimumHeightScale = 1.2;
    private ListBox? _sourceList;
    private Control? _sourceViewport;
    private int _shownSourceCount;
    private string _sourceFilter = "";
    private HashSet<ImageKind>? _sourceFormats;
    private static readonly (ImageKind Kind, string Label)[] SourceFormats =
    [
        (ImageKind.Jpeg, "JPEG (.jpg, .jpeg, .jpe, .jfif)"), (ImageKind.Png, "PNG (.png, .apng)"),
        (ImageKind.Jxl, "JPEG XL (.jxl)"), (ImageKind.WebP, "WebP (.webp)"),
        (ImageKind.Heif, "HEIC / HEIF (.heic, .heif, .hif)"), (ImageKind.Avif, "AVIF (.avif)")
    ];

    private Control BuildSources()
    {
        var addFolder = ActionButton(T("Add folder"), BrowseSourcesAsync, icon: "folder");
        addFolder.HotKey = new KeyGesture(Key.O, KeyModifiers.Control | KeyModifiers.Shift);
        var addFiles = ActionButton(T("Add files"), BrowseFilesAsync, icon: "plus");
        addFiles.HotKey = new KeyGesture(Key.O, KeyModifiers.Control);
        _sourceBody = Stack(10);
        var panel = WorkspacePanel(T("Sources"), "image", _sourceBody, _sourcesExpanded, expanded =>
        {
            _sourcesExpanded = expanded;
            if (!_state.RememberSourcesPanelState) return Task.CompletedTask;
            _state.SourcesPanelExpanded = expanded;
            return PersistAsync();
        }, Row(6, addFolder, addFiles));
        DragDrop.SetAllowDrop(panel, true);
        panel.AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            args.DragEffects = args.DataTransfer.TryGetFiles() is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        });
        panel.AddHandler(DragDrop.DropEvent, async (_, args) =>
        {
            args.Handled = true;
            if (args.DataTransfer.TryGetFiles() is { Length: > 0 } files)
                await AddSourcesAsync(files);
        });
        RenderSources();
        return panel;
    }

    private void RenderSources()
    {
        if (_sourceBody is null) return;
        _previewButton = null;
        _sourceList = null;
        _sourceViewport = null;
        _sourceBody.Children.Clear();
        if (_sources.Count == 0)
        {
            _sourceFilter = "";
            _sourceFormats = null;
            var icon = new Border
            {
                Width = 38, Height = 38, CornerRadius = new CornerRadius(8), Background = _colors.Active,
                Child = LineIcon("folder", _colors.ActiveInk, 21), VerticalAlignment = VerticalAlignment.Center
            };
            var heading = Text(T("Add your first source"), 15, FontWeight.SemiBold);
            var note = Hint(T("Choose files, select folders, or drop them here."));
            var empty = Row(12, icon, Stack(3, heading, note));
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            var well = new Border { Background = _colors.Subtle, CornerRadius = new CornerRadius(7), Child = empty };
            _sourceBody.Children.Add(SourceViewport(well, 100));
            _sourceBody.Children.Add(Hint(T("JPEG, WebP, PNG, JPEG XL, HEIC / HEIF and AVIF can be processed. Other files follow File handling.")));
            return;
        }

        var chips = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var path in _sources.Take(6))
        {
            var pathLabel = Text(DisplayName(path), 12, FontWeight.SemiBold);
            pathLabel.MaxWidth = 145;
            var chip = ActionButton(DisplayName(path), () => RemoveSourceAsync(path), icon: "cross", active: true);
            chip.Content = Row(5, LineIcon("cross", _colors.ActiveInk, 13), pathLabel);
            chip.Margin = new Thickness(0, 0, 6, 5);
            AutomationProperties.SetName(chip, F("Remove source {0}", path));
            ToolTip.SetTip(chip, F("Remove source {0}", path));
            chips.Children.Add(chip);
        }
        if (_sources.Count > 6)
        {
            var more = ActionButton(F("All sources ({0:N0})", _sources.Count), ShowSourceListAsync);
            more.Margin = new Thickness(0, 0, 0, 5);
            chips.Children.Add(more);
        }
        _sourceBody.Children.Add(chips);
        if (_inventoryLoading)
        {
            _sourceBody.Children.Add(SourceViewport(Stack(10, new ProgressBar { IsIndeterminate = true, Height = 3 },
                Hint(T("Listing source files…")))));
            return;
        }
        if (!string.IsNullOrEmpty(_inventoryIssue)) _sourceBody.Children.Add(Hint(_inventoryIssue));
        if (_inventory.Count == 0)
        {
            var note = Hint(T("No files are currently visible in these sources."));
            note.VerticalAlignment = VerticalAlignment.Top;
            _sourceBody.Children.Add(SourceViewport(new Border { Child = note }));
            return;
        }

        BuildSourceList(_sourceBody);
    }

    private void BuildSourceList(Panel body)
    {
        var list = new ListBox
        {
            AutoScrollToSelectedItem = false, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
        };
        _sourceList = list;
        AutomationProperties.SetName(list, T("Source files"));
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(Layoutable.MinHeightProperty, (double)SourceRowHeight),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)
            }
        });
        AddSelectionStyle(list, _colors.Active);
        AddSelectionStyle(list, _colors.ActiveHover, ":pointerover");
        AddSelectionStyle(list, _colors.ActivePressed, ":pressed");
        var filter = new TextBox
        {
            Text = _sourceFilter, Watermark = T("Filter files…"), MinHeight = 31, FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(filter, T("Filter files"));
        var formats = ActionButton(T("Formats"));
        var all = new CheckBox { Content = T("Include all"), IsThreeState = true, FontSize = 12 };
        AutomationProperties.SetName(all, T("Include all"));
        SetHelp(all, T("Changes selection for all files shown by the current filters."));
        var actions = Across(filter, Row(9, formats, all));
        actions.ColumnSpacing = 10;
        body.Children.Add(actions);
        var sizeHeader = Text(T("Size"), 11, FontWeight.SemiBold, true);
        var header = new Border
        {
            Padding = new Thickness(8, 4), Background = _colors.Subtle, CornerRadius = new CornerRadius(5),
            Child = InventoryColumns(new Border(), Text(T("File"), 11, FontWeight.SemiBold, true), sizeHeader)
        };
        var empty = Hint(T("No files match the filter."));
        empty.Margin = new Thickness(8, 7);
        empty.VerticalAlignment = VerticalAlignment.Top;
        body.Children.Add(Stack(0, header, SourceViewport(new Grid { Children = { list, empty } })));
        var totals = Text(null, 12, FontWeight.SemiBold, muted: true, wrap: true);
        IReadOnlyList<SourceFile> shown = [];
        var includeShown = ActionButton(T("Include only shown files"), () =>
        {
            var matches = shown.ToHashSet();
            SetSourceSelection(_inventory, matches.Contains);
            return Task.CompletedTask;
        });
        SetHelp(includeShown, T("Select the files that match both filters and exclude all other source files from the conversion."));
        _previewButton = ActionButton(T("Compare output quality"), PreviewSelectedOutputAsync, icon: "compare");
        _previewButton.HotKey = new KeyGesture(Key.P, KeyModifiers.Control);
        var sourceActions = Across(totals, Row(5, includeShown, _previewButton));
        sourceActions.ColumnSpacing = 8;
        body.Children.Add(sourceActions);

        var syncingHeader = false;
        void RefreshSelection()
        {
            syncingHeader = true;
            var selectedShown = ReferenceEquals(shown, _inventory) ? _inventory.Count - _excluded.Count : shown.Count(file => file.Included);
            all.IsEnabled = shown.Count > 0;
            all.IsChecked = selectedShown == 0 ? false : selectedShown == shown.Count ? true : null;
            syncingHeader = false;
            totals.Text = F("{0:N0} selected of {1:N0} files", _inventory.Count - _excluded.Count, _inventory.Count);
            if (_shownSourceCount != _inventory.Count) totals.Text += "  ·  " + F("{0:N0} shown", _shownSourceCount);
            UpdateRuleStatus();
        }

        void SetSourceSelection(IEnumerable<SourceFile> files, Func<SourceFile, bool> included)
        {
            foreach (var file in files)
            {
                bool include = included(file);
                if (include) _excluded.Remove(file.Path);
                else _excluded.Add(file.Path);
                file.Included = include;
            }
            RefreshSelection();
        }

        // A mixed header selects all with one click or Space. The checkbox's normal three-state cycle is overridden.
        all.IsCheckedChanged += (_, _) =>
        {
            if (syncingHeader) return;
            var include = shown.Any(file => !file.Included);
            SetSourceSelection(shown, _ => include);
        };
        list.ItemTemplate = new FuncDataTemplate<SourceFile>((file, _) =>
        {
            if (file is null) return new Border();
            var include = Check(null, file.Included, use =>
            {
                if (file.Included == use) return;
                file.Included = use;
                if (use) _excluded.Remove(file.Path);
                else _excluded.Add(file.Path);
                RefreshSelection();
            });
            include.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(SourceFile.Included))
            {
                Source = file, Mode = BindingMode.OneWay
            });
            include.GotFocus += (_, _) => list.SelectedItem = file;
            AutomationProperties.SetName(include, F("Include {0}", file.Relative));
            var name = Text(file.Relative, 12);
            ToolTip.SetTip(name, file.Path);
            var columns = InventoryColumns(include, name, Text(FormatBytes(file.Bytes), 12, muted: true));
            return new Border
            {
                Child = columns, Height = SourceRowHeight, Padding = new Thickness(8, 0),
                BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 0, 0, 1)
            };
        });
        list.SelectionChanged += (_, _) =>
        {
            if (!ReferenceEquals(_sourceList, list)) return;
            FocusSourceFile(list.SelectedItem as SourceFile);
        };

        void AlignSizeHeader() =>
            sizeHeader.Margin = new Thickness(0, 0, list.IsVisible && list.Bounds.Height < _shownSourceCount * SourceRowHeight ? 12 : 0, 0);

        void ApplyFilter()
        {
            var previous = _focusedSourceFile?.Path;
            _sourceFilter = filter.Text ?? "";
            var term = _sourceFilter.Trim();
            shown = _sourceFormats is null && term.Length == 0 ? _inventory :
                _inventory.Where(file => (_sourceFormats is null || file.ExtensionKind is { } kind && _sourceFormats.Contains(kind)) &&
                    file.Relative.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            _shownSourceCount = shown.Count;
            list.ItemsSource = shown;
            list.IsVisible = shown.Count > 0;
            empty.IsVisible = shown.Count == 0;
            includeShown.IsEnabled = shown.Count > 0;
            AlignSizeHeader();
            var focused = shown.FirstOrDefault(file => PathComparer.Equals(file.Path, previous)) ??
                shown.FirstOrDefault(IsConvertible);
            list.SelectedItem = focused;
            FocusSourceFile(focused);
            if (focused is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_sourceList, list) && ReferenceEquals(list.SelectedItem, focused))
                        list.ScrollIntoView(focused);
                }, DispatcherPriority.Loaded);
            }
            RefreshSelection();
        }
        list.SizeChanged += (_, _) => AlignSizeHeader();
        filter.TextChanged += (_, _) => ApplyFilter();
        AttachSourceFormatFlyout(formats, ApplyFilter);
        ApplyFilter();
    }

    private void AttachSourceFormatFlyout(Button button, Action applyFilter)
    {
        var label = Text(null, 12.5, FontWeight.SemiBold);
        label.ClearValue(TextBlock.ForegroundProperty);
        button.Content = Row(5, label, LineIcon("down", size: 12, inheritForeground: true));
        SetHelp(button, T("Filter the source list by file extension."));
        bool synchronizing = false;
        var checks = SourceFormats.Select(format => Check(T(format.Label), false)).ToArray();
        var all = ActionButton(T("All files"));
        var supported = ActionButton(T("All supported formats"));
        var clear = ActionButton(T("Clear"));
        all.Click += (_, _) => SelectFormats(null);
        supported.Click += (_, _) => SelectFormats(SourceFormats.Select(format => format.Kind).ToHashSet());
        clear.Click += (_, _) => SelectFormats([]);
        foreach (var (format, check) in SourceFormats.Zip(checks))
        {
            check.IsCheckedChanged += (_, _) =>
            {
                if (synchronizing) return;
                var selected = _sourceFormats ?? [];
                if (check.IsChecked == true) selected.Add(format.Kind);
                else selected.Remove(format.Kind);
                SelectFormats(selected);
            };
        }
        button.Flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            Content = Stack(7, Row(5, all, supported, clear), Divider(), Stack(2, checks))
        };
        UpdateFormats();

        void SelectFormats(HashSet<ImageKind>? selection)
        {
            _sourceFormats = selection;
            UpdateFormats();
            applyFilter();
        }

        void UpdateFormats()
        {
            synchronizing = true;
            for (int i = 0; i < checks.Length; i++) checks[i].IsChecked = _sourceFormats?.Contains(SourceFormats[i].Kind) == true;
            synchronizing = false;
            var description = _sourceFormats?.Count switch
            {
                null => T("All files"),
                0 => T("No formats"),
                var count when count == SourceFormats.Length => T("All supported formats"),
                var count => F("Formats · {0}", count)
            };
            label.Text = description;
            AutomationProperties.SetItemStatus(button, description);
            StyleActionButton(all, active: _sourceFormats is null);
            StyleActionButton(supported, active: _sourceFormats?.Count == SourceFormats.Length);
        }
    }

    private static void AddSelectionStyle(ListBox list, IBrush background, string? interaction = null)
    {
        list.Styles.Add(new Style(selector =>
        {
            var selected = selector.OfType<ListBoxItem>().Class(":selected");
            if (interaction is not null) selected = selected.Class(interaction);
            return selected.Template().OfType<ContentPresenter>();
        })
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, background) }
        });
    }

    private Control SourceViewport(Control content, double minimumHeight = 2 * SourceRowHeight)
    {
        content.MinHeight = minimumHeight;
        content.Height = minimumHeight;
        _sourceViewport = content;
        return content;
    }

    private void FitSourceHeight(Control card, double availableHeight)
    {
        if (_sourceViewport is not { IsArrangeValid: true } viewport || viewport.Bounds.Height <= 0) return;
        var chrome = card.Bounds.Height - viewport.Bounds.Height;
        var minimum = (chrome + viewport.MinHeight) * SourceMinimumHeightScale;
        var height = Math.Max(availableHeight, minimum) - chrome;
        if (Math.Abs(viewport.Height - height) < 0.5) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_sourcesExpanded && ReferenceEquals(viewport, _sourceViewport) && Math.Abs(viewport.Height - height) >= 0.5)
                viewport.Height = height;
        }, DispatcherPriority.Loaded);
    }

    private static Grid InventoryColumns(Control include, Control name, TextBlock size)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*,82") };
        size.TextAlignment = TextAlignment.Right;
        Put(grid, include, 0);
        Put(grid, name, 1);
        Put(grid, size, 2);
        return grid;
    }

    private async Task BrowseSourcesAsync()
    {
        using var start = await StartFolderAsync(PreferredInputFolder);
        var items = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Add source folders"), AllowMultiple = true, SuggestedStartLocation = start
        });
        await AddSourcesAsync(items);
    }

    private async Task BrowseFilesAsync()
    {
        using var start = await StartFolderAsync(PreferredInputFolder);
        var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("Add source files"), AllowMultiple = true, SuggestedStartLocation = start,
            FileTypeFilter = [FilePickerFileTypes.All, new FilePickerFileType(T("Processable images"))
                { Patterns = FileInventory.SupportedInputExtensions.Select(extension => "*" + extension).ToArray() }]
        });
        await AddSourcesAsync(items);
    }

    private string? PreferredInputFolder => _state.RememberInputFolder ? _state.LastSource : _state.FixedInputFolder;

    private async Task<IStorageFolder?> StartFolderAsync(string? path, IStorageProvider? storageProvider = null)
    {
        storageProvider ??= StorageProvider;
        if (path is not null && IsExistingFolder(path))
        {
            var folder = await storageProvider.TryGetFolderFromPathAsync(path);
            if (folder is not null) return folder;
        }
        return await storageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Pictures);
    }

    private static bool IsExistingFolder(string path) => Path.IsPathFullyQualified(path) && Directory.Exists(path);

    private async Task AddSourcesAsync(IEnumerable<IStorageItem> items)
    {
        var lastFolder = (string?)null;
        foreach (var source in items)
        {
            using (source)
            {
                if (source.TryGetLocalPath() is not { } local) continue;
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(local));
                if (_sources.Contains(path, PathComparer)) continue;
                _sources.Add(path);
                lastFolder = source is IStorageFolder ? path : Path.GetDirectoryName(path);
            }
        }
        if (lastFolder is null) return;
        if (_state.RememberInputFolder)
        {
            _state.LastSource = lastFolder;
            await PersistAsync();
        }
        await UpdateInventoryAsync();
    }

    private Task RemoveSourceAsync(string path)
    {
        _sources.Remove(path);
        return UpdateInventoryAsync();
    }

    private async Task ShowSourceListAsync()
    {
        var window = NewDialog(T("Source folders and files"), 660, 490);
        var paths = Stack(7);
        void Populate()
        {
            paths.Children.Clear();
            foreach (var path in _sources.ToArray())
            {
                var row = Across(Text(path, 12, wrap: true), ActionButton(T("Remove"), async () =>
                {
                    var refresh = RemoveSourceAsync(path);
                    Populate();
                    await refresh;
                }, icon: "cross"));
                paths.Children.Add(row);
            }
        }
        Populate();
        window.Content = DialogLayout(T("Source folders and files"), null, Scroll(paths),
            ActionButton(T("Done"), () => CloseAsync(window), primary: true));
        await window.ShowDialog(this);
    }

    private async Task UpdateInventoryAsync()
    {
        _inventoryCancel?.Cancel();
        _previewProbeCancel?.Cancel();
        var source = new CancellationTokenSource();
        _inventoryCancel = source;
        _inventoryLoading = _sources.Count > 0;
        _inventoryIssue = null;
        _inventory.Clear();
        RenderSources();
        UpdateRuleStatus();
        try
        {
            var folders = _sources.ToArray();
            var recursive = _recursive;
            var output = _mode == "inplace" ? null : _output;
            var result = await FileInventory.ListAsync(folders, output, recursive, source.Token);
            if (_inventoryCancel != source || source.IsCancellationRequested) return;
            _inventory.AddRange(result.Files.Select(file => new SourceFile(file, !_excluded.Contains(file.Path))));
            if (result.Issues.FirstOrDefault() is { } issue)
                _inventoryIssue = F("One or more sources could not be listed. {0}", issue.Reason);
            var visible = new HashSet<string>(_inventory.Select(file => file.Path), PathComparer);
            _excluded.RemoveWhere(path => !visible.Contains(path));
            if (_focusedSourceFile is { } focused && !visible.Contains(focused.Path)) _focusedSourceFile = null;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (_inventoryCancel == source) _inventoryIssue = F("One or more sources could not be listed. {0}", exception.Message);
        }
        finally
        {
            if (_inventoryCancel == source)
            {
                _inventoryCancel = null;
                _inventoryLoading = false;
                RenderSources();
                UpdateRuleStatus();
            }
            source.Dispose();
        }
    }

    private void FocusSourceFile(SourceFile? file)
    {
        if (ReferenceEquals(_focusedSourceFile, file)) return;
        _previewProbeCancel?.Cancel();
        _focusedSourceFile = file;
        UpdateWorkspaceActions();
        if (file is { CanPreview: null }) _ = ProbePreviewAsync(file);
    }

    private async Task ProbePreviewAsync(SourceFile file)
    {
        using var probe = new CancellationTokenSource();
        _previewProbeCancel = probe;
        try
        {
            var supported = await FileInventory.IsPreviewableAsync(file.Path, probe.Token);
            if (probe.IsCancellationRequested) return;
            file.CanPreview = supported;
            if (ReferenceEquals(file, _focusedSourceFile)) UpdateWorkspaceActions();
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
        finally
        {
            if (_previewProbeCancel == probe) _previewProbeCancel = null;
        }
    }

    private static bool IsConvertible(SourceFile file) => file.CanPreview == true;
    private static string DisplayName(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    private static string FormatBytes(long bytes)
    {
        var value = Math.Abs((double)bytes);
        return value switch
        {
            >= 1e9 => F("{0:0.##} GB", bytes / 1e9),
            >= 1e6 => F("{0:0.##} MB", bytes / 1e6),
            >= 1e3 => F("{0:0.#} kB", bytes / 1e3),
            _ => F("{0:N0} B", bytes)
        };
    }

    private sealed class SourceFile(ListedSourceFile file, bool included) : INotifyPropertyChanged
    {
        public string Path { get; } = file.Path;
        public string Relative { get; } = file.RelativePath;
        public long Bytes { get; } = file.Bytes;
        public ImageKind? ExtensionKind { get; } = file.ExtensionKind;
        public bool? CanPreview { get; set; } = file.HasPreviewExtension ? true : null;
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool Included
        {
            get => included;
            set
            {
                if (included == value) return;
                included = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Included)));
            }
        }
    }
}
