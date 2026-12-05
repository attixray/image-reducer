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
    private readonly HashSet<string> _expandedDetails = ["rules-resolution"];
    private string _sourceEncoder = "jxl";
    private (TextBlock Resolution, TextBlock Encoding, TextBlock Savings, TextBlock Metadata)? _ruleSummaries;

    private Control BuildHandling()
    {
        var content = Stack(11,
            Segmented(T("Processing mode"), _mode, value =>
            {
                var refresh = _output is not null && ((_mode == "inplace") != (value == "inplace"));
                _mode = value;
                _state.LastMode = value;
                _ = PersistAsync();
                RenderWorkspace();
                if (refresh) _ = UpdateInventoryAsync();
            }, ("copy", T("Copy")), ("move", T("Move")), ("inplace", T("In place"))));

        if (_mode != "inplace")
        {
            var path = Text(_output ?? T("Choose an output folder"), 12, muted: true);
            var browse = ActionButton(T("Browse…"), BrowseOutputAsync, icon: "folder");
            var pathLabel = Text(T("Destination"), 12, FontWeight.SemiBold);
            var actions = Row(5, browse);
            if (_output is not null)
            {
                var label = T(OperatingSystem.IsWindows() ? "Open destination in File Explorer" : "Open destination in file manager");
                var open = ActionButton(label, OpenDestinationAsync);
                open.Content = LineIcon("openFolder", size: 16, inheritForeground: true);
                SetHelp(open, label);
                actions.Children.Add(open);
            }
            var location = Across(path, actions);
            ToolTip.SetTip(path, _output);
            location.ColumnSpacing = 6;
            content.Children.Add(Stack(4, pathLabel, new Border
            {
                Background = _colors.Subtle, CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 3), Child = location
            }));
        }
        else content.Children.Add(Hint(T("Validated replacements are written next to their originals.")));

        content.Children.Add(Check(T("Include subfolders"), _recursive, value =>
        {
            _recursive = value;
            _ = UpdateInventoryAsync();
        }));
        content.Children.Add(Divider());

        var fixExtensions = Check(T("Fix mismatched file extensions"), _fixMismatchedExtensions, value => _fixMismatchedExtensions = value);
        SetHelp(fixExtensions, T("Use the detected extension when keeping a JPEG, PNG, WebP or JPEG XL image in its original format."));
        if (_mode == "inplace")
        {
            content.Children.Add(Field(T("Other image formats"), Text(T("Keep unchanged"), 12, muted: true)));
            content.Children.Add(fixExtensions);
            content.Children.Add(Field(T("Other files"), Select(T("Other files"), _recycleOther ? "recycle" : "keep", value =>
            {
                _recycleOther = value == "recycle";
                UpdateRuleStatus();
            }, ("keep", T("Keep unchanged")), ("recycle", T("Move to Recycle Bin")))));
        }
        else
        {
            var moving = _mode == "move";
            content.Children.Add(TransferField(T("Other image formats"), moving ? _moveOtherImages : _profile.TransferOtherImages,
                moving, value =>
                {
                    if (moving) { _moveOtherImages = value; UpdateRuleStatus(); }
                    else Change(_profile with { TransferOtherImages = value });
                }));
            content.Children.Add(fixExtensions);
            content.Children.Add(TransferField(T("Other files"), moving ? _moveOtherFiles : _profile.TransferOtherFiles,
                moving, value =>
                {
                    if (moving) { _moveOtherFiles = value; UpdateRuleStatus(); }
                    else Change(_profile with { TransferOtherFiles = value });
                }));
        }

        if (_mode == "copy") content.Children.Add(Field(T("Original files"), Text(T("Keep in source"), 12, muted: true)));
        else
        {
            if (_mode == "move")
                content.Children.Add(Hint(T("Move removes each original after its output is verified. Recycled originals occupy space until you empty the Recycle Bin. You can empty it during conversion.")));
            var warning = Hint(T("Eligible originals can be permanently deleted after verified publication."));
            warning.Foreground = _colors.Warning;
            var warningRow = Across(LineIcon("shield", _colors.Warning, 15), warning, "23,*");
            warningRow.IsVisible = _permanent;
            content.Children.Add(Field(T("Processed originals"), Select(T("Processed originals"), _permanent ? "delete" : "recycle", value =>
            {
                _permanent = value == "delete";
                warningRow.IsVisible = _permanent;
            }, ("recycle", T("Move to Recycle Bin")), ("delete", T("Permanently delete")))));
            content.Children.Add(warningRow);
            content.Children.Add(Check(T("Remove folders emptied by the run"), _removeFolders, value => _removeFolders = value));
        }

        content.Children.Add(Divider());
        content.Children.Add(Across(LineIcon("shield", size: 15),
            Hint(T("XMP sidecars and Live Photo companions are reviewed with their images.")), "23,*"));
        return WorkspacePanel(T("File handling"), "folder", content, _fileHandlingExpanded, expanded =>
        {
            _fileHandlingExpanded = expanded;
            if (!_state.RememberFileHandlingPanelState) return Task.CompletedTask;
            _state.FileHandlingPanelExpanded = expanded;
            return PersistAsync();
        });
    }

    private Control TransferField(string title, bool transfer, bool moving, Action<bool> change) => Field(title,
        Select(title, transfer ? "transfer" : "skip", value => change(value == "transfer"),
            ("transfer", moving ? T("Move unchanged") : T("Copy unchanged")), ("skip", T("Skip"))));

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
        var header = Stack(5, title, BuildRulesProfileControls());
        var force = Check(T("Force output format"), _profile.ForceFormat, value => Change(_profile with { ForceFormat = value }));
        force.IsVisible = _profile.OutputFormat != "original";
        SetHelp(force, T("Require the selected format. If no eligible output can be produced in that format, the file is skipped. With this off, the original can win."));
        var output = Stack(2, Across(Text(T("Output format"), 13, FontWeight.SemiBold), force),
            Segmented(T("Output format"), _profile.OutputFormat, value => Change(_profile with { OutputFormat = value }, true),
                ("original", T("Source format")), ("jpeg", T("JPEG")), ("jxl", T("JPEG XL"))));

        return Surface(Stack(8, header, Divider(), output, BuildRulesSections()), new Thickness(12));
    }

    private Control BuildRulesSections()
    {
        TextBlock Summary() => new()
        {
            Foreground = _colors.Muted, FontSize = 11.5, TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        var summaries = (Resolution: Summary(), Encoding: Summary(), Savings: Summary(), Metadata: Summary());
        _ruleSummaries = summaries;
        var savings = RuleSection("savings", T("Size savings goals"), BuildSavingsOptions(), summaries.Savings);
        if (savings.Header is Control header) SetHelp(header, FullResolutionSavingsHelp());
        var sections = Stack(4,
            RuleSection("resolution", T("Resolution"), BuildResolutionOptions(), summaries.Resolution),
            RuleSection("encoding", T("Encoding"), BuildEncodingOptions(), summaries.Encoding),
            savings,
            RuleSection("metadata", T("Metadata"), BuildMetadataOptions(), summaries.Metadata));
        sections.Resources["ExpanderHeaderBackground"] = _colors.Subtle;
        sections.Resources["ExpanderHeaderBorderBrush"] = _colors.Line;
        UpdateRuleSummaries();
        return sections;
    }

    private Expander RuleSection(string key, string label, Control content, TextBlock summary)
    {
        var section = CreateExpander(label, content, summary);
        section.MinHeight = 32;
        TrackExpansion("rules-" + key, section);
        return section;
    }

    private Control BuildResolutionOptions()
    {
        var options = Stack(5, Segmented(T("Resolution"), _profile.Resolution, value => Change(_profile with { Resolution = value }, true),
            ("keep", T("Keep original")), ("resize", T("Resize to limits"))));
        if (_profile.Resolution == "resize")
        {
            options.Children.Add(BuildLimits());
            var require = Check(T("Require these resolution limits"), _profile.RequireLimits, value => Change(_profile with { RequireLimits = value }));
            SetHelp(require, T("An eligible output must fit the limits even if it misses the size savings goals. If none fits, the file is skipped."));
            options.Children.Add(require);
            options.Children.Add(Field(T("Resampling filter"), Select(T("Resampling filter"), _profile.Filter,
                value => Change(_profile with { Filter = value }), ("lanczos3", T("Lanczos3")), ("bilinear", T("Bilinear")), ("box", T("Box")))));
        }
        return options;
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

        width.Width = height.Width = pixels.Width = 74;
        var dimensions = Row(4,
            Text(T("Width:"), 12, muted: true), width, Text("px", 12, muted: true),
            Text("×", 12, muted: true),
            Text(T("Height:"), 12, muted: true), height, Text("px", 12, muted: true));
        dimensions.Margin = new Thickness(24, 0, 0, 0);
        return Stack(3, boundingBox, dimensions, Row(7, megapixelLimit, pixels, Text("MP", 12, muted: true)));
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
        var original = Number(T("Minimum savings vs. original (%)"), (decimal)_profile.OriginalSavings, 0, 100,
            value => Change(_profile with { OriginalSavings = (double)value }), format: "0.##");
        var originalField = Field(T("Minimum savings vs. original (%)"), original);
        var originalHelp = T("A 10% goal against an original of 1 MB requires a resize of 900 kB or smaller.");
        SetHelp(original, originalHelp);
        SetHelp(originalField, originalHelp);
        var extra = Number(T("Savings against best full-resolution result (%)"), (decimal)(_profile.FullSavings ?? 10),
            0, 100, value => Change(_profile with { FullSavings = (double)value }), format: "0.##");
        extra.IsEnabled = _profile.FullSavings.HasValue;
        var compare = Check(T("Compare against the full-resolution result"), extra.IsEnabled, enabled =>
        {
            extra.IsEnabled = enabled;
            Change(_profile with { FullSavings = enabled ? (double)(extra.Value ?? 10) : null });
        });
        SetHelp(compare, T("Also require the resize to save space compared with the best eligible full-resolution result."));
        var extraField = Field(T("Additional savings (%)"), extra);
        var fullResolutionHelp = FullResolutionSavingsHelp();
        SetHelp(extra, fullResolutionHelp, showOnDisabled: true);
        SetHelp(extraField, fullResolutionHelp);
        var margin = Number(T("Estimate margin (%)"), (decimal)_profile.SavingsEstimateMargin, 0, 100,
            value => Change(_profile with { SavingsEstimateMargin = (double)value }), format: "0.##");
        margin.IsEnabled = _profile.FastSavingsEstimate;
        var estimate = Check(T("Fast savings estimate"), _profile.FastSavingsEstimate, enabled =>
        {
            margin.IsEnabled = enabled;
            Change(_profile with { FastSavingsEstimate = enabled });
        });
        SetHelp(estimate, T("For optional JPEG XL resizing at Effort 6–9, test the size at Effort 4 first. Estimates can miss smaller outputs. Mandatory limits always use the selected effort."));
        SetHelp(margin, T("Run the selected effort when the estimate is within this percentage above the size limit. A larger margin tests more files at the selected effort."), showOnDisabled: true);
        return Stack(7, originalField, compare, extraField, estimate, Field(T("Estimate margin (%)"), margin));
    }

    private static string FullResolutionSavingsHelp() => T("A 10% goal against the best full-resolution result of 820 kB requires a resize of 738 kB or smaller. It must also meet the goal against the original.");

    private Control BuildMetadataOptions()
    {
        var coverage = Select(T("Metadata coverage"), _profile.Coverage, value => Change(_profile with { Coverage = value }),
            ("strict", T("Strict coverage")), ("standard", T("Standard coverage")));
        var loss = Select(T("If metadata would be lost"), _profile.MetadataLoss, value => Change(_profile with { MetadataLoss = value }),
            ("protect", T("Protect originals")), ("warn", T("Warn before replacement")), ("log", T("Allow and log only")));
        var motion = Select(T("Motion Photos"), _profile.ArchiveMotion ? "archive" : "playback",
            value => Change(_profile with { ArchiveMotion = value == "archive" }),
            ("playback", T("Keep direct playback")), ("archive", T("Allow reversible JPEG XL archive")));
        var verify = Check(T("Full output verification"), _profile.FullVerification, value => Change(_profile with { FullVerification = value }));
        SetHelp(verify, T("Decode ordinary re-encodes and compare unchanged copies by content. Source removal and lossless routes also use their required safety checks."));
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
        SetHelp(verify, T("Decode the saved output to check it before publication. This takes extra processing time."));
        var fileTimes = Check(T("Files"), _profile.PreserveFileTimes, value => Change(_profile with { PreserveFileTimes = value }));
        var folderTimes = Check(T("Folders"), _profile.PreserveFolderTimes, value => Change(_profile with { PreserveFolderTimes = value }));
        AutomationProperties.SetName(fileTimes, T("Preserve file timestamps"));
        AutomationProperties.SetName(folderTimes, T("Preserve folder timestamps"));
        return Stack(4, Across(preserve, coverage, "1.08*,1*"),
            Field(T("If metadata would be lost"), loss),
            Field(T("Privacy"), Select(T("Privacy"), _profile.Privacy, value => Change(_profile with { Privacy = value }),
                ("none", T("No required removal")), ("gps", T("Remove GPS")), ("all", T("Remove GPS and EXIF")))),
            Check(T("Preserve embedded thumbnails"), _profile.PreserveThumbnail, value => Change(_profile with { PreserveThumbnail = value })),
            verify, Field(T("Motion Photos"), motion),
            Field(T("Preserve timestamps"), Row(6, fileTimes, folderTimes)));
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

    private Expander CreateExpander(string label, Control content, TextBlock? summary = null)
    {
        var title = Text(label, 13, FontWeight.SemiBold);
        Control header = title;
        if (summary is not null)
        {
            var columns = Across(title, summary, "Auto,*");
            columns.ColumnSpacing = 9;
            header = columns;
        }
        var expander = new Expander
        {
            Header = header, Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(9, 5), BorderThickness = new Thickness(0), Background = _colors.Subtle,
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
        }
        var policy = _profile.MetadataLoss switch
        {
            "protect" => T("Protect"), "warn" => T("Warn"), _ => T("Log")
        };
        summaries.Resolution.Text = string.Join("  ·  ", resolution);
        summaries.Encoding.Text = _profile.OutputFormat switch
        {
            "original" => F("JPEG Q{0}  ·  JXL Q{1}  ·  WebP Q{2}", _profile.JpegQuality, _profile.JxlQuality, _profile.WebpQuality),
            "jpeg" => F("JPEG Q{0}  ·  {1}", _profile.JpegQuality, _profile.Subsampling == "420" ? "4:2:0" : "4:4:4"),
            _ => F("JXL Q{0}  ·  Effort {1}", _profile.JxlQuality, _profile.JxlEffort)
        };
        summaries.Savings.Text = _profile.FullSavings is double full
            ? F("{0:0.##}% vs original  ·  {1:0.##}% vs full", _profile.OriginalSavings, full)
            : F("{0:0.##}% vs original", _profile.OriginalSavings);
        if (_profile.CanEstimateResizeSavings("jxl"))
            summaries.Savings.Text += "  ·  " + F("Estimate +{0:0.##}%", _profile.SavingsEstimateMargin);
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

    private Control Segmented(string label, string selected, Action<string> change, params (string Key, string Caption)[] values)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", values.Select(_ => "*"))) };
        for (var i = 0; i < values.Length; i++)
        {
            var (key, caption) = values[i];
            var button = ActionButton(caption, () =>
            {
                if (selected != key) change(key);
                return Task.CompletedTask;
            }, subtle: selected != key, active: selected == key);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.Padding = new Thickness(3, 4);
            button.Margin = new Thickness(1, 0);
            if (selected == key)
            {
                button.BorderBrush = _colors.ActiveInk;
                button.Resources["ButtonBorderBrushPointerOver"] = _colors.ActiveInk;
                button.Resources["ButtonBorderBrushPressed"] = _colors.ActiveInk;
                AutomationProperties.SetItemStatus(button, T("Selected"));
            }
            AutomationProperties.SetName(button, F("{0} — {1}", label, caption));
            Put(grid, button, i);
        }
        return new Border { Child = grid, Background = _colors.Subtle, BorderBrush = _colors.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(2) };
    }

    private Control Field(string label, Control control)
    {
        var title = Text(label, 12, muted: true, wrap: true);
        title.Margin = new Thickness(0, 0, 8, 0);
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Across(title, control, "1.08*,1*");
    }

    private CheckBox Check(string? label, bool enabled, Action<bool>? action = null)
    {
        var check = new CheckBox { IsChecked = enabled, MinHeight = 25, MinWidth = label is null ? 23 : 0, Padding = new Thickness(4, 1, 0, 1) };
        if (label is not null)
        {
            check.Content = Text(label, 12, wrap: true);
            AutomationProperties.SetName(check, label);
        }
        if (action is not null) check.IsCheckedChanged += (_, _) => action(check.IsChecked == true);
        return check;
    }

    private ComboBox Select(string title, string selected, Action<string> action, params (string Key, string Caption)[] values)
    {
        var index = Array.FindIndex(values, value => value.Key == selected);
        var combo = new ComboBox
        {
            ItemsSource = values.Select(value => value.Caption).ToArray(), SelectedIndex = Math.Max(index, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 31, Padding = new Thickness(7, 4), FontSize = 12
        };
        AutomationProperties.SetName(combo, title);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) action(values[combo.SelectedIndex].Key); };
        return combo;
    }

    private NumericUpDown Number(string title, decimal value, decimal min, decimal max, Action<decimal>? action = null, decimal step = 1, string format = "0")
    {
        var field = new NumericUpDown
        {
            Value = value, Minimum = min, Maximum = max, Increment = step, FormatString = format,
            MinWidth = 0, MinHeight = 29, FontSize = 12, Padding = new Thickness(7, 3), ShowButtonSpinner = false,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right
        };
        AutomationProperties.SetName(field, title);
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
