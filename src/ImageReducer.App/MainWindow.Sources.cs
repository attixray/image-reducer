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
using Avalonia.VisualTree;
using System.ComponentModel;
using ImageReducer.Batch.Files;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private const int SourceRowHeight = 38;
    private TextBlock? _sourceCount;
    private TextBlock? _visibleSummary;
    private Button? _manageSourcesButton;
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
        var addFolder = ActionButton(T("Add folders"), BrowseSourcesAsync, icon: "folder");
        addFolder.HotKey = new KeyGesture(Key.O, KeyModifiers.Control | KeyModifiers.Shift);
        var addFiles = ActionButton(T("Add files"), BrowseFilesAsync, icon: "plus");
        addFiles.HotKey = new KeyGesture(Key.O, KeyModifiers.Control);
        var manageSources = ActionButton(T("Manage sources"), ShowSourceListAsync, icon: "more");
        manageSources.Content = LineIcon("more", size: 15, inheritForeground: true);
        SetHelp(manageSources, T("Manage sources"));
        _manageSourcesButton = manageSources;
        var count = Text(null, 12, muted: true);
        _sourceCount = count;
        var recursive = Check(T("Include subfolders"), _recursive, value =>
        {
            _recursive = value;
            if (_sources.Count > 0) _ = UpdateInventoryAsync();
            else UpdateRuleStatus();
        });
        recursive.HorizontalAlignment = HorizontalAlignment.Left;
        var headerActions = Across(recursive, Row(6, addFiles, addFolder, manageSources));
        headerActions.ColumnSpacing = 8;
        _sourceBody = Stack(10);
        var panel = WorkspacePanel(T("Sources"), "image", _sourceBody, _sourcesExpanded, expanded =>
        {
            _sourcesExpanded = expanded;
            if (!_state.RememberSourcesPanelState) return Task.CompletedTask;
            _state.SourcesPanelExpanded = expanded;
            return PersistAsync();
        }, headerActions, headerDetails: count, headerActionsAlignment: HorizontalAlignment.Stretch);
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
        if (_sourceBody is null || _visibleSummary is not { } totals) return;
        ClearFocusedImagePane();
        _previewButton = null;
        _sourceCount!.Text = _inventoryLoading ? null : F("{0:N0} files", _inventory.Count);
        _manageSourcesButton!.IsVisible = _sources.Count > 0;
        _sourceList = null;
        _sourceViewport = null;
        _sourceBody.Children.Clear();
        UpdateSourceTotals(totals, 0, 0);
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
            _sourceBody.Children.Add(Hint(T("JPEG, WebP, PNG, JPEG XL, HEIC / HEIF and AVIF can be processed. Other files follow the rules under Destination.")));
            return;
        }

        if (_inventoryLoading)
        {
            var progress = new ProgressBar { IsIndeterminate = true, Height = 3, VerticalAlignment = VerticalAlignment.Top };
            _sourceBody.Children.Add(SourceViewport(new Border { Child = progress }));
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

        BuildSourceList(_sourceBody, totals);
    }

    private void UpdateSourceTotals(TextBlock totals, int count, long bytes)
    {
        totals.IsVisible = !_inventoryLoading;
        totals.Text = F("{0:N0} visible", count) + "  ·  " + FormatBytes(bytes);
    }

    private void BuildSourceList(Panel body, TextBlock totals)
    {
        body.Children.Add(BuildFocusedImagePane());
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
            Text = _sourceFilter, Watermark = T("Filter files…"), MinHeight = 31, FontSize = 12, Width = 152,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(filter, T("Filter files"));
        var formats = ActionButton(T("Formats"));

        var all = Check(null, false);
        all.IsThreeState = true;
        all.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(all, T("Select or deselect all listed files"));
        SetHelp(all, T("Changes selection for every file that matches the current filename and format filters."), showOnDisabled: true);
        IReadOnlyList<SourceFile> shown = [];
        IReadOnlyList<SourceFile> notShown = [];
        var syncingHeader = false;

        var listedActions = SourceSelectionActions(T("Listed:"),
            T("Select all listed files"), T("Deselect all listed files"),
            T("Files that match the current filename and format filters."),
            include => SetSourceSelection(shown, include));
        var notListedActions = SourceSelectionActions(T("Not listed:"),
            T("Select all files that are not listed"), T("Deselect all files that are not listed"),
            T("Source files outside the current filtered list."),
            include => SetSourceSelection(notShown, include));
        var selections = new WrapPanel
        {
            ItemSpacing = 11, LineSpacing = 5, ItemsAlignment = WrapPanelItemsAlignment.End,
            Children = { listedActions, notListedActions }
        };
        body.Children.Add(new SourceToolbar(Row(6, filter, formats), selections));
        var sizeHeader = Text(T("File size"), 10, FontWeight.SemiBold, muted: true);
        var headerColumns = InventoryColumns(all, Text(T("Filename"), 10, FontWeight.SemiBold, muted: true),
            Text(T("Format"), 10, FontWeight.SemiBold, muted: true), Text(T("Dimensions"), 10, FontWeight.SemiBold, muted: true), sizeHeader);
        var header = new Border
        {
            Padding = new Thickness(8, 0), Height = 29, Background = _colors.Subtle, Child = headerColumns
        };
        var empty = Hint(T("No files match the filter."));
        empty.Margin = new Thickness(8, 7);
        empty.VerticalAlignment = VerticalAlignment.Top;
        body.Children.Add(new Border
        {
            BorderBrush = _colors.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), ClipToBounds = true,
            Child = Stack(0, header, SourceViewport(new Grid { Children = { list, empty } }))
        });

        void RefreshSelection()
        {
            syncingHeader = true;
            var selectedShown = ReferenceEquals(shown, _inventory) ? _inventory.Count - _excluded.Count : shown.Count(file => file.Included);
            all.IsChecked = selectedShown == 0 ? false : selectedShown == shown.Count ? true : null;
            syncingHeader = false;
            UpdateRuleStatus();
        }

        void SetSourceSelection(IReadOnlyList<SourceFile> files, bool include)
        {
            foreach (var file in files)
            {
                if (file.Included == include) continue;
                if (include) _excluded.Remove(file.Path);
                else _excluded.Add(file.Path);
                file.Included = include;
            }
            RefreshSelection();
            RefreshBatchSummary();
        }

        // A mixed header selects all with one click or Space. The checkbox's normal three-state cycle is overridden.
        all.IsCheckedChanged += (_, _) =>
        {
            if (syncingHeader) return;
            var include = shown.Any(file => !file.Included);
            SetSourceSelection(shown, include);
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
                RefreshBatchSummary();
            });
            include.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(SourceFile.Included))
            {
                Source = file, Mode = BindingMode.OneWay
            });
            include.GotFocus += (_, _) => list.SelectedItem = file;
            AutomationProperties.SetName(include, F("Include {0}", file.Relative));
            var name = Text(file.Relative, 12, FontWeight.SemiBold);
            ToolTip.SetTip(name, file.Path);
            var icon = new Border
            {
                Width = 34, Height = 24, CornerRadius = new CornerRadius(4), Background = _colors.Subtle,
                Child = LineIcon(IsConvertible(file) ? "image" : "file", size: 14)
            };
            AttachSourceRowPreview(icon, file);
            var filename = Across(icon, name, "Auto,*");
            filename.ColumnSpacing = 9;
            var formatLabel = Text(null, 10, muted: true);
            formatLabel.Bind(TextBlock.TextProperty, new Binding(nameof(SourceFile.Format)) { Source = file });
            var format = new Border
            {
                Padding = new Thickness(5, 1), CornerRadius = new CornerRadius(4), Background = _colors.Subtle,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = formatLabel
            };
            var dimensions = Text(null, 12, muted: true);
            dimensions.Bind(TextBlock.TextProperty, new Binding(nameof(SourceFile.Dimensions)) { Source = file });
            var columns = InventoryColumns(include, filename, format, dimensions, Text(FormatBytes(file.Bytes), 12));
            var row = new Border
            {
                Child = columns, Height = SourceRowHeight, Padding = new Thickness(8, 0),
                Background = Brushes.Transparent, BorderBrush = _colors.Line, BorderThickness = new Thickness(0, 0, 0, 1)
            };
            Put(columns, AttachSourceFileMenu(row, this, file.Path, () => DeleteSourceFileAsync(file)), 5);
            row.DoubleTapped += async (_, args) =>
            {
                if (args.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
                args.Handled = true;
                await PreviewOutputAsync(file);
            };
            return row;
        });
        var applyingFilter = false;
        list.SelectionChanged += (_, _) =>
        {
            if (applyingFilter || !ReferenceEquals(_sourceList, list)) return;
            FocusSourceFile(list.SelectedItem as SourceFile);
        };

        void AlignTableHeader() =>
            headerColumns.Margin = new Thickness(0, 0, list.IsVisible && list.Bounds.Height < _shownSourceCount * SourceRowHeight ? 12 : 0, 0);

        void ApplyFilter()
        {
            if (!ReferenceEquals(_sourceList, list)) return;
            var previous = _focusedSourceFile?.Path;
            _sourceFilter = filter.Text ?? "";
            var term = _sourceFilter.Trim();

            if (_sourceFormats is null && term.Length == 0)
            {
                shown = _inventory;
                notShown = [];
            }
            else
            {
                var matches = new List<SourceFile>();
                var others = new List<SourceFile>();
                foreach (var file in _inventory)
                {
                    bool formatMatches = _sourceFormats is null || file.ExtensionKind is { } kind && _sourceFormats.Contains(kind);
                    bool nameMatches = file.Relative.Contains(term, StringComparison.OrdinalIgnoreCase);
                    (formatMatches && nameMatches ? matches : others).Add(file);
                }
                shown = matches;
                notShown = others;
            }
            _shownSourceCount = shown.Count;
            all.IsEnabled = listedActions.IsEnabled = shown.Count > 0;
            notListedActions.IsEnabled = notShown.Count > 0;
            UpdateSourceTotals(totals, shown.Count, shown.Sum(file => file.Bytes));
            list.IsVisible = shown.Count > 0;
            empty.IsVisible = shown.Count == 0;
            AlignTableHeader();
            var focused = shown.FirstOrDefault(file => PathComparer.Equals(file.Path, previous)) ??
                shown.FirstOrDefault(IsConvertible) ?? shown.FirstOrDefault();
            applyingFilter = true;
            list.ItemsSource = shown;
            list.SelectedItem = focused;
            applyingFilter = false;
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
        list.SizeChanged += (_, _) => AlignTableHeader();
        filter.TextChanged += (_, _) => ApplyFilter();
        AttachSourceFormatFlyout(formats, ApplyFilter);
        ApplyFilter();
    }


    private sealed class SourceToolbar : Panel
    {
        private const double Gap = 10;
        private const double LineSpacing = 5;
        private readonly Control _filters, _selections;

        public SourceToolbar(Control filters, Control selections)
        {
            _filters = filters;
            _selections = selections;
            Children.Add(filters);
            Children.Add(selections);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _filters.Measure(availableSize);
            _selections.Measure(availableSize);
            var left = _filters.DesiredSize;
            var right = _selections.DesiredSize;
            var width = left.Width + Gap + right.Width;
            return width <= availableSize.Width
                ? new Size(width, Math.Max(left.Height, right.Height))
                : new Size(Math.Max(left.Width, right.Width), left.Height + LineSpacing + right.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var left = _filters.DesiredSize;
            var right = _selections.DesiredSize;
            bool wrap = left.Width + Gap + right.Width > finalSize.Width;
            _filters.Arrange(new Rect(0, wrap ? 0 : (finalSize.Height - left.Height) / 2, left.Width, left.Height));
            _selections.Arrange(new Rect(finalSize.Width - right.Width,
                wrap ? left.Height + LineSpacing : (finalSize.Height - right.Height) / 2, right.Width, right.Height));
            return finalSize;
        }
    }

    private Control SourceSelectionActions(string groupName, string selectName, string deselectName, string help, Action<bool> change)
    {
        Button SelectionButton(string label, string accessibleName, bool include)
        {
            var button = ActionButton(label, () =>
            {
                change(include);
                return Task.CompletedTask;
            });
            button.Padding = new Thickness(7, 3);
            button.MinHeight = 28;
            AutomationProperties.SetName(button, accessibleName);
            SetHelp(button, F("{0}. {1}", accessibleName, help), showOnDisabled: true);
            return button;
        }

        return Row(5, Text(groupName, 12, FontWeight.SemiBold, muted: true),
            SelectionButton(T("Select all"), selectName, true),
            SelectionButton(T("Deselect all"), deselectName, false));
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
                int count => count.ToString(System.Globalization.CultureInfo.CurrentCulture)
            };
            label.Text = F("Formats · {0}", description);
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
        var content = _sourceList is null ? viewport.MinHeight : Math.Max(viewport.MinHeight, _shownSourceCount * SourceRowHeight);
        var height = Math.Clamp(availableHeight - chrome, viewport.MinHeight, content);
        if (Math.Abs(viewport.Height - height) < 0.5) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_sourcesExpanded && ReferenceEquals(viewport, _sourceViewport) && Math.Abs(viewport.Height - height) >= 0.5)
                viewport.Height = height;
        }, DispatcherPriority.Loaded);
    }

    private static Grid InventoryColumns(Control include, Control name, Control format, Control dimensions, TextBlock size)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,76,98,78,28"), ColumnSpacing = 6 };
        size.TextAlignment = TextAlignment.Right;
        Put(grid, include, 0);
        Put(grid, name, 1);
        Put(grid, format, 2);
        Put(grid, dimensions, 3);
        Put(grid, size, 4);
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
        ClearSourcePreviews();
        var source = new CancellationTokenSource();
        _inventoryCancel = source;
        _inventoryLoading = _sources.Count > 0;
        _inventoryIssue = null;
        _inventory.Clear();
        _shownSourceCount = 0;
        RefreshBatchSummary();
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
                RefreshBatchSummary();
                UpdateRuleStatus();
            }
            source.Dispose();
        }
    }

    private void FocusSourceFile(SourceFile? file)
    {
        if (ReferenceEquals(_focusedSourceFile, file))
        {
            if (_focusedImagePane is { Initialized: false }) RefreshFocusedImage();
            return;
        }
        _previewProbeCancel?.Cancel();
        _focusedSourceFile = file;
        RefreshFocusedImage();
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
            if (ReferenceEquals(file, _focusedSourceFile))
            {
                RefreshFocusedImage();
                UpdateWorkspaceActions();
            }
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
        private ImageKind? _detectedKind;
        public ImageKind? Kind => _detectedKind ?? ExtensionKind;
        public string Format => Kind switch
        {
            ImageKind.Jpeg => "JPEG", ImageKind.Png => "PNG", ImageKind.WebP => "WebP", ImageKind.Jxl => "JPEG XL",
            ImageKind.Heif when _detectedKind.HasValue => "HEIF", ImageKind.Avif => "AVIF",
            _ => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant() is { Length: > 0 } extension ? extension : "—"
        };
        public string Dimensions { get; private set; } = "—";
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool SetImageDetails(string format, int width, int height)
        {
            var previousKind = Kind;
            ImageKind? detectedKind = format switch
            {
                "jpeg" => ImageKind.Jpeg, "png" => ImageKind.Png, "webp" => ImageKind.WebP, "jxl" => ImageKind.Jxl,
                "heif" => ImageKind.Heif, "avif" => ImageKind.Avif, _ => null
            };
            string dimensions = $"{width:N0} × {height:N0}";
            if (_detectedKind == detectedKind && Dimensions == dimensions) return false;
            _detectedKind = detectedKind;
            Dimensions = dimensions;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Format)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Dimensions)));
            return Kind != previousKind;
        }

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
