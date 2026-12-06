using ImageReducer.Batch.Files;
using System.Text.Json;

var checks = 0;
var run = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ImageReducer.FileSafety-{Guid.NewGuid():N}")).FullName;
try
{
    await InventoryAndCopyAsync();
    await CollisionsAndChangesAsync();
    await GroupMoveAsync();
    await RecheckCompanionsAsync();
    await InPlaceAsync();
    await NamedStreamsAsync();
    await WindowsLockAndRecycleAsync();
    await StartupRecoveryAsync();
    await DestinationRecoveryAsync(permanent: false);
    await DestinationRecoveryAsync(permanent: true);
    await LongPathAsync();
    Console.WriteLine($"Verified {checks} filesystem and publication checks.");
}
finally { Directory.Delete(run, recursive: true); }

async Task InventoryAndCopyAsync()
{
    var source = NewFolder("inventory");
    var photos = Directory.CreateDirectory(Path.Combine(source, "photos")).FullName;
    var output = Directory.CreateDirectory(Path.Combine(source, "output")).FullName;
    const string picture = "ő-scan.dat";
    var jpg = Path.Combine(photos, picture);
    await File.WriteAllBytesAsync(jpg, [0xFF, 0xD8, 0xFF, 0xEF]);
    await File.WriteAllBytesAsync(Path.Combine(photos, "other.dat"), [137, 80, 78, 71, 13, 10, 26, 10]);
    await File.WriteAllBytesAsync(Path.Combine(photos, "possible.dng"), [7, 1, 2]);
    await File.WriteAllTextAsync(Path.Combine(photos, "unclaimed.xmp"), "<xmpmeta/>");
    await File.WriteAllTextAsync(Path.Combine(output, "ignored.txt"), "outside input");
    var stamp = new DateTime(2021, 3, 15, 12, 53, 0, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(jpg, stamp);
    Directory.SetLastWriteTimeUtc(photos, stamp);

    SourceListing listed;
    if (OperatingSystem.IsWindows())
    {
        using var locked = new FileStream(jpg, FileMode.Open, FileAccess.Read, FileShare.None);
        listed = await FileInventory.ListAsync([source, photos, jpg], output, recursive: true, default);
    }
    else listed = await FileInventory.ListAsync([source, photos, jpg], output, recursive: true, default);
    Expect(listed.Issues.Count == 0 && listed.Files.Count == 4,
        "listing excludes the output, deduplicates nested selections and can list a file that cannot be opened");
    var listedJpeg = listed.Files.Single(file => file.Path == jpg);
    Expect(listedJpeg.Bytes == 4 && listedJpeg.RelativePath == Path.Combine("photos", picture) && !listedJpeg.HasPreviewExtension,
        "listing obtains size and relative path without guessing a disguised image's type");
    Expect(await FileInventory.IsPreviewableAsync(jpg, default) &&
        await FileInventory.IsPreviewableAsync(Path.Combine(photos, "other.dat"), default), "checks focused file signatures on demand");
    var flat = await FileInventory.ListAsync([source], output, recursive: false, default);
    Expect(flat.Files.Count == 0, "listing respects the subfolder setting");
    var selected = await FileInventory.ListAsync([source, jpg], output, recursive: false, default);
    Expect(selected.Files.Count == 1 && selected.Files[0].RelativePath == Path.Combine("photos", picture),
        "listing includes an explicit file under an unexpanded subfolder");

    var inventory = await ScanAsync([source], output);
    Expect(inventory.Issues.Count == 0, Describe(inventory));
    Expect(inventory.Items.Count == 4, Describe(inventory));
    Expect(inventory.Items.Any(x => x.Kind == ImageKind.Png && x.FilePath.EndsWith("other.dat")), "recognizes disguised PNG");
    Expect(inventory.Items.Any(x => x.Kind == ImageKind.Uncertain && x.FilePath.EndsWith("possible.dng")), "protects unidentified named RAW");
    Expect(inventory.Items.Single(x => x.Kind == ImageKind.Companion).CompanionStatus == CompanionStatus.Unmatched, "protects unmatched companion");

    var item = inventory.Items.Single(x => x.FilePath == jpg);
    Expect(item.RelativePath == Path.Combine("photos", picture) && item.Kind == ImageKind.Jpeg, "detect JPEG by signature and preserve relative structure");
    Expect(!Directory.Exists(Path.Combine(output, "photos")), "review does not create folders");
    var externalStamp = stamp.AddMonths(1);
    await File.WriteAllTextAsync(Path.Combine(photos, "new-sibling.txt"), "an external change after review");
    Directory.SetLastWriteTimeUtc(photos, externalStamp);
    await using var publisher = Publisher(inventory);
    var result = await publisher.PublishAsync(new(item, null, PublicationMode.CopyOriginal, item.RelativePath));
    Expect(result.Status == PublicationStatus.Published, result.Reason);
    Expect(File.ReadAllBytes(jpg).SequenceEqual(File.ReadAllBytes(result.DestinationPath!)), "unchanged output verifies byte for byte");
    Expect(File.GetLastWriteTimeUtc(result.DestinationPath!) == stamp, "file timestamps restored");
    var final = await publisher.FinalizeAsync(prune: true, preserveFolderTimes: true);
    Expect(final.RemovedDirectories == 0, "copy never prunes source folders");
    Expect(Directory.GetLastWriteTimeUtc(Path.GetDirectoryName(result.DestinationPath!)!) == stamp, "new output subfolder receives source folder timestamps");
    Expect(Directory.GetLastWriteTimeUtc(photos) == externalStamp, "copy preserves the current source folder modified time");

    var jpegAlias = Path.Combine(photos, "alias.JFIF");
    var animatedPng = Path.Combine(photos, "animation.APNG");
    await File.WriteAllBytesAsync(jpegAlias, [0]);
    await File.WriteAllBytesAsync(animatedPng, [0]);
    var formats = await FileInventory.ListAsync([jpegAlias, animatedPng, jpg], null, recursive: false, default);
    Expect(formats.Files.Single(x => x.Path == jpegAlias).ExtensionKind == ImageKind.Jpeg &&
        formats.Files.Single(x => x.Path == animatedPng).ExtensionKind == ImageKind.Png &&
        formats.Files.Single(x => x.Path == jpg).ExtensionKind is null,
        "fast source listing classifies aliases case-insensitively by extension while leaving disguised images to content inspection");
}

async Task CollisionsAndChangesAsync()
{
    var source = NewFolder("collisions");
    var first = Path.Combine(source, "photo.jpg");
    var second = Path.Combine(source, "photo.webp");
    var third = Path.Combine(source, "other.jpg");
    var large = Path.Combine(source, "long-data.jpg");
    var output = NewFolder("collision-output");
    await File.WriteAllBytesAsync(first, [0xFF, 0xD8, 0xFF, 0xEF]);
    await File.WriteAllBytesAsync(second, "RIFF\u0000\u0000\u0000\u0000WEBP"u8.ToArray());
    await File.WriteAllBytesAsync(third, [0xFF, 0xD8, 0xFF, 0xEE]);
    var edited = new byte[64 * 1024];
    new byte[] { 0xFF, 0xD8, 0xFF, 0xEE }.CopyTo(edited, 0);
    await File.WriteAllBytesAsync(large, edited);
    await File.WriteAllTextAsync(Path.Combine(output, "other.jxl"), "foreign file");
    var inventory = await ScanAsync([source], output);
    var known = FileInventory.ReserveDestinations(inventory, [new(first, "photo.jxl", false), new(second, "photo.jxl", false), new(third, "other.jxl", false)]);
    Expect(known.Select(x => x.RelativePath).SequenceEqual(new[] { "photo.jpg.jxl", "photo.webp.jxl", "other.jxl" }),
        "disambiguates two input claims and keeps the planned name of an existing destination");
    var items = inventory.Items.ToDictionary(x => x.FilePath);
    var access = File.GetLastAccessTimeUtc(first).AddHours(-12);
    File.SetLastAccessTimeUtc(first, access);
    var atimeChanged = await FileSnapshot.CaptureAsync(first);
    Expect(items[first].Snapshot!.Matches(atimeChanged), "last access is informational");
    var largeStamp = File.GetLastWriteTimeUtc(large);
    edited[edited.Length / 2] = 5;
    await File.WriteAllBytesAsync(large, edited);
    File.SetLastWriteTimeUtc(large, largeStamp);
    Expect(!items[large].Snapshot!.Matches(await FileSnapshot.CaptureAsync(large)), "a copy scan detects changed samples despite a preserved write time");
    File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddDays(-4));

    await using var publisher = Publisher(inventory);
    var changedResult = await publisher.PublishAsync(new(items[second], null, PublicationMode.MoveOriginal, items[second].RelativePath, SourceDisposition.DeletePermanently));
    Expect(changedResult.Status == PublicationStatus.Failed && File.Exists(second), changedResult.Reason);
    await File.WriteAllTextAsync(Path.Combine(output, items[first].RelativePath), "another run wins");
    var conflict = await publisher.PublishAsync(new(items[first], null, PublicationMode.MoveOriginal, items[first].RelativePath, SourceDisposition.DeletePermanently));
    Expect(conflict.Status == PublicationStatus.Failed && File.Exists(first) && await File.ReadAllTextAsync(Path.Combine(output, "photo.jpg")) == "another run wins", conflict.Reason);
    var unsafeTarget = await publisher.PublishAsync(new(items[third], null, PublicationMode.CopyOriginal, "../escape"));
    Expect(unsafeTarget.Status == PublicationStatus.Failed && File.Exists(third), unsafeTarget.Reason);
    var staleCopy = await publisher.PublishAsync(new(items[large], null, PublicationMode.CopyOriginal, items[large].RelativePath));
    Expect(staleCopy.Status == PublicationStatus.Failed && !File.Exists(Path.Combine(output, items[large].RelativePath)), staleCopy.Reason);
}

