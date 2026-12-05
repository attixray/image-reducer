using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ImageReducer.Batch;
using static ImageReducer.App.ProfileNames;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private Button? _rulesProfilePicker;
    private TextBlock? _rulesProfileTitle;
    private Border? _rulesProfileModified;
    private Button? _rulesSaveProfile;
    private Button? _rulesProfileActions;
    private MenuItem? _rulesDuplicateProfile;
    private MenuItem? _rulesResetProfile;

    private Control BuildRulesProfileControls()
    {
        _rulesProfileTitle = Text(null, 12.5, FontWeight.SemiBold, wrap: true);
        _rulesProfileTitle.ClearValue(TextBlock.ForegroundProperty);
        var chevron = LineIcon("right", size: 14, inheritForeground: true);
        chevron.RenderTransform = new RotateTransform(90);
        var profileName = Across(LineIcon("layers", _colors.Accent, 15), _rulesProfileTitle, "17,*");
        profileName.ColumnSpacing = 6;
        var pickerContent = Across(profileName, chevron);
        pickerContent.ColumnSpacing = 5;
        _rulesProfilePicker = ActionButton(T("Active profile"));
        _rulesProfilePicker.Content = pickerContent;
        _rulesProfilePicker.HorizontalAlignment = HorizontalAlignment.Stretch;
        _rulesProfilePicker.HorizontalContentAlignment = HorizontalAlignment.Stretch;

        _rulesSaveProfile = ActionButton(T("Save"), SaveActiveProfileAsync);
        _rulesProfileActions = ActionButton(T("Profile actions"));
        _rulesProfileActions.Content = LineIcon("more", size: 16, inheritForeground: true);
        _rulesProfileActions.MinWidth = 33;
        _rulesProfileActions.Padding = new Thickness(7, 4);
        ToolTip.SetTip(_rulesProfileActions, T("Profile actions"));
        RefreshRulesProfileMenus();

        var row = Across(_rulesProfilePicker, Row(5, _rulesSaveProfile, _rulesProfileActions));
        row.ColumnSpacing = 5;
        return row;
    }

    private void RefreshRulesProfileMenus()
    {
        if (_rulesProfilePicker is null || _rulesProfileActions is null) return;
        var profiles = new ProfilePickerFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void AddProfile(ProfileEntry entry)
        {
            var name = ProfileName(entry);
            var label = Text(name, wrap: true);
            label.ClearValue(TextBlock.ForegroundProperty);
            label.MaxWidth = 320;
            var item = ProfileMenuItem(profiles, name, () => ChooseProfileAsync(entry));
            item.Header = label;
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = SameName(entry.Rules.Name, _profile.Name);
            profiles.Items.Add(item);
        }
        profiles.Items.Add(new MenuItem { Header = T("Built-in profiles"), IsEnabled = false });
        foreach (var profile in Presets.All) AddProfile(ProfileEntry.FromPreset(profile));
        if (_state.Profiles.Count != 0)
        {
            profiles.Items.Add(new Separator());
            profiles.Items.Add(new MenuItem { Header = T("My profiles"), IsEnabled = false });
            foreach (var entry in _state.Profiles) AddProfile(entry);
        }
        _rulesProfilePicker.Flyout = profiles;

        var actions = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var active = _state.Profiles.FirstOrDefault(entry => SameName(entry.Rules.Name, _saved.Rules.Name));
        actions.Items.Add(ProfileMenuItem(actions, T("Save as…"), SaveAsProfileAsync));
        _rulesDuplicateProfile = ProfileMenuItem(actions, T("Duplicate"), DuplicateProfileAsync);
        _rulesDuplicateProfile.IsEnabled = !Modified;
        actions.Items.Add(_rulesDuplicateProfile);
        _rulesResetProfile = ProfileMenuItem(actions, T("Reset changes"), ResetProfileAsync);
        _rulesResetProfile.IsEnabled = Modified;
        actions.Items.Add(_rulesResetProfile);
        if (active is not null)
        {
            actions.Items.Add(ProfileMenuItem(actions, T("Rename profile"), () => NameProfileAsync(ProfileNameAction.Rename, active, this)));
            actions.Items.Add(ProfileMenuItem(actions, T("Delete profile"), () => DeleteProfileAsync(active, this)));
        }
        actions.Items.Add(new Separator());
        actions.Items.Add(ProfileMenuItem(actions, T("Manage profiles"), ShowProfilesAsync));
        _rulesProfileActions.Flyout = actions;
    }

    private sealed class ProfilePickerFlyout : MenuFlyout
    {
        protected override Control CreatePresenter()
        {
            var presenter = base.CreatePresenter();
            presenter.MaxHeight = 360;
            return presenter;
        }
    }

    private MenuItem ProfileMenuItem(MenuFlyout menu, string label, Func<Task> action)
    {
        var item = new MenuItem { Header = label };
        AutomationProperties.SetName(item, label);
        item.Click += async (_, _) =>
        {
            menu.Hide();
            try { await action(); }
            catch (Exception exception) { await ShowMessageAsync(T("Image Reducer"), exception.Message); }
        };
        return item;
    }

    private void UpdateRulesProfileControls()
    {
        if (_rulesProfilePicker is null || _rulesProfileTitle is null || _rulesProfileModified is null ||
            _rulesSaveProfile is null) return;
        var name = ProfileName(CurrentProfile);
        var custom = IsCustom;
        var modified = Modified;
        _rulesProfileTitle.Text = name;
        ToolTip.SetTip(_rulesProfilePicker, name);
        AutomationProperties.SetHelpText(_rulesProfilePicker, name);
        _rulesProfileModified.IsVisible = modified;
        _rulesSaveProfile.IsVisible = custom && modified;
        if (_rulesDuplicateProfile is not null) _rulesDuplicateProfile.IsEnabled = !modified;
        if (_rulesResetProfile is not null) _rulesResetProfile.IsEnabled = modified;
    }

    private static string ProfileName(ProfileEntry entry) => Presets.All.Any(profile => profile.Name == entry.Rules.Name)
        ? BuiltInProfileName(entry.Rules.Name) : entry.Rules.Name;

    // The persisted preset keys also identify profiles saved by earlier releases.
    private static string BuiltInProfileName(string key) => T(key switch
    {
        "Reduced JXL (1920 / 3MP / not strict)" => "Reduced JXL — 1920 px / 3 MP (Standard)",
        "Reduced JXL (2880 / 6.3MP / not strict)" => "Reduced JXL — 2880 px / 6.3 MP (Standard)",
        "Reduced JXL (3840 / 12MP / not strict)" => "Reduced JXL — 3840 px / 12 MP (Standard)",
        "Reduced JXL (3840 / 12MP / strict)" => "Reduced JXL — 3840 px / 12 MP (Strict)",
        _ => key
    });

    private Task ResetProfileAsync() => ChooseProfileAsync(_saved);

    private async Task ChooseProfileAsync(ProfileEntry entry)
    {
        var reset = SameName(_profile.Name, entry.Rules.Name);
        if (reset && !Modified) return;
        if (Modified && !await ConfirmAsync(T("Discard unsaved rules?"),
                reset ? F("Restore the saved rules for {0}?", ProfileName(entry)) :
                    F("Switching to {0} discards the current unsaved rule changes.", ProfileName(entry)),
                reset ? T("Reset changes") : T("Switch profile")))
        {
            RefreshRulesProfileMenus();
            return;
        }
        var refresh = _recursive != entry.Recursive;
        LoadProfile(entry);
        RenderWorkspace();
        if (!reset) await PersistAsync();
        if (refresh) await UpdateInventoryAsync();
    }

    private void LoadProfile(ProfileEntry entry)
    {
        _saved = entry;
        _profile = entry.Rules;
        _recursive = entry.Recursive;
        _recycleOther = entry.RecycleOther;
        _moveOtherImages = entry.MoveOtherImages;
        _moveOtherFiles = entry.MoveOtherFiles;
        _state.ActiveProfile = entry.Rules.Name;
    }

    private Task SaveActiveProfileAsync()
    {
        var index = _state.Profiles.FindIndex(entry => SameName(entry.Rules.Name, _saved.Rules.Name));
        if (index < 0) return Task.CompletedTask;
        var current = CurrentProfile;
        if (SaveProfile(current, index, activate: true) is { } error)
        {
            Notice(error);
            return Task.CompletedTask;
        }
        _saved = current;
        RefreshRulesProfileMenus();
        UpdateRuleStatus();
        return Task.CompletedTask;
    }

    private enum ProfileNameAction { SaveAs, Rename, Duplicate }

    private Task SaveAsProfileAsync() => NameProfileAsync(ProfileNameAction.SaveAs, CurrentProfile, this);

    private Task DuplicateProfileAsync() => Modified ? Task.CompletedTask : NameProfileAsync(ProfileNameAction.Duplicate, _saved, this);

    private bool ProfileNameExists(string name) => AllProfiles.Any(profile =>
        SameName(profile.Rules.Name, name) || SameName(ProfileName(profile), name));

    private async Task NameProfileAsync(ProfileNameAction action, ProfileEntry profile, Window owner)
    {
        var title = action switch
        {
            ProfileNameAction.Rename => T("Rename profile"),
            ProfileNameAction.Duplicate => T("Duplicate as…"),
            _ => T("Save profile as…")
        };
        var window = NewDialog(title, 470, 255);
        var currentName = ProfileName(profile);
        var initialName = action == ProfileNameAction.Duplicate ? NextAvailable(currentName, ProfileNameExists) : currentName;
        var field = new TextBox { Text = initialName, MaxLength = MaximumLength, Watermark = T("Profile name") };
        AutomationProperties.SetName(field, T("Profile name"));
        var error = Hint("");
        error.Foreground = _colors.Warning;
        void ReportError(string message)
        {
            error.Text = message;
            field.Focus();
        }

        var save = ActionButton(action == ProfileNameAction.Duplicate ? T("Duplicate") : T("Save"), async () =>
        {
            var name = field.Text?.Trim() ?? "";
            if (name.Length is 0 or > MaximumLength || name.Any(char.IsControl))
            {
                ReportError(T("Enter a profile name."));
                return;
            }
            var index = _state.Profiles.FindIndex(entry => SameName(entry.Rules.Name, profile.Rules.Name));
            var sameName = SameName(profile.Rules.Name, name) || SameName(currentName, name);
            var mayKeepName = sameName && index >= 0 && action != ProfileNameAction.Duplicate;
            if (!mayKeepName && ProfileNameExists(name))
            {
                ReportError(sameName && action == ProfileNameAction.SaveAs
                    ? T("Built-in profiles are read-only. Enter a new name.")
                    : T("This profile name is already in use."));
                return;
            }

            if (sameName && action == ProfileNameAction.SaveAs)
            {
                if (profile == _saved)
                {
                    window.Close();
                    return;
                }
                name = profile.Rules.Name;
                if (!await ConfirmAsync(T("Overwrite profile?"), F("Replace the saved rules for {0} with the current changes?", name),
                        T("Overwrite"), owner: window)) return;
            }

            var renamed = action == ProfileNameAction.Rename;
            if (renamed && index < 0) return;
            var activate = !renamed || SameName(_profile.Name, profile.Rules.Name);
            var saved = profile with { Rules = profile.Rules with { Name = name } };
            if (SaveProfile(saved, renamed || mayKeepName ? index : -1, activate) is { } failure)
            {
                ReportError(failure);
                return;
            }
            if (!renamed) LoadProfile(saved);
            else if (activate)
            {
                _saved = saved;
                _profile = _profile with { Name = name };
            }
            RefreshRulesProfileMenus();
            UpdateRuleStatus();
            window.Close();
        }, primary: true);
        save.IsDefault = true;
        SetFixedDialogContent(window, DialogLayout(title, null, Stack(8, Text(T("Profile name"), weight: FontWeight.SemiBold), field, error),
            ActionButton(T("Cancel"), () => CloseAsync(window)), save));
        window.Opened += (_, _) => { field.Focus(); field.SelectAll(); };
        await window.ShowDialog(owner);
    }

    private string? SaveProfile(ProfileEntry profile, int index, bool activate)
    {
        var previous = index >= 0 ? _state.Profiles[index] : null;
        var previousActive = _state.ActiveProfile;
        if (previous is null) _state.Profiles.Add(profile);
        else _state.Profiles[index] = profile;
        if (activate) _state.ActiveProfile = profile.Rules.Name;

        try { _state.Save(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (previous is null) _state.Profiles.RemoveAt(_state.Profiles.Count - 1);
            else _state.Profiles[index] = previous;
            _state.ActiveProfile = previousActive;
            return F("Settings could not be saved. {0}", exception.Message);
        }
        return null;
    }

    private async Task DeleteProfileAsync(ProfileEntry profile, Window owner)
    {
        var name = profile.Rules.Name;
        var active = SameName(_profile.Name, name);
        var message = active && Modified
            ? F("Delete the saved profile {0} and discard its unsaved rule changes?", name)
            : F("Delete the saved profile {0}?", name);
        if (!await ConfirmAsync(T("Delete profile?"), message, T("Delete profile"), danger: true, owner: owner) ||
            !_state.Profiles.Remove(profile)) return;
        var refresh = false;
        if (active)
        {
            var fallback = AllProfiles.First();
            refresh = _recursive != fallback.Recursive;
            LoadProfile(fallback);
            RenderWorkspace();
        }
        else RefreshRulesProfileMenus();
        await PersistAsync();
        if (refresh) await UpdateInventoryAsync();
    }

    private async Task ShowProfilesAsync()
    {
        var window = NewDialog(T("Manage profiles"), 590, 485);
        var list = Stack(9);
        void Populate()
        {
            list.Children.Clear();
            list.Children.Add(Text(T("My profiles"), 15, FontWeight.SemiBold));
            if (_state.Profiles.Count == 0) list.Children.Add(Hint(T("Use Save current as… to create an editable profile.")));
            foreach (var profile in _state.Profiles.ToArray())
            {
                var name = profile.Rules.Name;
                var caption = SameName(_profile.Name, name) ? F("{0}  ·  Active", name) : name;
                var rename = ActionButton(T("Rename"), async () => { await NameProfileAsync(ProfileNameAction.Rename, profile, window); Populate(); });
                AutomationProperties.SetName(rename, F("Rename {0}", name));
                var delete = ActionButton(T("Delete"), async () =>
                {
                    await DeleteProfileAsync(profile, window);
                    Populate();
                }, subtle: true);
                AutomationProperties.SetName(delete, F("Delete {0}", name));
                list.Children.Add(Across(Text(caption, wrap: true), Row(5, rename, delete)));
            }
            list.Children.Add(Divider());
            list.Children.Add(Text(T("Built-in profiles"), 15, FontWeight.SemiBold));
            foreach (var profile in Presets.All) list.Children.Add(Hint(BuiltInProfileName(profile.Name)));
        }
        Populate();
        window.Content = DialogLayout(T("Manage profiles"), null, Scroll(list),
            ActionButton(T("Save current as…"), async () => { await NameProfileAsync(ProfileNameAction.SaveAs, CurrentProfile, window); Populate(); }),
            ActionButton(T("Done"), () => CloseAsync(window), primary: true));
        await window.ShowDialog(this);
    }

    private Task PersistAsync()
    {
        try { _state.Save(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Notice(F("Settings could not be saved. {0}", exception.Message));
        }
        return Task.CompletedTask;
    }
}
