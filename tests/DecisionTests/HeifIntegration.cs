using ImageReducer.Batch;
using ImageReducer.Batch.Files;

internal static class HeifIntegration
{
    internal static async Task RunAsync(string fixtures, string scratch)
    {
        Directory.CreateDirectory(scratch);
        var engine = new BatchEngine(Path.Combine(scratch, "journal"));
        var convert = new ProcessingProfile { Resolution = "keep", ForceFormat = true, JxlEffort = 3 };
        foreach (var (extension, kind) in new[] { (".heic", "heif"), (".avif", "avif") })
        {
            string path = Path.Combine(fixtures, "alpha" + extension);
            var settings = new BatchSettings
            {
                Sources = [path],
                OutputFolder = Path.Combine(scratch, "converted-" + kind),
                PreventSleep = false
            };
            var list = await FileInventory.ListAsync([path], settings.OutputFolder, false, CancellationToken.None);
            Check(list.Files.Single().ExtensionKind == (kind == "heif" ? ImageKind.Heif : ImageKind.Avif),
                "Sources should show the input under its format group.");
            var plan = await engine.ScanAsync(settings, convert, null, default);
            Check(plan.Rows.Single() is { Action: "Process", Width: 72, Height: 48 } row && row.Kind == kind,
                "The selected still should appear in Review as a conversion candidate.");
            using (var sample = await engine.SampleAsync(plan, [path], null, default))
                Check(sample.Items.Single().OutputImage?.Format == "jxl", "Compare should render a JPEG XL sample.");
            var delivered = (await engine.RunAsync(plan, true, null, default)).Rows.Single();
            Check(delivered.Outcome == "Published" && delivered.Destination?.EndsWith(".jxl", StringComparison.Ordinal) == true &&
                File.Exists(delivered.Destination) && File.Exists(path), "JPEG XL publication failed. " + delivered.Reason);

            var forcedJpeg = await engine.ScanAsync(settings, convert with { OutputFormat = "jpeg" }, null, default);
            Check(forcedJpeg.Rows.Single().Action == "Skip", "Forcing JPEG must leave a transparent source intact.");

            string mislabeled = Path.Combine(scratch, "wrong-" + kind + ".jpg");
            File.Copy(path, mislabeled);
            var renamePlan = await engine.ScanAsync(settings with
            {
                Sources = [mislabeled],
                FixMismatchedExtensions = true,
                OutputFolder = Path.Combine(scratch, "corrected")
            }, convert with { OutputFormat = "original", ForceFormat = false }, null, default);
            var transferred = (await engine.RunAsync(renamePlan, true, null, default)).Rows.Single();
            Check(transferred.Destination?.EndsWith(kind == "heif" ? ".heif" : ".avif", StringComparison.Ordinal) == true &&
                File.ReadAllBytes(transferred.Destination).SequenceEqual(File.ReadAllBytes(path)),
                "Extension correction must use the identified container and transfer its bytes intact.");
        }

        string[] protectedFiles = [Path.Combine(fixtures, "animation.avif"), Path.Combine(fixtures, "multiple.heic")];
        var transfer = new BatchSettings { Sources = protectedFiles, OutputFolder = Path.Combine(scratch, "protected"), PreventSleep = false };
        var unchanged = await engine.ScanAsync(transfer, convert with { ForceFormat = false }, null, default);
        Check(unchanged.Rows.All(row => row.Action == "Transfer"), "Review must preserve sequences and grouped images.");
        var copies = await engine.RunAsync(unchanged, true, null, default);
        Check(copies.Rows.Count == protectedFiles.Length && copies.Rows.All(row =>
            row.Destination is not null && File.ReadAllBytes(row.Destination).SequenceEqual(File.ReadAllBytes(row.Path))),
            "Protected images must be copied byte for byte.");
        var mandatory = await engine.ScanAsync(transfer with { Mode = "move", PermanentDelete = true },
            convert with { RequireLimits = true, Resolution = "resize", WidthLimit = 36 }, null, default);
        Check(mandatory.Rows.All(row => row.Action == "Skip") && protectedFiles.All(File.Exists),
            "An incompatible mandatory limit must skip the protected source.");
        Console.WriteLine("HEIF and AVIF Sources, Review, Compare, publication and original protection passed.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