async Task GroupMoveAsync()
{
    var source = NewFolder("group");
    var child = Directory.CreateDirectory(Path.Combine(source, "trip")).FullName;
    var untouched = Directory.CreateDirectory(Path.Combine(source, "untouched-empty")).FullName;
    var output = NewFolder("group-output");
    var photo = Path.Combine(child, "IMG_001.jpg");
    var xmp = photo + ".xmp";
    await File.WriteAllBytesAsync(photo, [0xFF, 0xD8, 0xFF, 0xEF]);
    await File.WriteAllTextAsync(xmp, "editing instructions");
    var explicitScan = await ScanAsync([photo], output);
    Expect(explicitScan.Items.Single(x => x.FilePath == xmp) is { IsSelected: false, CompanionStatus: CompanionStatus.Confirmed }, "shows discovered sibling before approval");
    var inventory = await ScanAsync([source], output);
    var group = inventory.Items.Where(x => x.GroupId != null).ToArray();
    Expect(group.Length == 2 && group.Select(x => x.GroupId).Distinct().Count() == 1, "groups double-extension companion");
    var requests = group.Select(x => new PublicationRequest(x, null, PublicationMode.MoveOriginal, x.RelativePath, SourceDisposition.DeletePermanently)).ToArray();
    await using var publisher = Publisher(inventory);
    var partial = await publisher.PublishAsync(requests[0]);
    Expect(partial.Status == PublicationStatus.Failed && File.Exists(photo) && File.Exists(xmp), partial.Reason);
    if (!OperatingSystem.IsWindows()) return;
    var all = await publisher.PublishGroupAsync(requests);
    Expect(all.All(x => x.Status == PublicationStatus.Published), string.Join("; ", all.Select(x => x.Reason)));
    Expect(all.All(x => File.Exists(x.DestinationPath)) && !File.Exists(photo) && !File.Exists(xmp), "group publishes both before removing both sources");
    var final = await publisher.FinalizeAsync(prune: true, preserveFolderTimes: true);
    Expect(final.RemovedDirectories == 1 && Directory.Exists(source) && Directory.Exists(untouched), "only prunes newly emptied source subfolder");
}

