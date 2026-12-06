using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using ImageReducer.Batch.Files;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private bool _deletingSource;

    private Button AttachSourceFileMenu(Border row, Window owner, string path, Func<Task>? delete = null)
    {
        var menu = CreateSourceFileMenu(owner, path, delete);
        row.ContextMenu = menu;
        return SourceFileActionsButton(_ => menu.Open(row));
    }

    private Button SourceFileActionsButton(Action<Button> open)
    {
        var label = T("Source file actions");
        var button = ActionButton(label, subtle: true);
        button.Content = LineIcon("more", size: 15, inheritForeground: true);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.MinHeight = 25;
        button.Padding = new Thickness(4, 1);
        button.Click += (_, _) => open(button);
        SetHelp(button, label);
        return button;
    }

    private ContextMenu CreateSourceFileMenu(Window owner, string path, Func<Task>? delete = null) =>
        CreateSourceFileMenu(owner, () => path, delete);

    private ContextMenu CreateSourceFileMenu(Window owner, Func<string> getPath, Func<Task>? delete = null)
    {
        var revealLabel = T(OperatingSystem.IsWindows() ? "Reveal in File Explorer" : "Open containing folder");
        return new ContextMenu
        {
            Items =
            {
                Item(T("Open"), () => OpenSourceFileAsync(owner, getPath(), reveal: false)),
                Item(revealLabel, () => OpenSourceFileAsync(owner, getPath(), reveal: true)),
                Item(T("Delete"), delete),
                new Separator(),
                Item(T("Copy"), () => CopySourceToClipboardAsync(owner, getPath(), text: null)),
                Item(T("Copy file name"), () => CopyPath(DisplayName)),
                Item(T("Copy Full Path"), () => CopyPath(path => path))
            }
        };

        Task CopyPath(Func<string, string> getText)
        {
            var path = getPath();
            return CopySourceToClipboardAsync(owner, path, getText(path));
        }

        static MenuItem Item(string title, Func<Task>? action)
        {
            var item = new MenuItem { Header = title, IsEnabled = action is not null };
            if (action is not null) item.Click += async (_, _) => await action();
            return item;
        }
    }

    private async Task CopySourceToClipboardAsync(Window owner, string path, string? text)
    {
        try
        {
            if (owner.Clipboard is not { } clipboard) throw new InvalidOperationException(T("The clipboard is unavailable."));
            if (text is null)
            {
                using var file = await owner.StorageProvider.TryGetFileFromPathAsync(path) ??
                    throw new FileNotFoundException(T("The source file is no longer available."));
                await clipboard.SetFileAsync(file);
                await clipboard.FlushAsync();
            }
            else await clipboard.SetTextAsync(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ExternalException)
        {
            await ShowMessageAsync(T("Image Reducer"), F("Could not copy to the clipboard. {0}", ex.Message), owner);
        }
    }

    private async Task DeleteSourceFileAsync(SourceFile file)
    {
        if (_deletingSource || _recovering || _reviewing || _inventoryLoading || !_inventory.Contains(file)) return;
        _deletingSource = true;
        UpdateWorkspaceActions();
        try
        {
            var path = file.Path;
            var deletion = await Task.Run(() => SourceFileDeletion.PrepareAsync(path));
            var reason = deletion.RecycleUnavailable;
            var prompt = reason is null ? F("Move this file to the Recycle Bin?\n\n{0}", path) :
                F("{0}\n\nPermanently delete this file?\n\n{1}", T(reason), path);
            if (!IsVisible || !await ConfirmAsync(T("Delete source file"), prompt, T(reason is null ? "Delete" : "Delete permanently"), danger: true))
                return;
            await Task.Run(deletion.DeleteAsync);

            _sources.RemoveAll(source => PathComparer.Equals(source, path));
            if (_inventoryLoading)
            {
                await UpdateInventoryAsync();
                return;
            }
            _inventory.RemoveAll(source => PathComparer.Equals(source.Path, path));
            _excluded.Remove(path);
            _sourcePreviewCache.Remove(file);
            if (_focusedSourceFile is { } focused && PathComparer.Equals(focused.Path, path)) FocusSourceFile(null);
            RenderSources();
            RefreshBatchSummary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ExternalException)
        {
            if (IsVisible) await ShowMessageAsync(T("Delete source file"), F("Could not delete the source file. {0}", T(ex.Message)));
        }
        finally
        {
            _deletingSource = false;
            UpdateRuleStatus();
        }
    }
}
