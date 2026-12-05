using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Velopack;
using Velopack.Exceptions;
using Velopack.Locators;
using Velopack.Sources;

namespace ImageReducer.App;

internal static class ApplicationUpdates
{
    internal const string Repository = "https://github.com/attixray/image-reducer";
    private const string TokenVariable = "IMAGEREDUCER_GITHUB_TOKEN";
    private const string TestFeedVariable = "IMAGEREDUCER_TEST_UPDATE_FEED";
    private const string SetupGate = @"Local\ImageReducer.SetupGuard";

    internal static string CurrentVersion => VelopackLocator.Current.CurrentlyInstalledVersion?.ToString()
        ?? typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+', 2)[0];

    internal static UpdateManager? Create(out string unavailable)
    {
        var locator = VelopackLocator.Current;
        if (locator is { AppId: "ImageReducer.Desktop", CurrentlyInstalledVersion: not null, IsPortable: false })
        {
            unavailable = "";
            var token = Environment.GetEnvironmentVariable(TokenVariable)?.Trim();
            return new UpdateManager(new PublishedGithubSource(token));
        }

        if (locator is { AppId: "ImageReducer.UpdateTest", CurrentlyInstalledVersion: not null, IsPortable: false })
        {
            var folder = Environment.GetEnvironmentVariable(TestFeedVariable);
            if (!string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) && Directory.Exists(folder))
            {
                unavailable = "";
                return new UpdateManager(new SimpleFileSource(new DirectoryInfo(folder)));
            }
            unavailable = string.Format(UiText.Get("Set {0} to the local update feed directory."), TestFeedVariable);
            return null;
        }

        unavailable = UiText.Get("In-app updates are available after installing Image Reducer with Setup.");
        return null;
    }

    internal static string ErrorMessage(Exception exception, string fallback) => exception switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound }
            => string.Format(UiText.Get("GitHub denied access to the update feed. For a private release, start Image Reducer with a read-only repository token in {0}."), TokenVariable),
        AcquireLockFailedException => UiText.Get("Another Image Reducer update is in progress. Try again shortly."),
        ChecksumFailedException => UiText.Get("The downloaded update failed verification. Download it again."),
        _ => UiText.Get(fallback)
    };

    internal static void WaitForSetup()
    {
        if (!OperatingSystem.IsWindows() || VelopackLocator.Current is not { IsPortable: false, CurrentlyInstalledVersion: not null }) return;
        using var gate = new Mutex(false, SetupGate);
        try { gate.WaitOne(); }
        catch (AbandonedMutexException) { } // An interrupted setup released the gate.
        gate.ReleaseMutex();
    }

    internal static bool HasRunningPeers()
    {
        var path = Environment.ProcessPath!;
        var folder = Path.GetDirectoryName(path);
        return HasPeer(Path.GetFileNameWithoutExtension(path), folder) || HasPeer("ImageReducer.Worker", folder);
    }

    private static bool HasPeer(string name, string? folder)
    {
        var processes = Process.GetProcessesByName(name);
        try
        {
            foreach (var process in processes)
            {
                if (process.Id == Environment.ProcessId) continue;
                try
                {
                    if (string.Equals(folder, Path.GetDirectoryName(process.MainModule?.FileName), StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (InvalidOperationException) { } // The process exited during inspection.
                catch (Win32Exception) { return true; } // An elevated copy may be inaccessible.
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private sealed class PublishedGithubSource(string? token) : GithubSource(Repository, token, prerelease: false)
    {
        protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
        {
            var releases = await base.GetReleases(includePrereleases).ConfigureAwait(false);
            return releases.Where(release => release.PublishedAt.HasValue).ToArray();
        }
    }
}
