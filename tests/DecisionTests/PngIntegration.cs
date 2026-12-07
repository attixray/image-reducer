using System.Buffers.Binary;
using ImageReducer.Batch;
using ImageReducer.Batch.Files;

internal static class PngIntegration
{
    private static readonly byte[] Pixels = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAAAwCAIAAAAuKetIAAAAZ0lEQVR4nNXOMREAIBDAsFI/7HjDPCJ+4BoFWXcfyiRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4iRO4vwdmHqX7QFAvIG0KgAAAABJRU5ErkJggg==");

    internal static async Task RunAsync(string root)
    {
        root = Directory.CreateDirectory(Path.Combine(root, "png-conversion")).FullName;
        var bin = Path.Combine(root, "old-destination");
        var recycle = new DestinationRecycler(_ => RecycleAvailability.Available, (target, _) =>
        {
            File.Move(target, bin);
            return Task.FromResult(new RecycleResult(true));
        });
        var engine = new BatchEngine(Path.Combine(root, "journal"), recycle);
        var input = await Fixture("mismatched.jpg");
        var copy = new BatchSettings { Sources = [input], OutputFolder = Path.Combine(root, "encoded"), PreventSleep = false };
        var encode = new ProcessingProfile { Resolution = "keep", ForceFormat = true, JxlEffort = 3, AllowLossyPngJxl = true };
        var plan = await engine.ScanAsync(copy, encode, null, default);
        Check(plan.Rows.Single() is { Kind: "png", Action: "Process", Width: 64, Height: 48 } &&
            plan.RiskGroups.Any(group => group.Title == "Possible lossy full-resolution PNG"), "Review must inspect and disclose PNG by signature.");
        using (var sample = await engine.SampleAsync(plan, [input], null, default))
            Check(sample.Items.Single().OutputImage?.Format == "jxl", "PNG Compare did not render JPEG XL.");
        var converted = (await engine.RunAsync(plan, true, null, default)).Rows.Single();
        Check(converted.Outcome == "Published" && converted.Destination?.EndsWith(".jxl") == true, "PNG conversion: " + converted.Reason);

        var unchanged = encode with { OutputFormat = "original", ForceFormat = false };
        var originalCopy = copy with { OutputFolder = Path.Combine(root, "copy-original") };
        var original = (await Run(originalCopy)).Rows.Single();
        Check(original.Destination?.EndsWith(".jpg") == true && File.ReadAllBytes(original.Destination).SequenceEqual(Pixels),
            "Extension correction must be off by default.");
        var correctedCopy = originalCopy with { FixMismatchedExtensions = true, OutputFolder = Path.Combine(root, "copy-corrected") };
        var corrected = (await Run(correctedCopy)).Rows.Single();
        Check(corrected.Destination?.EndsWith(".png") == true && File.ReadAllBytes(corrected.Destination).SequenceEqual(Pixels) && File.Exists(input),
            "Copy must correct the destination name and keep the original file.");

        var related = await Fixture("group.dat");
        await File.WriteAllTextAsync(related + ".xmp", "<xmpmeta/>");
        var group = await engine.ScanAsync(correctedCopy with { Sources = [related] }, unchanged, null, default);
        Check(group.Rows.Count == 2 && group.Rows.All(row => row.CorrectedOutput is null), "Companion groups must keep their paired names.");

        if (OperatingSystem.IsWindows())
        {
            var move = correctedCopy with { Sources = [input], Mode = "move", PermanentDelete = true, OutputFolder = Path.Combine(root,"move-corrected") };
            var moved = (await Run(move)).Rows.Single();
            Check(moved.Destination?.EndsWith(".png") == true && moved.SourceDisposed && !File.Exists(input) &&
                File.ReadAllBytes(moved.Destination).SequenceEqual(Pixels), "Move must remove the source after transferring to the corrected name.");

            var rename = await Fixture("rename.jpeg");
            var inPlace = new BatchSettings { Sources = [rename], Mode = "inplace", FixMismatchedExtensions = true, PreventSleep = false };
            var before = await FileSnapshot.CaptureAsync(rename, default);
            var renamePlan = await engine.ScanAsync(inPlace, unchanged, null, default);
            var row = renamePlan.Rows.Single();
            Check(row is { Action: "Rename", CorrectedOutput: "rename.png" }, "Review must show the exact in-place rename.");
            var renamedReport = await engine.RunAsync(renamePlan, true, null, default);
            var renamed = renamedReport.Rows.Single();
            Check(renamed is { Outcome: "Published", SourceRenamed: true, Destination: not null } && !File.Exists(rename),
                "In-place extension correction did not rename: " + renamed.Reason);
            var after = await FileSnapshot.CaptureAsync(renamed.Destination!, default);
            Check(before.Identity is not null && before.Identity == after.Identity && before.SameContent(after) &&
                before.Times.ModifiedUtc == after.Times.ModifiedUtc && renamedReport.Volumes.Single().WrittenBytes == 0,
                "In-place extension correction must preserve the identity, content and timestamp without writing a copy.");

            var collision = await Fixture("collision.webp");
            var target = Path.ChangeExtension(collision, ".png");
            var collisionSettings = inPlace with { Sources = [collision] };
            await File.WriteAllTextAsync(target, "previous destination");
            var skip = await engine.RunAsync(await engine.ScanAsync(collisionSettings, unchanged, null, default), true, null, default, null,
                (conflict, _) => Task.FromResult(DestinationCollisionChoice.SkipThis));
            Check(skip.Rows.Single().Outcome == "Skipped" && File.Exists(collision) && File.ReadAllText(target) == "previous destination",
                "Skipping a corrected name collision changed an existing file.");
            var overwrite = await engine.RunAsync(await engine.ScanAsync(collisionSettings, unchanged, null, default), true, null, default, null,
                (conflict, _) => Task.FromResult(conflict.CanOverwrite ? DestinationCollisionChoice.OverwriteThis : DestinationCollisionChoice.SkipThis));
            Check(overwrite.Rows.Single().SourceRenamed && !File.Exists(collision) && File.ReadAllBytes(target).SequenceEqual(Pixels) &&
                File.ReadAllText(bin) == "previous destination", "The corrected name must use verified overwrite and retain the old destination in recycling.");

            var late = await Fixture("late.jpg");
            var latePlan = await engine.ScanAsync(inPlace with { Sources = [late] }, unchanged, null, default);
            await File.WriteAllTextAsync(late + ".xmp", "<xmpmeta/>");
            var rejected = (await engine.RunAsync(latePlan, true, null, default)).Rows.Single();
            Check(rejected.Outcome == "Failed" && File.Exists(late) && !File.Exists(Path.ChangeExtension(late, ".png")),
                "A late companion must stop an approved rename.");
        }
        await VerifyDensityAsync(root, engine, encode);
        Console.WriteLine("PNG conversion, DPI preservation, Review, extension correction, collision decisions and companion protection passed.");

        async Task<string> Fixture(string name)
        {
            var path = Path.Combine(root, name);
            await File.WriteAllBytesAsync(path, Pixels);
            return path;
        }

        async Task<BatchReport> Run(BatchSettings settings) =>
            await engine.RunAsync(await engine.ScanAsync(settings, unchanged, null, default), true, null, default);
    }