async Task RecheckCompanionsAsync()
{
    var source = NewFolder("new-companion");
    var output = NewFolder("new-companion-output");
    var photo = Path.Combine(source, "late.jpg");
    await File.WriteAllBytesAsync(photo, [0xFF, 0xD8, 0xFF, 0xEF]);
    var inventory = await ScanAsync([source], output);
    var item = inventory.Items.Single();
    var sidecar = photo + ".XMP";
    await File.WriteAllTextAsync(sidecar, "association created after review");
    await using var publisher = Publisher(inventory);
    var result = await publisher.PublishAsync(new(item, null, PublicationMode.MoveOriginal, item.RelativePath,
        SourceDisposition.DeletePermanently));
    Expect(result.Status == PublicationStatus.Failed && result.Reason.Contains("companion", StringComparison.OrdinalIgnoreCase)
        && File.Exists(photo) && File.Exists(sidecar) && !File.Exists(Path.Combine(output, item.RelativePath)),
        "newly appeared companion invalidates an approved move. " + result.Reason);

    File.Move(sidecar, Path.ChangeExtension(photo, ".xmp"));
    var confirmed = await ScanAsync([source], output);
    Expect(confirmed.Items.All(x => x.CompanionStatus == CompanionStatus.Confirmed), "single stem companion is confirmed");
    var competing = Path.ChangeExtension(photo, ".webp");
    await File.WriteAllBytesAsync(competing, "RIFF\u0000\u0000\u0000\u0000WEBP"u8.ToArray());
    await using var groupPublisher = Publisher(confirmed);
    var outcomes = await groupPublisher.PublishGroupAsync(confirmed.Items.Select(x => new PublicationRequest(x, null,
        PublicationMode.MoveOriginal, x.RelativePath, SourceDisposition.DeletePermanently)).ToArray());
    Expect(outcomes.All(x => x.Status == PublicationStatus.Failed && x.Reason.Contains("companion", StringComparison.OrdinalIgnoreCase))
        && confirmed.Items.All(x => File.Exists(x.FilePath)) && !Directory.EnumerateFileSystemEntries(output).Any(),
        "a competing image changes the reviewed companion association");
}

