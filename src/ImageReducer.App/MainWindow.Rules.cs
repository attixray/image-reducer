using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ImageReducer.Batch;
using ImageReducer.Batch.Files;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private readonly HashSet<string> _expandedDetails = ["rules-resolution"];
    private string _sourceEncoder = "jxl";
    private TextBlock? _sourceResizeWarning;
    private (TextBlock Resolution, TextBlock Encoding, TextBlock Savings, TextBlock Metadata)? _ruleSummaries;

    private Control BuildHandling()
    {
        var mode = Segmented(T("Processing mode"), _mode, value =>
        {
            var refresh = _output is not null && ((_mode == "inplace") != (value == "inplace"));
            _mode = value;
            _state.LastMode = value;
            _ = PersistAsync();
            RenderWorkspace();
            if (refresh) _ = UpdateInventoryAsync();
        }, ("inplace", T("In place"), null), ("copy", T("Copy"), null), ("move", T("Move"), null));
        mode.Width = 210;
        var modeField = Row(7, Text(T("Mode"), 12, muted: true), mode);
        Control? location = null;
        var modeRow = Across(modeField, Hint(_mode switch
        {
            "move" => T("Windows removes verified originals using its default delete behavior. Originals may be permanently deleted."),
            "inplace" => T("Validated replacements are written next to their originals."),
            _ => ""
        }), "Auto,*");
        modeRow.ColumnSpacing = 14;
        var content = Stack(8, modeRow);
        if (_mode != "inplace")
        {
            var browse = ActionButton(T("Choose an output folder"), BrowseOutputAsync);
            var path = Text(_output ?? T("Choose an output folder"));
            var folderPath = Across(LineIcon("folder", size: 15), path, "16,*");
            folderPath.ColumnSpacing = 6;
            browse.Content = Across(folderPath, LineIcon("down", size: 13));
            browse.HorizontalAlignment = HorizontalAlignment.Stretch;
            browse.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            SetHelp(browse, _output ?? T("Browse…"));
            var openLabel = T(OperatingSystem.IsWindows() ? "Open destination in File Explorer" : "Open destination in file manager");
            var open = ActionButton(openLabel, OpenDestinationAsync);
            open.Content = LineIcon("openFolder", size: 16, inheritForeground: true);
            open.IsEnabled = _output is not null;
            SetHelp(open, openLabel, showOnDisabled: true);
            path.TextTrimming = TextTrimming.CharacterEllipsis;
            var picker = Across(browse, open);
            picker.ColumnSpacing = 6;
            location = picker;
        }

        Control otherImages, otherFiles;
        if (_mode == "inplace")
        {
            otherImages = Text(T("Keep unchanged"));
            otherFiles = Select(T("Other files"), _recycleOther ? "recycle" : "keep", value =>
            {
                _recycleOther = value == "recycle";
                UpdateRuleStatus();
            }, ("keep", T("Keep unchanged")), ("recycle", T("Move to Recycle Bin")));
        }
        else
        {
            var moving = _mode == "move";
            var transfer = ("transfer", moving ? T("Move unchanged") : T("Copy unchanged"));
            var skip = ("skip", T("Skip"));
            otherImages = Select(T("Other image formats"), (moving ? _moveOtherImages : _profile.TransferOtherImages) ? "transfer" : "skip",
                value =>
                {
                    if (moving) { _moveOtherImages = value == "transfer"; UpdateRuleStatus(); }
                    else Change(_profile with { TransferOtherImages = value == "transfer" });
                }, transfer, skip);
            otherFiles = Select(T("Other files"), (moving ? _moveOtherFiles : _profile.TransferOtherFiles) ? "transfer" : "skip",
                value =>
                {
                    if (moving) { _moveOtherFiles = value == "transfer"; UpdateRuleStatus(); }
                    else Change(_profile with { TransferOtherFiles = value == "transfer" });
                }, transfer, skip);
        }
        var fixExtensions = Check(T("Fix mismatched file extensions"), _fixMismatchedExtensions, value =>
        {
            _fixMismatchedExtensions = value;
            if (!_state.RememberFileHandlingPanelState) return;
            _state.FixMismatchedExtensions = value;
            _ = PersistAsync();
        });
        SetHelp(fixExtensions, T("Use the detected extension when keeping a JPEG, PNG, WebP or JPEG XL image in its original format."));
        var policies = new WrapPanel
        {
            ItemSpacing = 16, LineSpacing = 2,
            Children = { CompactField(T("Other image formats"), otherImages), CompactField(T("Other files"), otherFiles), fixExtensions }
        };
        content.Children.Add(policies);

        if (_mode != "copy")
            content.Children.Add(Check(T("Remove folders emptied by the run"), _removeFolders, value => _removeFolders = value));

        var panel = WorkspacePanel(T("Destination"), "folder", content, _fileHandlingExpanded, expanded =>
        {
            _fileHandlingExpanded = expanded;
            if (!_state.RememberFileHandlingPanelState) return Task.CompletedTask;
            _state.FileHandlingPanelExpanded = expanded;
            return PersistAsync();
        }, headerActions: location, headerActionsAlignment: HorizontalAlignment.Stretch);
        return panel;
    }

    private async Task BrowseOutputAsync()
    {
        using var start = await StartFolderAsync(PreferredOutputFolder);
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Choose an output folder"), SuggestedStartLocation = start
        });
        var first = folders.FirstOrDefault();
        using (first)
        {
            if (first?.TryGetLocalPath() is not { } path) return;
            _output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            _outputSelected = true;
        }
        if (_state.RememberOutputFolder)
        {
            _state.LastOutput = _output;
            await PersistAsync();
        }
        RenderWorkspace();
        await UpdateInventoryAsync();
    }

    private string? PreferredOutputFolder => _state.RememberOutputFolder ? _state.LastOutput : _state.FixedOutputFolder;

    private async Task OpenDestinationAsync()
    {
        if (_output is { } path && IsExistingFolder(path) && await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path))) return;
        await ShowMessageAsync(T("Destination folder unavailable"), T("The destination folder could not be opened."));
    }

    private string? DefaultOutputFolder => PreferredOutputFolder is { } path && IsExistingFolder(path) ? path : null;

    private async Task ApplyPreferredOutputAsync()
    {
        if (_outputSelected) return;
        var nextOutput = DefaultOutputFolder;
        if (_output == nextOutput) return;
        _output = nextOutput;
        RenderWorkspace();
        if (_mode != "inplace" && _sources.Count > 0) await UpdateInventoryAsync();
    }

    private Control BuildRules()
    {
        var modified = Text(T("Modified"), 11, FontWeight.SemiBold);
        modified.Foreground = _colors.ModifiedInk;
        _rulesProfileModified = new Border
        {
            Child = modified, Background = _colors.ModifiedFill, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center, IsVisible = false
        };
        var title = Across(SectionTitle(T("Processing rules"), "sliders"), _rulesProfileModified);
        title.ColumnSpacing = 5;
        var header = Stack(5, Text(T("Profile"), 12, muted: true), BuildRulesProfileControls());
        var force = Check(T("Force output format"), _profile.ForceFormat, value => Change(_profile with { ForceFormat = value }));
        force.IsVisible = _profile.OutputFormat != "original";
        SetHelp(force, T("Require the selected format. If no eligible output can be produced in that format, the file is skipped. With this off, the original can win."));
        var sourceFormatHelp = T("JPEG, JPEG XL and WebP can be resized in their original format.") + "\n" +
            T("HEIC/HEIF, AVIF, PNG and other image formats stay unchanged when kept or transferred.");
        var output = Stack(4, Text(T("Output format"), 12, muted: true),
            Segmented(T("Output format"), _profile.OutputFormat, value => Change(_profile with { OutputFormat = value }, true),
                ("original", T("Source format"), sourceFormatHelp), ("jpeg", T("JPEG"), null), ("jxl", T("JPEG XL"), null)), force);

        var verify = Check(T("Full output verification"), _profile.FullVerification, value => Change(_profile with { FullVerification = value }));
        SetHelp(verify, T("Decode ordinary re-encodes and compare unchanged copies by content. Source removal and lossless routes also use their required safety checks."));
        return Surface(Stack(9, title, Divider(), header, output, Divider(), BuildRulesSections(), Divider(), verify), new Thickness(15, 13));
    }

    private Control BuildRulesSections()
    {
        TextBlock Summary() => new()
        {
            Foreground = _colors.Muted, FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        var summaries = (Resolution: Summary(), Encoding: Summary(), Savings: Summary(), Metadata: Summary());
        _ruleSummaries = summaries;
        var savings = RuleSection("savings", T("Size savings goals"), BuildSavingsOptions(), summaries.Savings);
        if (savings.Header is Control header) SetHelp(header, FullResolutionSavingsHelp());
        var sections = Stack(2,
            RuleSection("resolution", T("Resolution"), BuildResolutionOptions(), summaries.Resolution),
            Divider(),
            RuleSection("encoding", T("Encoding"), BuildEncodingOptions(), summaries.Encoding),
            Divider(), savings, Divider(),
            RuleSection("metadata", T("Metadata"), BuildMetadataOptions(), summaries.Metadata));
        sections.Resources["ExpanderHeaderBackground"] = _colors.Active;
        sections.Resources["ExpanderHeaderBackgroundPointerOver"] = _colors.ButtonHover;
        sections.Resources["ExpanderHeaderBackgroundPressed"] = _colors.ButtonPressed;
        sections.Resources["ExpanderHeaderBorderBrush"] = _colors.Line;
        sections.Resources["ExpanderHeaderBorderBrushPointerOver"] = _colors.Accent;
        sections.Resources["ExpanderHeaderBorderBrushPressed"] = _colors.Accent;
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            sections.Resources["ExpanderHeaderForeground" + state] = _colors.Text;
            sections.Resources["ExpanderChevronForeground" + state] = _colors.Text;
            sections.Resources["ExpanderChevronBackground" + state] = Brushes.Transparent;
        }
        UpdateRuleSummaries();
        return sections;
    }

    private Expander RuleSection(string key, string label, Control content, TextBlock summary)
    {
        var section = CreateExpander(label, content, summary, key switch
        {
            "resolution" => "resize", "encoding" => "sliders", "metadata" => "tag", _ => key
        });
        section.MinHeight = 32;
        TrackExpansion("rules-" + key, section);
        return section;
    }

    private Control BuildResolutionOptions()
    {
        var options = Stack(5, Segmented(T("Resolution"), _profile.Resolution, value => Change(_profile with { Resolution = value }, true),
            ("keep", T("Keep original"), null), ("resize", T("Limit size"), null)));
        _sourceResizeWarning = null;
        if (_profile.Resolution == "resize")
        {
            options.Children.Add(BuildLimits());
            options.Children.Add(CompactField(T("Resampling filter"), Select(T("Resampling filter"), _profile.Filter,
                value => Change(_profile with { Filter = value }), ("lanczos3", T("Lanczos3")), ("bilinear", T("Bilinear")), ("box", T("Box")))));
            var warning = Text(null, 12, FontWeight.SemiBold, wrap: true);
            warning.Foreground = _colors.ModifiedInk;
            warning.Margin = new Thickness(0, 2, 0, 0);
            warning.IsVisible = false;
            AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
            options.Children.Add(warning);
            _sourceResizeWarning = warning;
        }
        return options;
    }

    private void UpdateSourceResizeWarning()
    {
        if (_sourceResizeWarning is not { } warning) return;
        var formats = _profile.OutputFormat == "original" && !_inventoryLoading
            ? _inventory.Where(file => file.Included).Select(file => file.Kind).Distinct().Select(kind => kind switch
            {
                ImageKind.Heif => T("HEIC/HEIF"),
                ImageKind.Avif => T("AVIF"),
                ImageKind.Png => T("PNG"),
                ImageKind.OtherImage => T("Other image formats"),
                _ => null
            }).OfType<string>().Order().ToArray()
            : [];
        warning.Text = formats.Length > 0
            ? F("Source format cannot resize these selected images: {0}.", string.Join(", ", formats))
            : null;
        warning.IsVisible = warning.Text is not null;
    }

    private Control BuildLimits()
    {
        var pixels = Number(T("Megapixel limit"), (decimal)(_profile.MegapixelLimit ?? 2), 0.001m, 10000, value =>
            Change(_profile with { MegapixelLimit = (double)value }), 0.1m, "0.0##");
        pixels.IsEnabled = _profile.MegapixelLimit.HasValue;
        var megapixelLimit = Check(T("Megapixel limit:"), pixels.IsEnabled, enabled =>
        {
            pixels.IsEnabled = enabled;
            Change(_profile with { MegapixelLimit = enabled ? (double)(pixels.Value ?? 2) : null });
        });

        var width = Number(T("Maximum width in pixels"), _profile.WidthLimit ?? 1920, 1, 100000, value =>
            Change(_profile with { WidthLimit = (int)value }));
        var height = Number(T("Maximum height in pixels"), _profile.HeightLimit ?? 1920, 1, 100000, value =>
            Change(_profile with { HeightLimit = (int)value }));
        var envelope = _profile.WidthLimit.HasValue || _profile.HeightLimit.HasValue;
        width.IsEnabled = height.IsEnabled = envelope;
        var boundingBox = Check(T("Bounding box"), envelope, enabled =>
        {
            width.IsEnabled = height.IsEnabled = enabled;
            Change(_profile with
            {
                WidthLimit = enabled ? (int)(width.Value ?? 1920) : null,
                HeightLimit = enabled ? (int)(height.Value ?? 1920) : null
            });
        });

        pixels.Width = 68;
        var dimensions = Across(Stack(3, Text(T("Max. width (px)"), 12, muted: true), width),
            Stack(3, Text(T("Max. height (px)"), 12, muted: true), height), "*,*");
        dimensions.ColumnSpacing = 10;
        var minimum = Number(T("Minimum pixel count reduction (%)"), _profile.MinimumPixelReduction, 0, 100, value =>
            Change(_profile with { MinimumPixelReduction = (int)value }));
        minimum.Width = 58;
        var reduction = Check(T("Only if pixel count drops by more than"), _profile.MinimumPixelReductionEnabled, enabled =>
        {
            minimum.IsEnabled = enabled && !_profile.RequireLimits;
            Change(_profile with { MinimumPixelReductionEnabled = enabled });
        });

        void UpdateReductionAvailability(bool required)
        {
            reduction.IsEnabled = !required;
            minimum.IsEnabled = !required && reduction.IsChecked == true;
            var help = T(required ? "Required resolution limits take precedence over the pixel count threshold." :
                "Compare total pixels before and after the planned resize. At 20%, the result must have fewer than 80% of the original pixels.");
            SetHelp(reduction, help, showOnDisabled: true);
            SetHelp(minimum, help, showOnDisabled: true);
        }

        var require = Check(T("Require these resolution limits"), _profile.RequireLimits, value =>
        {
            UpdateReductionAvailability(value);
            Change(_profile with { RequireLimits = value });
        });
        UpdateReductionAvailability(_profile.RequireLimits);
        SetHelp(require, T("An eligible output must fit the limits even if it misses the size savings goals. If none fits, the file is skipped."));
        var threshold = Across(reduction, Row(6, minimum, Text("%", 12, muted: true)));
        threshold.ColumnSpacing = 7;
        threshold.HorizontalAlignment = HorizontalAlignment.Left;
        return Stack(2, boundingBox, dimensions, Row(7, megapixelLimit, pixels, Text("MP", 12, muted: true)), require, threshold);
    }

    private Control BuildJxlQuality(Action updateLossyAvailability)
    {
        var summary = Text(JxlQualityLabel(_profile.JxlQuality), 11.5, muted: true);
        return Quality(T("JPEG XL quality"), _profile.JxlQuality, quality =>
        {
            Change(_profile with { JxlQuality = quality });
            summary.Text = JxlQualityLabel(quality);
            updateLossyAvailability();
        }, summary);
    }

    private static string JxlQualityLabel(int quality)
    {
        // libjxl's JxlEncoderDistanceFromQuality mapping, also used by the worker encoder.
        var distance = quality >= 100 ? 0 : quality >= 30 ? 0.1 + (100 - quality) * 0.09
            : 53.0 / 3000.0 * quality * quality - 23.0 / 20.0 * quality + 25.0;
        return quality == 100 ? T("100 · pixel lossless") : F("{0} · distance {1:0.0#}", quality, distance);
    }

    private Control BuildJpegQuality() => Quality(T("JPEG quality"), _profile.JpegQuality, quality => Change(_profile with { JpegQuality = quality }));

    private Control BuildEncodingOptions()
    {
        if (_profile.OutputFormat != "original") return EncoderSettings(_profile.OutputFormat);

        var settings = new ContentControl { Content = EncoderSettings(_sourceEncoder), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var encoder = Select(T("Encoder"), _sourceEncoder, value =>
        {
            _sourceEncoder = value;
            settings.Content = EncoderSettings(value);
        }, ("jxl", T("JPEG XL")), ("jpeg", T("JPEG")), ("webp", T("WebP")));
        return Stack(6, Field(T("Encoder"), encoder), settings);
    }

    private Control EncoderSettings(string format) => format switch
    {
        "jxl" => BuildJxlOptions(),
        "jpeg" => BuildJpegOptions(),
        "webp" => Quality(T("WebP quality"), _profile.WebpQuality, quality => Change(_profile with { WebpQuality = quality })),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private Control BuildJxlOptions()
    {
        var help = T("Effort controls how long JPEG XL spends looking for a smaller file at the selected quality. 1 is fastest. Levels 8–9 can take much longer for a small saving.");
        var effortNote = Hint(T("Effort 8–9 can take longer to encode."));
        effortNote.IsVisible = _profile.JxlEffort >= 8;
        var effort = IntegerSlider(T("JPEG XL encoding effort"), _profile.JxlEffort, 1, 9, value =>
        {
            Change(_profile with { JxlEffort = value });
            effortNote.IsVisible = value >= 8;
        }, help: help);
        var lossy = Check(T("Allow lossy full-resolution JPEG XL"), _profile.AllowLossyFullJxl,
            value => Change(_profile with { AllowLossyFullJxl = value }));
        var pngPercent = Number(T("Maximum lossy PNG size (% of lossless output)"), _profile.PngLossyJxlPercent, 1, 100,
            value => Change(_profile with { PngLossyJxlPercent = (int)value }));
        pngPercent.Width = 65;
        var pngLossy = Check(T("Allow lossy PNG → JXL below"), _profile.AllowLossyPngJxl, value =>
        {
            Change(_profile with { AllowLossyPngJxl = value });
            pngPercent.IsEnabled = value;
        });
        var pngRule = Row(5, pngLossy, pngPercent, Hint(T("% of lossless size")));
        pngRule.IsVisible = _profile.OutputFormat == "jxl";
        SetHelp(pngLossy, T("At full resolution, compare both verified JPEG XL encodes at the selected quality. Protected PNG types stay lossless."), showOnDisabled: true);
        void UpdateLossyAvailability()
        {
            lossy.IsEnabled = _profile.CanEncodeLossyFullResolutionJxl("jxl");
            SetHelp(lossy, T(lossy.IsEnabled
                ? "Allow lossy JPEG XL at the original dimensions if it meets the active size savings goals."
                : "Available with Keep original and JPEG XL quality below 100."), showOnDisabled: true);
            pngLossy.IsEnabled = _profile.JxlQuality < 100;
            pngPercent.IsEnabled = pngLossy.IsEnabled && _profile.AllowLossyPngJxl;
        }
        UpdateLossyAvailability();
        return Stack(5, BuildJxlQuality(UpdateLossyAvailability), effort, effortNote, lossy, pngRule);
    }

    private Control BuildJpegOptions()
    {
        var chromaNote = Hint(T("4:2:0 can lose fine color detail."));
        chromaNote.IsVisible = _profile.Subsampling == "420";
        var chroma = Field(T("JPEG chroma subsampling"), Select(T("JPEG chroma subsampling"), _profile.Subsampling, value =>
        {
            Change(_profile with { Subsampling = value });
            chromaNote.IsVisible = value == "420";
        }, ("444", "4:4:4"), ("420", "4:2:0")));
        return Stack(5, BuildJpegQuality(), chroma, chromaNote,
            Check(T("Progressive JPEG"), _profile.Progressive, value => Change(_profile with { Progressive = value })),
            Check(T("Optimize JPEG Huffman tables"), _profile.OptimizeHuffman, value => Change(_profile with { OptimizeHuffman = value })));
    }

    private Control BuildSavingsOptions()
    {
        var settings = new Grid
        {
            ColumnDefinitions = new("*,66,Auto"), ColumnSpacing = 7, RowSpacing = 3
        };

        void AddRule(string label, double percent, bool enabled, Action<double> setPercent, Action<bool> setEnabled, string help)
        {
            var field = Number(F("{0} (%)", label), (decimal)percent, 0, 100, value => setPercent((double)value), format: "0.##");
            field.IsEnabled = enabled;
            var check = Check(label, enabled, active =>
            {
                field.IsEnabled = active;
                setEnabled(active);
            });
            check.HorizontalAlignment = HorizontalAlignment.Left;
            check.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetLabeledBy(field, check);
            SetHelp(check, help);
            SetHelp(field, help, showOnDisabled: true);
            var row = settings.RowDefinitions.Count;
            settings.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Put(settings, check, row: row);
            Put(settings, field, 1, row);
            Put(settings, Text("%", 12, muted: true), 2, row);
        }

        AddRule(T("Savings vs. original"), _profile.OriginalSavings, _profile.OriginalSavingsEnabled,
            value => Change(_profile with { OriginalSavings = value }),
            enabled => Change(_profile with { OriginalSavingsEnabled = enabled }),
            T("A 10% goal against a 1 MB original requires a resize of 900 kB or smaller. With this goal off, an optional resize can match the original file size."));
        AddRule(T("Savings vs. full resolution"), _profile.FullSavings ?? 10,
            _profile.FullSavingsEnabled && _profile.FullSavings.HasValue,
            value => Change(_profile with { FullSavings = value }),
            enabled => Change(_profile with { FullSavingsEnabled = enabled, FullSavings = _profile.FullSavings ?? 10 }),
            FullResolutionSavingsHelp());
        AddRule(T("Fast estimate margin"), _profile.SavingsEstimateMargin, _profile.FastSavingsEstimate,
            value => Change(_profile with { SavingsEstimateMargin = value }),
            enabled => Change(_profile with { FastSavingsEstimate = enabled }),
            T("For optional JPEG XL resizing at Effort 6–9, test the size at Effort 4 first. A larger margin gives more candidates a chance at the selected effort."));
        return settings;
    }

    private static string FullResolutionSavingsHelp() => T("A 10% goal against the best full-resolution result of 820 kB requires a resize of 738 kB or smaller. The original savings goal also applies when enabled.");

    private Control BuildMetadataOptions()
    {
        var coverage = Select(T("Metadata coverage"), _profile.Coverage, value => Change(_profile with { Coverage = value }),
            ("strict", T("Strict coverage")), ("standard", T("Standard coverage")));
        var loss = Select(T("If metadata would be lost"), _profile.MetadataLoss, value => Change(_profile with { MetadataLoss = value }),
            ("protect", T("Protect originals")), ("warn", T("Warn before replacement")), ("log", T("Allow and log only")));
        var motion = Select(T("Motion Photos"), _profile.ArchiveMotion ? "archive" : "playback",
            value => Change(_profile with { ArchiveMotion = value == "archive" }),
            ("playback", T("Keep direct playback")), ("archive", T("Allow reversible JPEG XL archive")));
        void UpdatePreservationOptions(bool enabled)
        {
            coverage.IsEnabled = loss.IsEnabled = enabled;
            SetHelp(coverage, T(enabled
                ? "Standard protects recognized metadata. Strict also protects unknown vendor data whose integrity may be difficult to verify."
                : "Enable Preserve metadata to choose coverage."), showOnDisabled: true);
            SetHelp(loss, T(enabled
                ? "Choose how replacement handles metadata that could be lost or cannot be verified."
                : "Enable Preserve metadata to choose how to handle loss."), showOnDisabled: true);
        }
        var preserve = Check(T("Preserve metadata"), _profile.PreserveMetadata, value =>
        {
            Change(_profile with { PreserveMetadata = value });
            UpdatePreservationOptions(value);
        });
        UpdatePreservationOptions(_profile.PreserveMetadata);
        SetHelp(motion, T("Keep the JPEG for direct video playback, or allow a smaller JPEG XL that can restore the entire original JPEG and video."));
        var fileTimes = Check(T("Files"), _profile.PreserveFileTimes, value => Change(_profile with { PreserveFileTimes = value }));
        var folderTimes = Check(T("Folders"), _profile.PreserveFolderTimes, value => Change(_profile with { PreserveFolderTimes = value }));
        AutomationProperties.SetName(fileTimes, T("Preserve file timestamps"));
        AutomationProperties.SetName(folderTimes, T("Preserve folder timestamps"));
        var settings = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 10, RowSpacing = 2 };
        settings.ColumnDefinitions[1].MinWidth = 184;

        void AddRow(Control label, Control value)
        {
            var row = settings.RowDefinitions.Count;
            settings.RowDefinitions.Add(new RowDefinition(GridLength.Auto) { MinHeight = 30 });
            label.VerticalAlignment = VerticalAlignment.Center;
            value.VerticalAlignment = VerticalAlignment.Center;
            if (value is ComboBox combo)
            {
                StyleCompactCombo(combo);
                combo.HorizontalAlignment = HorizontalAlignment.Stretch;
                if (label is TextBlock) AutomationProperties.SetLabeledBy(combo, label);
            }
            Put(settings, label, row: row);
            Put(settings, value, 1, row);
        }

        AddRow(preserve, coverage);
        AddRow(Hint(T("On metadata loss")), loss);
        AddRow(Hint(T("Privacy")), Select(T("Privacy"), _profile.Privacy, value => Change(_profile with { Privacy = value }),
            ("none", T("No required removal")), ("gps", T("Remove GPS")), ("all", T("Remove GPS and EXIF"))));
        AddRow(Hint(T("Motion Photos")), motion);
        AddRow(Hint(T("Preserve timestamps")), Row(6, fileTimes, folderTimes));
        var thumbnails = Check(T("Preserve embedded thumbnails"), _profile.PreserveThumbnail,
            value => Change(_profile with { PreserveThumbnail = value }));
        return Stack(4, settings, thumbnails);
    }

    private Control Advanced(string key, string label, Control content)
    {
        var expander = CreateExpander(label, content);
        TrackExpansion(key, expander);
        return expander;
    }

    private void TrackExpansion(string key, Expander expander)
    {
        expander.IsExpanded = _expandedDetails.Contains(key);
        expander.PropertyChanged += (_, args) =>
        {
            if (args.Property != Expander.IsExpandedProperty) return;
            if (expander.IsExpanded) _expandedDetails.Add(key);
            else _expandedDetails.Remove(key);
        };
    }

    private Expander CreateExpander(string label, Control content, TextBlock? summary = null, string? icon = null)
    {
        var title = Text(label, summary is null ? 13 : 15, FontWeight.SemiBold);
        Control header = title;
        if (summary is not null && icon is not null)
        {
            var columns = Across(LineIcon(icon, _colors.Accent, 16), Stack(2, title, summary), "18,*");
            columns.ColumnSpacing = 8;
            columns.Margin = new Thickness(0, 3);
            header = columns;
        }
        var expander = new Expander
        {
            Header = header, Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 5), BorderThickness = new Thickness(0), Background = summary is null ? _colors.Subtle : _colors.Surface,
            CornerRadius = new CornerRadius(6)
        };
        AutomationProperties.SetName(expander, label);
        return expander;
    }

    private void Change(ProcessingProfile profile, bool rebuild = false)
    {
        _profile = profile;
        if (rebuild) RenderWorkspace();
        else UpdateRuleStatus();
    }

    private void UpdateRuleStatus()
    {
        UpdateRulesProfileControls();
        UpdateRuleSummaries();
        UpdateSourceResizeWarning();
        UpdateWorkspaceActions();
    }

    private void UpdateRuleSummaries()
    {
        if (_ruleSummaries is not { } summaries) return;
        var resolution = new List<string>();
        if (_profile.Resolution == "keep") resolution.Add(T("Keep original"));
        else
        {
            if (_profile.WidthLimit is int width && _profile.HeightLimit is int height)
                resolution.Add(F("{0} × {1}", width, height));
            else if (_profile.WidthLimit is int maxWidth) resolution.Add(F("W ≤ {0} px", maxWidth));
            else if (_profile.HeightLimit is int maxHeight) resolution.Add(F("H ≤ {0} px", maxHeight));
            if (_profile.MegapixelLimit is double mp) resolution.Add(F("{0:0.###} MP", mp));
            if (resolution.Count == 0) resolution.Add(T("Choose a resize limit"));
            else if (_profile.RequireLimits) resolution.Add(T("Required"));
            else if (_profile.EffectiveMinimumPixelReduction is int minimum) resolution.Add(F("Pixel reduction >{0}%", minimum));
        }
        var policy = _profile.MetadataLoss switch
        {
            "protect" => T("Protect originals"), "warn" => T("Warn before replacement"), _ => T("Allow and log only")
        };
        summaries.Resolution.Text = string.Join("  ·  ", resolution);
        summaries.Encoding.Text = _profile.OutputFormat switch
        {
            "original" => F("JPEG Q{0}  ·  JXL Q{1}  ·  WebP Q{2}", _profile.JpegQuality, _profile.JxlQuality, _profile.WebpQuality),
            "jpeg" => F("JPEG Q{0}  ·  {1}", _profile.JpegQuality, _profile.Subsampling == "420" ? "4:2:0" : "4:4:4"),
            _ => F("JPEG XL  ·  {0}  ·  Effort {1}", JxlQualityLabel(_profile.JxlQuality), _profile.JxlEffort)
        };
        var savings = new List<string>(3);
        if (_profile.OriginalSavingsEnabled) savings.Add(F("{0:0.##}% vs original", _profile.OriginalSavings));
        if (_profile.FullSavingsEnabled && _profile.FullSavings is double full) savings.Add(F("{0:0.##}% vs full", full));
        if (_profile.CanEstimateResizeSavings("jxl")) savings.Add(F("Estimate +{0:0.##}%", _profile.SavingsEstimateMargin));
        summaries.Savings.Text = savings.Count > 0 ? string.Join("  ·  ", savings) : T("No savings goals enabled");
        summaries.Metadata.Text = _profile.PreserveMetadata
            ? F("{0}  ·  {1}", _profile.Coverage == "strict" ? T("Strict") : T("Standard"), policy)
            : T("Preservation off");
        if (_profile.Privacy != "none")
            summaries.Metadata.Text += "  ·  " + T(_profile.Privacy == "gps" ? "Remove GPS" : "Remove GPS and EXIF");
        foreach (var summary in new[] { summaries.Resolution, summaries.Encoding, summaries.Metadata })
            ToolTip.SetTip(summary, summary.Text);
    }

    private static string ImageFormatName(string format) => format switch
    {
        "jpeg" => T("JPEG"), "jxl" => T("JPEG XL"), "webp" => T("WebP"), _ => format
    };

    private Control Segmented(string label, string selected, Action<string> change, params (string Key, string Caption, string? Help)[] values)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", values.Select(_ => "*"))) };
        for (var i = 0; i < values.Length; i++)
        {
            var (key, caption, help) = values[i];
            var button = ActionButton(caption, () =>
            {
                if (selected != key) change(key);
                return Task.CompletedTask;
            }, primary: selected == key, subtle: selected != key);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.MinHeight = 31;
            button.Padding = new Thickness(3, 4);
            button.Margin = new Thickness(1, 0);
            if (selected == key)
            {
                AutomationProperties.SetItemStatus(button, T("Selected"));
            }
            AutomationProperties.SetName(button, F("{0} — {1}", label, caption));
            if (help is not null) SetHelp(button, help);
            Put(grid, button, i);
        }
        return new Border { Child = grid, Background = _colors.Subtle, BorderBrush = _colors.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(2) };
    }

    private Control Field(string label, Control control)
    {
        var title = Text(label, muted: true, wrap: true);
        title.Margin = new Thickness(0, 0, 8, 0);
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Across(title, control, "1.08*,1*");
    }

    private CheckBox Check(string? label, bool enabled, Action<bool>? action = null)
    {
        var check = new CheckBox
        {
            IsChecked = enabled, MinHeight = 23, MinWidth = label is null ? 21 : 0,
            Padding = new Thickness(4, 1, 0, 1), Classes = { "compact" }
        };
        if (label is not null)
        {
            var caption = Text(label, wrap: true);
            // Segoe UI's visible letterforms sit below the center of the line box.
            caption.RenderTransform = new TranslateTransform(0, -1);
            check.Content = caption;
            AutomationProperties.SetName(check, label);
        }
        if (action is not null) check.IsCheckedChanged += (_, _) => action(check.IsChecked == true);
        return check;
    }

    private Control CompactField(string label, Control control)
    {
        var caption = Text(label, muted: true);
        AutomationProperties.SetLabeledBy(control, caption);
        if (control is ComboBox combo) StyleCompactCombo(combo);
        var row = Across(caption, control, "Auto,*");
        row.ColumnSpacing = 2;
        return row;
    }

    private void StyleCompactCombo(ComboBox combo)
    {
        combo.HorizontalAlignment = HorizontalAlignment.Left;
        combo.MinWidth = 0;
        combo.MinHeight = 24;
        combo.Padding = new Thickness(4, 1);
        combo.Background = Brushes.Transparent;
        combo.BorderBrush = Brushes.Transparent;
        combo.Resources["ComboBoxBackgroundPointerOver"] = _colors.ButtonHover;
        combo.Resources["ComboBoxBackgroundPressed"] = _colors.ButtonPressed;
        combo.Resources["ComboBoxBorderBrushPointerOver"] = _colors.Line;
        combo.Resources["ComboBoxBackgroundBorderBrushFocused"] = _colors.Accent;
        combo.SelectionBoxItemTemplate = new FuncDataTemplate<string>((value, _) =>
        {
            var caption = value switch
            {
                _ when value == T("Copy unchanged") => T("Copy"),
                _ when value == T("Move unchanged") => T("Move"),
                _ when value == T("Warn before replacement") => T("Warn first"),
                _ when value == T("Allow reversible JPEG XL archive") => T("Reversible JPEG XL archive"),
                _ => value
            };
            var text = Text(caption, 12, FontWeight.SemiBold);
            text.ClearValue(TextBlock.ForegroundProperty);
            return text;
        });
    }

    private ComboBox Select(string title, string selected, Action<string> action, params (string Key, string Caption)[] values)
    {
        var index = Array.FindIndex(values, value => value.Key == selected);
        var combo = new ComboBox
        {
            ItemsSource = values.Select(value => value.Caption).ToArray(), SelectedIndex = Math.Max(index, 0),
            Background = _colors.Surface, BorderBrush = _colors.Line,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 31, Padding = new Thickness(7, 4), FontSize = 12
        };
        AutomationProperties.SetName(combo, title);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) action(values[combo.SelectedIndex].Key); };
        return combo;
    }

    private NumericUpDown Number(string title, decimal value, decimal min, decimal max, Action<decimal>? action = null,
        decimal step = 1, string format = "0", bool compact = true)
    {
        var field = new NumericUpDown
        {
            Value = value, Minimum = min, Maximum = max, Increment = step, FormatString = format,
            Background = _colors.Surface, BorderBrush = _colors.Line,
            MinWidth = 0, MinHeight = compact ? 25 : 31, FontSize = 12,
            Padding = new Thickness(7, compact ? 1 : 3), ShowButtonSpinner = false,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right
        };
        AutomationProperties.SetName(field, title);
        if (compact)
        {
            field.VerticalAlignment = VerticalAlignment.Center;
            field.Resources["TextControlThemeMinHeight"] = field.MinHeight;
        }
        if (action is not null)
            field.ValueChanged += (_, _) => { if (field.Value is { } updated) action(updated); };
        return field;
    }

    private Control Quality(string label, int value, Action<int> changed, TextBlock? display = null)
        => IntegerSlider(label, value, 0, 100, changed, display);

    private Control IntegerSlider(string label, int value, int minimum, int maximum, Action<int> changed, TextBlock? display = null, string? help = null)
    {
        var number = display ?? Text(value.ToString(), 11.5, muted: true);
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = value, SmallChange = 1, LargeChange = maximum > 9 ? 10 : 1,
            TickFrequency = 1, IsSnapToTickEnabled = true, Height = 25
        };
        AutomationProperties.SetName(slider, label);
        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property != RangeBase.ValueProperty) return;
            var selected = (int)Math.Round(slider.Value);
            changed(selected);
            if (display is null) number.Text = selected.ToString();
        };
        var row = Stack(1, Across(Text(label, 12, FontWeight.SemiBold), number), slider);
        if (help is not null)
        {
            ToolTip.SetTip(row, help);
            AutomationProperties.SetHelpText(slider, help);
        }
        return row;
    }
}