    private static async Task VerifyDensityAsync(string root, BatchEngine engine, ProcessingProfile profile)
    {
        const string density = "000000097048597300000ec300002e2301a15c1d68"; // 3779 × 11811 pixels/metre
        const string rotatedArtist = "000000326558496649492a000800000002001201030001000000060000003b0102000c00000026000000000000004450492066697874757265007fe1e437";
        const string conflictingExif = "000000426558496649492a000800000003001a01050001000000320000001b010500010000003a00000028010300010000000200000000000000480000000100000048000000010000005b8e9f63";
        var rotated = await WritePng("density.png", density + rotatedArtist);
        var settings = new BatchSettings { Mode = "inplace", Sources = [rotated], PreventSleep = false };
        var plan = await engine.ScanAsync(settings, profile, null, default);
        using (var sample = await engine.SampleAsync(plan, [rotated], null, default))
            Check(sample.Items.Single() is { OutputIsLossless: true, OutputImage: { Width: 48, Height: 64 } },
                "PNG density and an existing EXIF directory must survive strict in-place conversion.");

        if (OperatingSystem.IsWindows())
        {
            var converted = (await engine.RunAsync(plan, true, null, default)).Rows.Single();
            Check(converted is { Outcome: "Published", SourceDisposed: true, Destination: not null } && !File.Exists(rotated),
                "A verified DPI-preserving replacement must publish in place: " + converted.Reason);
            CheckDensityExif(File.ReadAllBytes(converted.Destination!));
        }

        var conflict = await WritePng("conflicting-density.png", density + conflictingExif);
        var conflictPlan = await engine.ScanForSampleAsync(settings with { Sources = [conflict] }, profile, null, default);
        using (var sample = await engine.SampleAsync(conflictPlan, [conflict], null, default))
            Check(sample.Items.Single() is { OutputBytes: 0 } rejected &&
                rejected.Decision.Contains("PNG pixel density could not be preserved", StringComparison.Ordinal),
                "Strict conversion must report conflicting resolution values and reject replacement.");

        async Task<string> WritePng(string name, string chunks)
        {
            var path = Path.Combine(root, name);
            await File.WriteAllBytesAsync(path, [.. Pixels[..33], .. Convert.FromHexString(chunks), .. Pixels[33..]]);
            return path;
        }
    }