async Task NamedStreamsAsync()
{
    if (!OperatingSystem.IsWindows() || new DriveInfo(Path.GetPathRoot(run)!).DriveFormat != "NTFS") return;
    var source = NewFolder("streams");
    var output = NewFolder("streams-output");
    var photo = Path.Combine(source, "photo.jpg");
    const string catalog = ":catalog:$DATA";
    const string zone = ":Zone.Identifier:$DATA";
    byte[] original = [0xFF, 0xD8, 0xFF, 0xEF];
    byte[] replacement = [0xFF, 0xD8, 0xFF, 0xED, 0x22];
    var candidate = Path.Combine(run, "streams-encoded");
    await File.WriteAllBytesAsync(candidate, replacement);
    var verifiedCandidate = await FileSnapshot.CaptureAsync(candidate);

    foreach (var mode in new[] { PublicationMode.CopyOriginal, PublicationMode.MoveOriginal, PublicationMode.EncodedMove, PublicationMode.InPlace })
    {
        await File.WriteAllBytesAsync(photo, original);
        await File.WriteAllTextAsync(photo + catalog, "custom catalog data");
        await File.WriteAllTextAsync(photo + zone, "[ZoneTransfer]\r\nZoneId=3\r\n");
        var inventory = await FileInventory.ScanAsync([photo], mode == PublicationMode.InPlace ? null : output,
            true, null, default, fullSourceVerification: true);
        var disposition = mode == PublicationMode.CopyOriginal ? SourceDisposition.Keep : SourceDisposition.DeletePermanently;
        bool encoded = mode is PublicationMode.EncodedMove or PublicationMode.InPlace;
        await using var publisher = Publisher(inventory);
        var result = await publisher.PublishAsync(new(inventory.Items.Single(), encoded ? candidate : null, mode, "photo.jpg",
            disposition, encoded ? verifiedCandidate : null));
        Expect(result.Status == PublicationStatus.Published && result.DestinationPath is not null &&
            File.ReadAllBytes(result.DestinationPath).SequenceEqual(encoded ? replacement : original) &&
            !HasStream(result.DestinationPath, catalog) && !HasStream(result.DestinationPath, zone),
            $"{mode} publishes the primary contents without named data streams. {result.Reason}");
        if (mode == PublicationMode.CopyOriginal)
            Expect(HasStream(photo, catalog) && HasStream(photo, zone), "Copy leaves the original streams at the source");
        if (mode is PublicationMode.MoveOriginal or PublicationMode.EncodedMove)
            Expect(!File.Exists(photo), $"{mode} removes the original after successful publication");
        File.Delete(result.DestinationPath!);
    }

    static bool HasStream(string path, string name)
    {
        try
        {
            using var stream = File.OpenRead(path + name);
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }
}

async Task InPlaceAsync()
{
    if (!OperatingSystem.IsWindows()) return;
    var candidate = Path.Combine(run, "candidate-file");
    await File.WriteAllBytesAsync(candidate, [0xFF, 0xD8, 0xFF, 0xED, 0x00, 0x10]);
    var snapshot = await FileSnapshot.CaptureAsync(candidate);
    foreach (var disposition in new[] { SourceDisposition.DeletePermanently, SourceDisposition.SystemDefault })
    {
        var source = NewFolder($"in-place-{disposition}");
        var jpg = Path.Combine(source, "image.jpg");
        await File.WriteAllBytesAsync(jpg, [0xFF, 0xD8, 0xFF, 0xEF]);
        var inventory = await ScanAsync([source], null);
        var item = inventory.Items.Single();
        await using var publisher = Publisher(inventory);
        var missingVerification = await publisher.PublishAsync(new(item, candidate, PublicationMode.InPlace, item.RelativePath, disposition));
        Expect(missingVerification.Status == PublicationStatus.Failed && File.Exists(jpg), missingVerification.Reason);
        var result = await publisher.PublishAsync(new(item, candidate, PublicationMode.InPlace, item.RelativePath, disposition, snapshot));
        Expect(result.Status == PublicationStatus.Published && result.DestinationPath == jpg, result.Reason);
        Expect(File.ReadAllBytes(jpg).SequenceEqual(File.ReadAllBytes(candidate)) && Directory.EnumerateFiles(source).Count() == 1,
            $"{disposition} same-path replacement keeps only the verified replacement after the journal completes");
    }
}

async Task LongPathAsync()
{
    var source = NewFolder("long-in");
    var output = NewFolder("long-out");
    var path = source;
    for (var i = 0; i < 4; i++) path = Path.Combine(path, $"mappa-{i}-" + new string('ő', 50));
    Directory.CreateDirectory(path);
    var file = Path.Combine(path, "hosszú-kép.jpg");
    await File.WriteAllBytesAsync(file, [0xFF, 0xD8, 0xFF, 0xEF]);
    Expect(file.Length > 260, "test fixture exercises long UTF-16 path");
    var inventory = await ScanAsync([source], output);
    Expect(inventory.Items.Count == 1, Describe(inventory));
    var item = inventory.Items[0];
    var journal = Path.Combine(run, "journal", "completed.jsonl");
    await using (var publisher = new SafeFilePublisher(inventory, journal))
    {
        var result = await publisher.PublishAsync(new(item, null, PublicationMode.CopyOriginal, item.RelativePath));
        Expect(result.Status == PublicationStatus.Published && File.Exists(result.DestinationPath), result.Reason);
        await publisher.FinalizeAsync(prune: false, preserveFolderTimes: true);
    }
    Expect(!File.Exists(journal), "finalization retires a reconciled journal");
    var recovery = await SafeFilePublisher.RecoverAsync(Path.Combine(run, "journal"));
    Expect(recovery.Count == 0, string.Join("; ", recovery.Select(x => x.Reason)));
}

async Task WindowsLockAndRecycleAsync()
{
    if (!OperatingSystem.IsWindows()) return;
    var source = NewFolder("windows-lock");
    var output = NewFolder("windows-output");
    var img = Path.Combine(source, "lock-test.jpg");
    var sidecar = img + ".xmp";
    await File.WriteAllBytesAsync(img, [0xFF, 0xD8, 0xFF, 0xEF]);
    await File.WriteAllTextAsync(sidecar, "sample companion");
    var inventory = await ScanAsync([source], output);
    var members = inventory.Items.OrderBy(x => x.Kind == ImageKind.Companion).ToArray();
    await using (var publisher = Publisher(inventory))
    {
        using var file = new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var results = await publisher.PublishGroupAsync(members.Select(x => new PublicationRequest(x, null, PublicationMode.MoveOriginal,
            x.RelativePath, SourceDisposition.DeletePermanently)).ToArray());
        Expect(results.All(x => x.Status == PublicationStatus.PublishedSourceRetained) && File.Exists(img) && File.Exists(sidecar),
            "locked group member restores earlier removed original and retains both verified outputs. " + string.Join("; ", results.Select(x => x.Reason)));
    }

    if (!args.Contains("--exercise-recycle-bin", StringComparer.Ordinal)) return;
    var recycleBase = Environment.GetEnvironmentVariable("IMAGE_REDUCER_TEST_RECYCLE_DIRECTORY");
    var recycleRoot = string.IsNullOrEmpty(recycleBase) ? NewFolder("recycle")
        : Directory.CreateDirectory(Path.Combine(Path.GetFullPath(recycleBase), $"ImageReducer.FileSafety-{Guid.NewGuid():N}")).FullName;
    var disposable = Path.Combine(recycleRoot, $"ImageReducer-Test-{Guid.NewGuid():N}.txt");
    try
    {
        await File.WriteAllTextAsync(disposable, "Disposable Recycle Bin verification fixture.");
        var recycle = await ScanAsync([recycleRoot], null);
        var item = recycle.Items.Single();
        var recycleJournal = Path.Combine(run, "journal", $"{Guid.NewGuid():N}.jsonl");
        await using var recycler = new SafeFilePublisher(recycle, recycleJournal);
        var result = await recycler.PublishAsync(new(item, null, PublicationMode.RecycleOnly, item.RelativePath, SourceDisposition.Recycle));
        Expect(result.Status == PublicationStatus.Recycled && !File.Exists(disposable) && result.RecycledBytes == item.Snapshot!.Bytes
            || result.Status == PublicationStatus.Failed && File.Exists(disposable) && await File.ReadAllTextAsync(disposable) == "Disposable Recycle Bin verification fixture.", result.Reason);
        Console.WriteLine($"Windows Shell recycle fixture: {result.Status}. {result.Reason}");
        var records = await File.ReadAllLinesAsync(recycleJournal);
        var hasVerifiedHardLink = false;
        foreach (var json in records)
        {
            using var record = JsonDocument.Parse(json);
            var member = record.RootElement.GetProperty("Members")[0];
            if (member.GetProperty("Recovery") is not { ValueKind: JsonValueKind.Object } backup) continue;
            var originalId = member.GetProperty("Source").GetProperty("Identity");
            var backupId = backup.GetProperty("Identity");
            hasVerifiedHardLink |= originalId.ValueKind == JsonValueKind.Object && originalId.GetRawText() == backupId.GetRawText();
        }
        if (new DriveInfo(Path.GetPathRoot(disposable)!).DriveFormat == "NTFS") Expect(hasVerifiedHardLink, "local NTFS recovery uses a verified same-file hard link");
        else Expect(!hasVerifiedHardLink, "the non-NTFS volume uses the verified recovery copy fallback");
    }
    finally
    {
        if (File.Exists(disposable)) File.Delete(disposable);
        Directory.Delete(recycleRoot, recursive: false);
    }
}

async Task StartupRecoveryAsync()
{
    var source = NewFolder("interrupted");
    var journal = NewFolder("interrupted-journal");
    var id = Guid.NewGuid();
    var original = Path.Combine(source, "original.jpg");
    var backup = Path.Combine(source, $".image-reducer-{id:N}-0.original");
    await File.WriteAllTextAsync(original, "recover these bytes");
    var expected = LegacySnapshot(await FileSnapshot.CaptureAsync(original));
    File.Move(original, backup);
    var recovery = LegacySnapshot(await FileSnapshot.CaptureAsync(backup));
    var journalRecord = new
    {
        Id = id,
        Phase = 3,
        Members = new[] { new { SourcePath = original, Source = expected, RecoveryPath = backup, Recovery = recovery, MayRemoveSource = true } },
        FolderTimes = Array.Empty<object>()
    };
    await File.WriteAllTextAsync(Path.Combine(journal, "interrupted.jsonl"), JsonSerializer.Serialize(journalRecord) + "\n");
    var issues = await SafeFilePublisher.RecoverAsync(journal);
    Expect(issues.Count == 0 && File.Exists(original) && !File.Exists(backup) && await File.ReadAllTextAsync(original) == "recover these bytes",
        "startup reconciles a pending commit by restoring the verified original. " + string.Join("; ", issues.Select(x => x.Reason)));
    Expect(!File.Exists(Path.Combine(journal, "interrupted.jsonl")), "startup retires a reconciled journal");
    Expect((await SafeFilePublisher.RecoverAsync(journal)).Count == 0, "startup recovery is idempotent");

    static object LegacySnapshot(FileSnapshot snapshot)
    {
        var record = JsonSerializer.SerializeToNode(snapshot)!.AsObject();
        record["NamedStreams"] = JsonSerializer.SerializeToNode(new[]
        {
            new { Name = ":catalog:$DATA", Bytes = 7, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("catalog"u8)) }
        });
        return record;
    }
}

