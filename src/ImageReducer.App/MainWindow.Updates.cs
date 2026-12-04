using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Velopack;

namespace ImageReducer.App;

internal sealed partial class MainWindow
{
    private async Task ShowUpdatesAsync(Window owner, Func<bool> preferencesModified)
    {
        var manager = ApplicationUpdates.Create(out var unavailable);
        if (manager is null)
        {
            await ShowMessageAsync(T("Check for updates"), unavailable, owner);
            return;
        }

        var title = T("Check for updates");
        var window = NewDialog(title, 545, 280);
        var status = Text(T("Checking for updates…"), wrap: true);
        var bar = new ProgressBar { Height = 7, IsIndeterminate = true, Foreground = _colors.Accent };
        using var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        window.Closed += (_, _) => cancel.Cancel();
        UpdateInfo? available = null;
        VelopackAsset? ready = null;

        var restart = ActionButton(T("Restart and install"), async () =>
        {
            if (ready is null || !CanRestart()) return;
            var message = Modified || preferencesModified()
                ? T("Image Reducer will close and restart. Unsaved rules and preferences will be discarded.")
                : T("Image Reducer will close and restart to apply the update.");
            if (!await ConfirmAsync(F("Install version {0}?", ready.Version), message, T("Restart and install"),
                owner: window, dismiss: T("Keep working")) || !CanRestart()) return;
            try
            {
                manager.WaitExitThenApplyUpdates(ready);
                ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown();
            }
            catch (Exception exception)
            {
                status.Text = ApplicationUpdates.ErrorMessage(exception, "The update could not be started. Try restarting again.");
            }
        }, primary: true);
        restart.IsVisible = false;

        bool CanRestart()
        {
            if (_converting)
            {
                status.Text = T("Finish or safely abort the conversion before installing the update.");
                return false;
            }
            if (_recovering)
            {
                status.Text = T("Wait for recovery to finish before restarting.");
                return false;
            }
            if (ApplicationUpdates.HasRunningPeers())
            {
                status.Text = T("Close the other Image Reducer window or wait for its worker to finish before restarting.");
                return false;
            }
            return true;
        }

        Button? download = null;
        download = ActionButton(T("Download update"), async () =>
        {
            if (available is null) return;
            download!.IsVisible = false;
            bar.Value = 0;
            bar.IsIndeterminate = false;
            bar.IsVisible = true;
            status.Text = F("Downloading version {0}…", available.TargetFullRelease.Version);
            IProgress<int> progress = new Progress<int>(percent => bar.Value = percent);
            try
            {
                await manager.DownloadUpdatesAsync(available, progress.Report, token);
                if (!token.IsCancellationRequested) ShowReady(available.TargetFullRelease);
            }
            catch (Exception exception)
            {
                if (token.IsCancellationRequested) return;
                status.Text = ApplicationUpdates.ErrorMessage(exception, "The update could not be downloaded. Try again.");
                download.IsVisible = true;
            }
            finally { bar.IsVisible = false; }
        }, primary: true);
        download.IsVisible = false;

        void ShowReady(VelopackAsset asset)
        {
            ready = asset;
            status.Text = F("Version {0} is ready to install.", asset.Version);
            restart.IsVisible = true;
        }

        window.Content = DialogLayout(title, F("Installed version {0}", ApplicationUpdates.CurrentVersion),
            Scroll(Stack(12, status, bar)), ActionButton(T("Close"), () => CloseAsync(window)), download, restart);
        var displayed = window.ShowDialog(owner);
        try
        {
            if (manager.UpdatePendingRestart is { } pending)
                ShowReady(pending);
            else
            {
                available = await manager.CheckForUpdatesAsync();
                if (!token.IsCancellationRequested)
                {
                    status.Text = available is null ? T("No newer published version is available.")
                        : F("Version {0} is available.", available.TargetFullRelease.Version);
                    download.IsVisible = available is not null;
                }
            }
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
                status.Text = ApplicationUpdates.ErrorMessage(exception, "The update feed could not be checked. Check your connection and try again.");
        }
        finally { bar.IsVisible = false; }
        await displayed;
    }
}