    private static void CheckDensityExif(byte[] jxl)
    {
        byte[]? exif = null;
        for (int offset = 0; offset + 8 <= jxl.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(jxl.AsSpan(offset));
            if (length < 8 || length > jxl.Length - offset) break;
            if (jxl.AsSpan(offset + 4, 4).SequenceEqual("Exif"u8))
            {
                int tiffOffset = BinaryPrimitives.ReadInt32BigEndian(jxl.AsSpan(offset + 8));
                exif = jxl.AsSpan(offset + 12 + tiffOffset, length - 12 - tiffOffset).ToArray();
                break;
            }
            offset += length;
        }
        Check(exif is not null && exif.AsSpan(0, 4).SequenceEqual("II*\0"u8), "JPEG XL must contain the EXIF TIFF payload.");
        int ifd = Long(4);
        var entries = Enumerable.Range(0, Short(ifd)).Select(index => ifd + 2 + index * 12)
            .ToDictionary(Short, entry => entry);
        Check(Short(entries[0x0112] + 8) == 1 && Short(entries[0x0128] + 8) == 3, "Expected normalized orientation and pixels per centimetre.");
        var artist = entries[0x013b];
        Check(exif!.AsSpan(Long(artist + 8), Long(artist + 4)).SequenceEqual("DPI fixture\0"u8), "The existing EXIF artist field was lost.");
        Check(Rational(0x011a) == (11811, 100) && Rational(0x011b) == (3779, 100), "EXIF pixel densities must be exact and follow the rotated axes.");

        ushort Short(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(exif.AsSpan(offset));
        int Long(int offset) => BinaryPrimitives.ReadInt32LittleEndian(exif.AsSpan(offset));
        (int Numerator, int Denominator) Rational(ushort tag)
        {
            var entry = entries[tag];
            Check(Short(entry + 2) == 5 && Long(entry + 4) == 1, "EXIF density must be stored as one rational.");
            var offset = Long(entry + 8);
            return (Long(offset), Long(offset + 4));
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