async Task DestinationRecoveryAsync(bool permanent)
{
    var folder = NewFolder(permanent ? "interrupted-permanent-replacement" : "interrupted-replacement");
    var journal = NewFolder(permanent ? "destination-permanent-journal" : "destination-journal");
    var id = Guid.NewGuid();
    var source = Path.Combine(folder, "source.jpg");
    var target = Path.Combine(folder, "output.jxl");
    var backup = Path.Combine(folder, $".image-reducer-{id:N}-0.destination");
    var stage = Path.Combine(folder, $".image-reducer-{id:N}-0.stage");
    await File.WriteAllTextAsync(source, "source");
    await File.WriteAllTextAsync(backup, "old destination");
    await File.WriteAllTextAsync(stage, "verified candidate");
    var previous = await FileSnapshot.CaptureAsync(backup);
    var journalRecord = new
    {
        Id = id,
        Phase = 1,
        Members = new[] { new {
            SourcePath = source, Source = await FileSnapshot.CaptureAsync(source), DestinationPath = target,
            StagePath = stage, Staged = await FileSnapshot.CaptureAsync(stage),
            ReplacedDestination = new { Previous = previous, BackupPath = backup, Backup = previous, Recycled = !permanent, Detached = false }
        } },
        FolderTimes = Array.Empty<object>()
    };
    await File.WriteAllTextAsync(Path.Combine(journal, "interrupted.jsonl"), JsonSerializer.Serialize(journalRecord) + "\n");
    await File.WriteAllTextAsync(target, "unrelated file won the name");
    var issues = await SafeFilePublisher.RecoverAsync(journal);
    Expect(issues.Single().Path == target && File.Exists(backup) && !File.Exists(stage) &&
        await File.ReadAllTextAsync(target) == "unrelated file won the name", "recovery protects a destination newly claimed by another file");
    File.Delete(target);
    issues = await SafeFilePublisher.RecoverAsync(journal);
    Expect(issues.Count == 0 && !File.Exists(backup) && await File.ReadAllTextAsync(target) == "old destination",
        "startup restores the verified old destination when its name becomes available");

    if (permanent)
    {
        File.Move(target, backup);
        await File.WriteAllTextAsync(stage, "verified candidate");
        var staged = await FileSnapshot.CaptureAsync(stage);
        File.Move(stage, target);
        var member = journalRecord.Members[0];
        var installed = journalRecord with
        {
            Phase = 2,
            Members = [member with { Staged = staged, ReplacedDestination = member.ReplacedDestination with { Detached = true } }]
        };
        await File.WriteAllTextAsync(Path.Combine(journal, "interrupted.jsonl"), JsonSerializer.Serialize(installed) + "\n");
        issues = await SafeFilePublisher.RecoverAsync(journal);
        Expect(issues.Count == 0 && !File.Exists(backup) && await File.ReadAllTextAsync(target) == "verified candidate",
            "startup keeps the verified installed replacement and removes its detached backup");
    }
}

Task<InventorySnapshot> ScanAsync(IReadOnlyList<string> sources, string? output) =>
    FileInventory.ScanAsync(sources, output, recursive: true, progress: null, CancellationToken.None);

string NewFolder(string name) => Directory.CreateDirectory(Path.Combine(run, name)).FullName;

SafeFilePublisher Publisher(InventorySnapshot inventory) => new(inventory, Path.Combine(run, "journal", $"{Guid.NewGuid():N}.jsonl"));

string Describe(InventorySnapshot inventory) => $"Scanned {inventory.Items.Count} items. " + string.Join("; ", inventory.Issues.Select(x => x.Reason));

void Expect(bool ok, string detail)
{
    if (!ok) throw new InvalidOperationException(detail);
    checks++;
}
