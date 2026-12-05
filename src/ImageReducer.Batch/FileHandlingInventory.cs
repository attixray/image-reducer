using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;

namespace ImageReducer.Batch.Files;

public static partial class FileInventory
{
    private static readonly Dictionary<string, ImageKind> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = ImageKind.Jpeg, [".jpeg"] = ImageKind.Jpeg, [".jpe"] = ImageKind.Jpeg, [".jfif"] = ImageKind.Jpeg,
        [".png"] = ImageKind.Png, [".apng"] = ImageKind.Png, [".jxl"] = ImageKind.Jxl, [".webp"] = ImageKind.WebP,
        [".heic"] = ImageKind.Heif, [".heif"] = ImageKind.Heif, [".hif"] = ImageKind.Heif, [".avif"] = ImageKind.Avif
    };

    public static IReadOnlyList<string> SupportedInputExtensions { get; } = Array.AsReadOnly(SupportedExtensions.Keys.ToArray());

    private const int HeaderBytes = 4096;
    private const int CompanionBytes = 256 * 1024;
    private static readonly HashSet<string> OtherImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tif", ".tiff", ".bmp", ".gif", ".psd", ".psb", ".ico", ".svg",
        ".cr2", ".cr3", ".crw", ".arw", ".srf", ".sr2", ".nef", ".nrw", ".raf", ".dng", ".orf", ".rw2", ".rwl", ".pef", ".dcr",
        ".kdc", ".erf", ".mrw", ".raw", ".srw", ".x3f", ".3fr", ".fff", ".iiq", ".mos", ".mef", ".gpr", ".j2k", ".jp2"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".asf", ".mpg", ".mpeg", ".mpe",
        ".ts", ".mts", ".m2ts", ".3gp", ".3g2", ".flv", ".ogv", ".vob", ".rm", ".rmvb", ".mxf"
    };
    private static readonly EnumerationOptions DirectoryOptions = new()
    {
        AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 64 * 1024
    };

    /// <summary>A single folder maps its children to the output root. Independent folders in a mixed selection receive their own top-level leaf names.</summary>
    /// <remarks>Request full source verification before a plan that may remove large files. Read-only copy plans use bounded fingerprints.</remarks>
    public static Task<InventorySnapshot> ScanAsync(IReadOnlyList<string> sources, string? outputRoot, bool recursive,
        IProgress<int>? progress, CancellationToken ct, IProgress<string>? folderProgress = null, bool fullSourceVerification = false) =>
        Task.Run(() => new Scan(sources, outputRoot, recursive, progress, folderProgress,
            fullSourceVerification ? Fingerprint.Full : Fingerprint.Sampled).RunAsync(ct), ct);

    internal static Task<InventorySnapshot> ScanForReviewAsync(IReadOnlyList<string> sources, string? outputRoot, bool recursive,
        IProgress<int>? progress, CancellationToken ct, IProgress<string>? folderProgress, Func<string, bool> mayRemoveSource, bool skipVideos,
        IReadOnlySet<string>? includedPaths, Func<string, bool>? excludePath) =>
        Task.Run(() => new Scan(sources, outputRoot, recursive, progress, folderProgress, Fingerprint.None,
            mayRemoveSource, skipVideos, includedPaths, excludePath).RunAsync(ct), ct);

    internal static Task ScanCheckedBatchesAsync(IReadOnlyList<string> sources, string? outputRoot, bool recursive,
        IProgress<int>? progress, IProgress<string>? folderProgress, Func<string, bool> mayRemoveSource, bool skipVideos,
        IReadOnlySet<string> includedPaths, Func<string, bool>? excludePath, Func<int, CancellationToken, Task> beforeInspection,
        Func<InventorySnapshot, Task> ready, CancellationToken ct) =>
        new Scan(sources, outputRoot, recursive, progress, folderProgress, Fingerprint.None, mayRemoveSource, skipVideos,
            includedPaths, excludePath).RunCheckedBatchesAsync(includedPaths, beforeInspection, ready, ct);

    /// <summary>Lists source names and lengths from filesystem metadata for display.</summary>
    public static Task<SourceListing> ListAsync(IReadOnlyList<string> sources, string? outputRoot, bool recursive,
        CancellationToken ct) => Task.Run(() => new Scan(sources, outputRoot, recursive, null, null, Fingerprint.None).List(ct), ct);

    public static Task<bool> IsPreviewableAsync(string path, CancellationToken ct) => Task.Run(async () =>
    {
        if (IsCompanionExtension(Path.GetExtension(path))) return false;
        try
        {
            using var guard = FilePaths.GuardParent(path);
            await using var file = FilePaths.OpenRead(path);
            var header = new byte[(int)Math.Min(file.Length, HeaderBytes)];
            await file.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            return IsConvertible(Classify(header));
        }
        catch (Exception ex) when (FilePaths.Recoverable(ex)) { return false; }
    }, ct);

    private enum Fingerprint { None, Sampled, Full }

    private sealed class Scan(IReadOnlyList<string> sources, string? outputRoot, bool recursive, IProgress<int>? progress,
        IProgress<string>? folderProgress, Fingerprint fingerprint, Func<string, bool>? mayRemoveSource = null, bool skipVideos = false,
        IReadOnlySet<string>? includedPaths = null, Func<string, bool>? excludePath = null)
    {
        private readonly string? output = string.IsNullOrWhiteSpace(outputRoot) ? null : FilePaths.Normalize(outputRoot);
        private readonly List<InventoryIssue> issues = [];
        private readonly List<DirectorySnapshot> directories = [];
        private readonly List<Entry> entries = [];
        private readonly Dictionary<string, StringComparer> comparers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> directoryKeys = new(StringComparer.Ordinal);
        private readonly HashSet<string> entryKeys = new(StringComparer.Ordinal);
        private readonly HashSet<FileIdentity> directoryIds = [];
        private int discovered;

        private (List<string> Folders, List<string> Files, Dictionary<string, string> Roots, bool IncludeRoot)
            SelectSources(CancellationToken ct)
        {
            var selectedFiles = new List<string>();
            var selectedFolders = new List<string>();
            var selectedPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var path = FilePaths.Normalize(source);
                    if (CodecTempFiles.IsStageName(Path.GetFileName(path.AsSpan()))) continue;
                    var attr = FilePaths.Attributes(path);
                    if ((attr is null || !attr.Value.HasFlag(FileAttributes.Directory)) && OutsideSelection(path)) continue;
                    if (attr is null || attr.Value.HasFlag(FileAttributes.ReparsePoint) || attr.Value.HasFlag(FileAttributes.Device))
                        throw new IOException("The selected path is missing or is a reparse point or device.");
                    if (Excluded(path)) throw new IOException("The selected path overlaps the output folder and was skipped.");
                    var folder = attr.Value.HasFlag(FileAttributes.Directory);
                    using var guard = folder ? FilePaths.GuardDirectory(path) : FilePaths.GuardParent(path);
                    var list = folder ? selectedFolders : selectedFiles;
                    if (selectedPaths.Add(Key(path))) list.Add(path);
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(source, ex.Message)); }
            }

            // Start with outer folders so explicitly selected descendants reuse the same relative mapping.
            selectedFolders.Sort((a, b) => a.Length.CompareTo(b.Length));
            var rootsByFolder = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var folder in selectedFolders) rootsByFolder.Add(Key(folder), FindSelectedRoot(folder, rootsByFolder) ?? folder);
            var independentFolders = selectedFolders.Where(x => rootsByFolder[Key(x)] == x).ToArray();
            if (independentFolders.Length > 1 && output is not null)
            {
                foreach (var candidates in independentFolders.GroupBy(Path.GetFileName, ComparerFor(output)).Where(x => x.Count() > 1))
                    issues.Add(new InventoryIssue(output, $"Selected folders share the output folder name «{candidates.Key}»: {string.Join(", ", candidates)}"));
            }
            return (selectedFolders, selectedFiles, rootsByFolder, independentFolders.Length > 1);
        }

        internal SourceListing List(CancellationToken ct)
        {
            var (folders, files, roots, includeRoot) = SelectSources(ct);
            var listed = new List<ListedSourceFile>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                var root = roots[Key(folder)];
                var pending = new Stack<string>();
                pending.Push(folder);
                while (pending.TryPop(out var current))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!visited.Add(Key(current)) || Excluded(current)) continue;
                    try
                    {
                        if (FilePaths.Attributes(current) is not { } attributes ||
                            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
                            throw new IOException("The folder is missing, a reparse point, or a device.");
                        foreach (var entry in EnumerateDirectory(current))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (output is not null && FilePaths.SamePath(entry.Path, output)) continue;
                            if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                            {
                                issues.Add(new InventoryIssue(entry.Path, "Skipped a reparse point or device."));
                                continue;
                            }
                            if ((entry.Attributes & FileAttributes.Directory) != 0)
                            {
                                if (recursive) pending.Push(entry.Path);
                                continue;
                            }
                            Add(entry.Path, Relative(root, entry.Path, includeRoot), entry.Bytes);
                        }
                    }
                    catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(current, ex.Message)); }
                }
            }
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                if (entryKeys.Contains(Key(path))) continue;
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        throw new IOException("The selected path is no longer a regular file.");
                    var root = FindSelectedRoot(path, roots);
                    Add(path, root is null ? info.Name : Relative(root, path, includeRoot), info.Length);
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(path, ex.Message)); }
            }
            ct.ThrowIfCancellationRequested();
            return new SourceListing(listed.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray(), issues.ToArray());

            void Add(string path, string relative, long bytes)
            {
                if (!entryKeys.Add(Key(path))) return;
                string extension = Path.GetExtension(path);
                bool supported = SupportedExtensions.TryGetValue(extension, out var kind);
                ImageKind? extensionKind = supported ? kind : OtherImageExtensions.Contains(extension) ? ImageKind.OtherImage : null;
                listed.Add(new ListedSourceFile(path, relative, bytes, supported) { ExtensionKind = extensionKind });
            }
        }

        private readonly record struct DirectoryEntry(string Path, FileAttributes Attributes, long Bytes);

        private static FileSystemEnumerable<DirectoryEntry> EnumerateDirectory(string path) => new(path,
            static (ref FileSystemEntry entry) => new DirectoryEntry(entry.ToFullPath(), entry.Attributes, entry.IsDirectory ? 0 : entry.Length), DirectoryOptions)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => entry.IsDirectory || !CodecTempFiles.IsStageName(entry.FileName)
        };

        private sealed record CheckedFile(string Path, string Relative, string Parent, string ParentKey);

        // A possible output uses either the full source name or its stem with a new extension.
        // Group across directories too because independent sources can map to the same destination.
        private static IEnumerable<List<CheckedFile>> GroupRelatedNames(List<CheckedFile> files, CancellationToken ct)
        {
            var byName = files.SelectMany(file => Keys(file).Select(key => (Key: key, File: file)))
                .ToLookup(entry => entry.Key, entry => entry.File, StringComparer.OrdinalIgnoreCase);
            var visitedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visitedFiles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var first in files)
            {
                if (!visitedFiles.Add(first.Path)) continue;
                var related = new List<CheckedFile> { first };
                for (int index = 0; index < related.Count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var key in Keys(related[index]))
                    {
                        if (!visitedKeys.Add(key)) continue;
                        foreach (var file in byName[key])
                            if (visitedFiles.Add(file.Path)) related.Add(file);
                    }
                }
                yield return related;
            }

            static string[] Keys(CheckedFile file)
            {
                var name = Path.GetFileName(file.Path);
                var keys = AssociationKeys(name);
                return IsCompanionExtension(Path.GetExtension(name)) ? [name, .. keys] : keys;
            }
        }

        internal async Task RunCheckedBatchesAsync(IReadOnlySet<string> checkedPaths, Func<int, CancellationToken, Task> beforeInspection,
            Func<InventorySnapshot, Task> ready, CancellationToken ct)
        {
            var (folders, files, roots, includeRoot) = SelectSources(ct);
            var explicitFiles = files.ToHashSet(StringComparer.Ordinal);
            var scopedSources = folders.Concat(files).ToArray();
            var planned = new List<CheckedFile>(checkedPaths.Count);
            var savedDirectories = new HashSet<string>(StringComparer.Ordinal);
            var invalidParents = new HashSet<string>(StringComparer.Ordinal);
            var mappedParents = new Dictionary<string, (string? Root, string Key)>(StringComparer.Ordinal);
            foreach (var path in checkedPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (OutsideSelection(path) || Excluded(path) || CodecTempFiles.IsStageName(Path.GetFileName(path.AsSpan()))) continue;
                var parent = Path.GetDirectoryName(path)!;
                if (!mappedParents.TryGetValue(parent, out var mapping))
                    mappedParents.Add(parent, mapping = (FindSelectedRoot(path, roots), Key(parent)));
                var (root, parentKey) = mapping;
                if (!explicitFiles.Contains(path) && (root is null || !recursive && !roots.ContainsKey(parentKey))) continue;
                if (!savedDirectories.Contains(parentKey) && !invalidParents.Contains(parentKey))
                {
                    try
                    {
                        using var guard = FilePaths.GuardDirectory(parent);
                        for (var current = parent; current is not null && savedDirectories.Add(Key(current)); current = Path.GetDirectoryName(current))
                        {
                            var isRoot = root is null || roots.ContainsKey(Key(current));
                            directories.Add(FilePaths.ReadDirectory(current, root is null ? "." : Relative(root, current, includeRoot), isRoot));
                            if (root is null || FilePaths.SamePath(current, root)) break;
                        }
                    }
                    catch (Exception ex) when (FilePaths.Recoverable(ex))
                    {
                        invalidParents.Add(parentKey);
                        issues.Add(new InventoryIssue(parent, ex.Message));
                    }
                }
                if (invalidParents.Contains(parentKey)) continue;
                planned.Add(new(path, root is null ? Path.GetFileName(path) : Relative(root, path, includeRoot), parent, parentKey));
            }

            var siblingsByParent = new Dictionary<string, ILookup<string, string>>(StringComparer.Ordinal);
            var originalSources = sources.ToHashSet(StringComparer.Ordinal);
            var owners = new List<InventoryItem>();
            bool emitted = false;
            foreach (var family in GroupRelatedNames(planned, ct))
            {
                ct.ThrowIfCancellationRequested();
                await beforeInspection(family.Count, ct).ConfigureAwait(false);
                foreach (var parentFiles in family.GroupBy(file => file.ParentKey, StringComparer.Ordinal))
                {
                    var first = parentFiles.First();
                    var stagedFrom = entries.Count;
                    folderProgress?.Report(first.Parent);
                    try
                    {
                        using var guard = FilePaths.GuardDirectory(first.Parent);
                        if (!siblingsByParent.TryGetValue(first.ParentKey, out var siblings))
                        {
                            siblings = EnumerateDirectory(first.Parent).Where(entry => !entry.Attributes.HasFlag(FileAttributes.Directory))
                                .SelectMany(entry => AssociationKeys(Path.GetFileName(entry.Path)).Select(key => (Key: key, entry.Path)))
                                .ToLookup(entry => entry.Key, entry => entry.Path, StringComparer.OrdinalIgnoreCase);
                            siblingsByParent.Add(first.ParentKey, siblings);
                        }
                        foreach (var file in parentFiles)
                        {
                            ct.ThrowIfCancellationRequested();
                            await AddEntryAsync(file.Path, file.Relative, ct, parentGuarded: true).ConfigureAwait(false);
                        }
                        var staged = entries.Skip(stagedFrom).ToList();
                        if (staged.Count == 0) continue;
                        bool reserveUnchecked = output is null && (recursive || roots.ContainsKey(first.ParentKey)) &&
                            FindSelectedRoot(first.Path, roots) is not null;
                        var possibleSiblings = staged.SelectMany(entry => AssociationKeys(Path.GetFileName(entry.Item.FilePath)))
                            .Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(key => siblings[key]).Distinct(StringComparer.Ordinal).ToArray();
                        await AssociateSiblingsAsync(staged, possibleSiblings, owners, output is null ? originalSources : null,
                            reserveUnchecked, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (FilePaths.Recoverable(ex))
                    {
                        entries.RemoveRange(stagedFrom, entries.Count - stagedFrom);
                        issues.Add(new InventoryIssue(first.Parent, ex.Message));
                    }
                }
                // This group's companion and destination-name checks are independent of later groups.
                if (entries.Count > 0) await EmitAsync().ConfigureAwait(false);
            }
            if (!emitted || entries.Count != 0 || issues.Count != 0) await EmitAsync().ConfigureAwait(false);

            async Task EmitAsync()
            {
                ct.ThrowIfCancellationRequested();
                await ready(new InventorySnapshot(scopedSources, output, entries.Select(x => x.Item).ToArray(),
                    emitted ? [] : directories.ToArray(), issues.ToArray())
                { MetadataOnlyReview = true, UninspectedNameOwners = owners.ToArray() }).ConfigureAwait(false);
                emitted = true;
                entries.Clear();
                issues.Clear();
                owners.Clear();
            }
        }

        internal async Task<InventorySnapshot> RunAsync(CancellationToken ct)
        {
            var (selectedFolders, selectedFiles, rootsByFolder, includeRoot) = SelectSources(ct);
            var selectedDirectoryEntries = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (includedPaths is null)
            {
                foreach (var folder in selectedFolders)
                {
                    ct.ThrowIfCancellationRequested();
                    var root = rootsByFolder[Key(folder)];
                    await WalkAsync(folder, root, includeRoot, rootsByFolder, selectedDirectoryEntries, ct).ConfigureAwait(false);
                }
            }

            var explicitFiles = selectedFiles.ToHashSet(StringComparer.Ordinal);
            var savedDirectories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in includedPaths ?? explicitFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (OutsideSelection(path) || Excluded(path) || entryKeys.Contains(Key(path))) continue;
                var parent = Path.GetDirectoryName(path)!;
                var root = FindSelectedRoot(path, rootsByFolder);
                var parentKey = Key(parent);
                if (!explicitFiles.Contains(path) && (root is null || !recursive && !rootsByFolder.ContainsKey(parentKey))) continue;
                var relative = root is null ? Path.GetFileName(path) : Relative(root, path, includeRoot);
                var newDirectory = !selectedDirectoryEntries.ContainsKey(parentKey);
                if (newDirectory) folderProgress?.Report(parent);
                await AddEntryAsync(path, relative, ct).ConfigureAwait(false);
                if (!newDirectory || (includedPaths is null && ListVideoWithoutInspection(path) && !IsMovie(path))) continue;
                try
                {
                    using var guard = FilePaths.GuardDirectory(parent);
                    for (var current = parent; current is not null && savedDirectories.Add(Key(current)); current = Path.GetDirectoryName(current))
                    {
                        var isRoot = root is null || rootsByFolder.ContainsKey(Key(current));
                        directories.Add(FilePaths.ReadDirectory(current, root is null ? "." : Relative(root, current, includeRoot), isRoot));
                        if (includedPaths is null || root is null || FilePaths.SamePath(current, root)) break;
                    }
                    selectedDirectoryEntries.Add(parentKey, EnumerateDirectory(parent)
                        .Where(entry => !entry.Attributes.HasFlag(FileAttributes.Directory)).Select(entry => entry.Path).ToArray());
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(parent, ex.Message)); }
            }

            var uninspectedNameOwners = new List<InventoryItem>();
            var filterInPlaceNames = output is null && (includedPaths is not null || excludePath is not null);
            var originalSources = filterInPlaceNames ? sources.ToHashSet(StringComparer.Ordinal) : null;
            foreach (var group in entries.GroupBy(x => Key(Path.GetDirectoryName(x.Item.FilePath)!), StringComparer.Ordinal).ToArray())
            {
                ct.ThrowIfCancellationRequested();
                var staged = group.ToList();
                if (!selectedDirectoryEntries.TryGetValue(group.Key, out var siblings)) continue;
                // Keep unchecked input names reserved in place using directory entries alone.
                var reserveUncheckedNames = filterInPlaceNames && (recursive || rootsByFolder.ContainsKey(group.Key)) &&
                    FindSelectedRoot(staged[0].Item.FilePath, rootsByFolder) is not null;
                await AssociateSiblingsAsync(staged, siblings, uninspectedNameOwners, originalSources, reserveUncheckedNames, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            return new InventorySnapshot(selectedFolders.Concat(selectedFiles).ToArray(), output, entries.Select(x => x.Item).ToArray(),
                directories.ToArray(), issues.ToArray())
            { MetadataOnlyReview = fingerprint == Fingerprint.None, UninspectedNameOwners = uninspectedNameOwners };
        }

        private async Task AssociateSiblingsAsync(List<Entry> staged, IEnumerable<string> siblings,
            List<InventoryItem> uninspectedNameOwners, IReadOnlySet<string>? originalSources, bool reserveUncheckedNames, CancellationToken ct)
        {
            var comparer = ComparerFor(Path.GetDirectoryName(staged[0].Item.FilePath)!);
            var selectedNames = staged.Select(x => Path.GetFileName(x.Item.FilePath)).ToHashSet(comparer);
            var associationKeys = staged.Where(x => x.Item.UninspectedVideoBytes is null || x.Item.Kind == ImageKind.Companion)
                .SelectMany(x => AssociationKeys(Path.GetFileName(x.Item.FilePath))).ToHashSet(comparer);
            if (associationKeys.Count == 0) return;
            var relativeParent = Path.GetDirectoryName(staged[0].Item.RelativePath) ?? "";
            foreach (var sibling in siblings)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(sibling);
                if (selectedNames.Contains(name) || !AssociationKeys(name).Any(associationKeys.Contains) || Excluded(sibling)) continue;
                var relative = Path.Combine(relativeParent, name);
                bool outside = OutsideSelection(sibling);
                if (outside && (reserveUncheckedNames || originalSources?.Contains(sibling) == true))
                    uninspectedNameOwners.Add(new InventoryItem(relative, sibling, ImageKind.Uncertain, null, IsSelected: false));
                var extension = Path.GetExtension(name);
                if (outside)
                {
                    if (VideoExtensions.Contains(extension) && !IsMovie(name)) continue;
                    var kind = IsCompanionExtension(extension) ? ImageKind.Companion : ImageKind.OtherImage;
                    staged.Add(new Entry(new InventoryItem(relative, sibling, kind, null,
                        "The related file is outside the selection.", IsSelected: false)));
                    continue;
                }
                if (ListVideoWithoutInspection(name) && !IsMovie(name)) continue;
                var candidate = await InspectAsync(sibling, relative, false, ct).ConfigureAwait(false);
                if (candidate is not null) staged.Add(candidate);
            }
            await AssociateAsync(staged, comparer, ct).ConfigureAwait(false);
            entries.AddRange(staged.Where(x => !x.Item.IsSelected && x.Item.GroupId is not null));
        }

        private async Task WalkAsync(string start, string root, bool includeRoot, IReadOnlyDictionary<string, string> rootsByFolder,
            IDictionary<string, string[]> folderEntries, CancellationToken ct)
        {
            var pending = new Stack<string>();
            pending.Push(start);
            while (pending.TryPop(out var path))
            {
                ct.ThrowIfCancellationRequested();
                var folderKey = Key(path);
                if (folderEntries.ContainsKey(folderKey) || Excluded(path) || OutsideSelection(path)) continue;
                folderProgress?.Report(path);
                try
                {
                    using var guard = FilePaths.GuardDirectory(path);
                    var directory = FilePaths.ReadDirectory(path, Relative(root, path, includeRoot), rootsByFolder.ContainsKey(folderKey));
                    if (directory.Identity is { } identity && !directoryIds.Add(identity)) continue;
                    directories.Add(directory);
                    var siblings = new List<string>();
                    foreach (var entry in EnumerateDirectory(path))
                    {
                        ct.ThrowIfCancellationRequested();
                        var child = entry.Path;
                        // The parent already passed the output-root exclusion.
                        if (output is not null && FilePaths.SamePath(child, output)) continue;
                        if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        {
                            if (!OutsideSelection(child)) issues.Add(new InventoryIssue(child, "Skipped a reparse point or device."));
                            siblings.Add(child);
                            continue;
                        }
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            if (recursive) pending.Push(child);
                            continue;
                        }
                        siblings.Add(child);
                        if (!OutsideSelection(child))
                            await AddEntryAsync(child, Relative(root, child, includeRoot), ct, listedBytes: entry.Bytes, parentGuarded: true).ConfigureAwait(false);
                    }
                    folderEntries[folderKey] = siblings.ToArray();
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(path, ex.Message)); }
            }
        }

        private async Task AddEntryAsync(string path, string relative, CancellationToken ct, long? listedBytes = null, bool parentGuarded = false)
        {
            if (!entryKeys.Add(Key(path))) return;
            Entry? entry;
            if (ListVideoWithoutInspection(path))
            {
                try
                {
                    var movie = IsMovie(path);
                    var bytes = listedBytes ?? new FileInfo(path).Length;
                    entry = new Entry(new InventoryItem(relative, path, movie ? ImageKind.Companion : ImageKind.OtherFile, null,
                        "Video excluded by file handling rules without opening its contents.",
                        CompanionStatus: movie ? CompanionStatus.Unmatched : CompanionStatus.None) { UninspectedVideoBytes = bytes });
                }
                catch (Exception ex) when (FilePaths.Recoverable(ex)) { issues.Add(new InventoryIssue(path, ex.Message)); return; }
            }
            else entry = await InspectAsync(path, relative, true, ct, parentGuarded).ConfigureAwait(false);
            if (entry is null) return;
            entries.Add(entry);
            progress?.Report(++discovered);
        }

        private async Task<Entry?> InspectAsync(string path, string relative, bool selected, CancellationToken ct, bool parentGuarded = false)
        {
            var extension = Path.GetExtension(path);
            var isCompanion = IsCompanionExtension(extension);
            try
            {
                var attr = FilePaths.Attributes(path);
                if (attr is null || attr.Value.HasFlag(FileAttributes.Directory))
                {
                    if (selected) throw new IOException("The selected file is missing or is no longer a regular file.");
                    return null;
                }
                using var guard = parentGuarded ? null : FilePaths.GuardParent(path);
                await using var file = FilePaths.OpenRead(path);
                var stamp = fingerprint == Fingerprint.None ? FilePaths.ReadStamp(file, path) :
                    await FileSnapshot.CaptureAsync(file, path, fingerprint == Fingerprint.Full, ct).ConfigureAwait(false);
                var header = new byte[(int)Math.Min(stamp.Bytes, HeaderBytes)];
                await file.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                if (fingerprint == Fingerprint.None && !stamp.MatchesStamp(FilePaths.ReadStamp(file, path)))
                    throw new IOException("The file changed during inspection.");
                var signature = Classify(header);
                var kind = isCompanion ? ImageKind.Companion : signature;
                string? reason = null;
                if (!isCompanion && signature == ImageKind.OtherFile && (IsSupportedExtension(extension) || OtherImageExtensions.Contains(extension)))
                {
                    kind = ImageKind.Uncertain;
                    reason = "The extension indicates an image, but its signature could not be verified.";
                }
                if (kind == ImageKind.Uncertain && reason is null) reason = "The header may identify an image. The file is protected.";
                if (kind != ImageKind.Uncertain && !stamp.HasStableStamp && mayRemoveSource?.Invoke(path) == true)
                {
                    var verified = await FileSnapshot.CaptureAsync(file, path, true, ct, fingerprint: false).ConfigureAwait(false);
                    if (!stamp.MatchesStamp(verified)) throw new IOException("The file changed during inspection.");
                    stamp = verified;
                }
                return new Entry(new InventoryItem(relative, path, kind, stamp, reason,
                    CompanionStatus: isCompanion ? CompanionStatus.Unmatched : CompanionStatus.None, IsSelected: selected));
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex))
            {
                return new Entry(new InventoryItem(relative, path, isCompanion ? ImageKind.Companion : ImageKind.Uncertain, null,
                    $"Could not read the file safely: {ex.Message}", CompanionStatus: isCompanion ? CompanionStatus.Unmatched : CompanionStatus.None, IsSelected: selected));
            }
        }

        private async Task AssociateAsync(List<Entry> staged, StringComparer comparer, CancellationToken ct)
        {
            var byName = staged.Where(IsImage).ToLookup(x => Path.GetFileName(x.Item.FilePath), comparer);
            var byStem = staged.Where(IsImage).ToLookup(x => Path.GetFileNameWithoutExtension(x.Item.FilePath), comparer);
            var membersByGroup = new Dictionary<string, HashSet<Entry>>(StringComparer.Ordinal);
            foreach (var sidecar in staged.Where(x => x.Item.Kind == ImageKind.Companion))
            {
                ct.ThrowIfCancellationRequested();
                var basename = Path.GetFileNameWithoutExtension(sidecar.Item.FilePath);
                var byFullName = byName[basename].ToArray();
                var possible = byFullName.Length > 0 ? byFullName : byStem[basename].ToArray();
                if (possible.Length == 0)
                {
                    sidecar.Item = sidecar.Item with { Reason = sidecar.Item.Reason ?? "Unmatched companion file; retained at source." };
                    continue;
                }
                if (!sidecar.Item.IsSelected && possible.All(x => !x.Item.IsSelected)) continue;
                if (sidecar.Item.UninspectedVideoBytes is { } bytes && possible.Length == 1 && possible[0].Item.Snapshot is not null)
                {
                    var inspected = await InspectAsync(sidecar.Item.FilePath, sidecar.Item.RelativePath, sidecar.Item.IsSelected, ct).ConfigureAwait(false);
                    if (inspected is not null)
                        sidecar.Item = inspected.Item.Snapshot is null ? inspected.Item with { UninspectedVideoBytes = bytes } : inspected.Item;
                    else sidecar.Item = sidecar.Item with { Reason = "The possible video companion is no longer available." };
                }
                var group = possible[0].Item.GroupId ?? possible[0].Item.FilePath;
                var status = possible.Length == 1 && possible[0].Item.Snapshot is not null && sidecar.Item.Snapshot is not null
                    ? CompanionStatus.Confirmed : CompanionStatus.Ambiguous;
                if (status == CompanionStatus.Confirmed && IsMovie(sidecar.Item.FilePath))
                {
                    var stillId = await ReadIdentifierAsync(possible[0].Item, ct).ConfigureAwait(false);
                    var movieId = await ReadIdentifierAsync(sidecar.Item, ct).ConfigureAwait(false);
                    if (stillId is null || movieId is null || stillId != movieId) status = CompanionStatus.Ambiguous;
                }
                var groupIds = possible.Select(x => x.Item.GroupId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                var groupMembers = new HashSet<Entry>(possible) { sidecar };
                foreach (var groupId in groupIds)
                    if (membersByGroup.Remove(groupId, out var existing)) groupMembers.UnionWith(existing);
                if (groupMembers.Any(x => x.Item.CompanionStatus == CompanionStatus.Ambiguous)) status = CompanionStatus.Ambiguous;
                var reason = status == CompanionStatus.Ambiguous ? "Companion association could not be verified. The group is protected." : "Associated companion must stay with its image.";
                foreach (var entry in groupMembers)
                    entry.Item = entry.Item with { GroupId = group, CompanionStatus = status, Reason = entry.Item.Snapshot is null ? entry.Item.Reason : reason };
                membersByGroup.Add(group, groupMembers);
            }
        }

        private bool ListVideoWithoutInspection(string path) => skipVideos && VideoExtensions.Contains(Path.GetExtension(path));

        private bool OutsideSelection(string path) => (includedPaths is not null && !includedPaths.Contains(path)) || excludePath?.Invoke(path) == true;

        private bool Excluded(string path) => output is not null && (FilePaths.SamePath(path, output) || FilePaths.IsUnder(path, output));

        private StringComparer ComparerFor(string path)
        {
            if (!comparers.TryGetValue(path, out var comparer)) comparers[path] = comparer = FilePaths.GetNameComparer(path);
            return comparer;
        }

        private string Key(string path)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null) return OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            if (!directoryKeys.TryGetValue(parent, out var key)) directoryKeys[parent] = key = Key(parent);
            var name = Path.GetFileName(path);
            if (ComparerFor(parent) == StringComparer.OrdinalIgnoreCase) name = name.ToUpperInvariant();
            return key + "\0" + name;
        }

        private string? FindSelectedRoot(string path, IReadOnlyDictionary<string, string> rootsByFolder)
        {
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                if (rootsByFolder.TryGetValue(Key(parent), out var root)) return root;
            return null;
        }

        private static string Relative(string root, string path, bool includeRoot)
        {
            var relative = Path.GetRelativePath(root, path);
            var name = Path.GetFileName(root);
            if (!includeRoot) return relative;
            if (name.Length == 0) name = Path.GetPathRoot(root)!.TrimEnd('\\', '/').Replace(':', '_').Replace('\\', '_');
            return relative == "." ? name : Path.Combine(name, relative);
        }
    }

    private sealed class Entry(InventoryItem item) { internal InventoryItem Item { get; set; } = item; }

    private static bool IsImage(Entry entry) => IsImageKind(entry.Item.Kind)
        || (entry.Item.Kind == ImageKind.Uncertain && (OtherImageExtensions.Contains(Path.GetExtension(entry.Item.FilePath)) || IsSupportedExtension(Path.GetExtension(entry.Item.FilePath))));

    private static string[] AssociationKeys(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        return IsCompanionExtension(Path.GetExtension(name)) ? [stem, Path.GetFileNameWithoutExtension(stem)] : [name, stem];
    }

    private static bool IsSupportedExtension(string extension) => SupportedExtensions.ContainsKey(extension);
    internal static bool IsConvertible(ImageKind kind) => kind is ImageKind.Jpeg or ImageKind.WebP or ImageKind.Jxl or ImageKind.Png or ImageKind.Heif or ImageKind.Avif;
    private static bool IsImageKind(ImageKind kind) => IsConvertible(kind) || kind == ImageKind.OtherImage;

    internal static string? CorrectExtension(ImageKind kind, string relative)
    {
        var extension = Path.GetExtension(relative).ToLowerInvariant();
        var canonical = kind switch
        {
            ImageKind.Jpeg when extension is not (".jpg" or ".jpeg" or ".jpe" or ".jfif") => ".jpg",
            ImageKind.WebP when extension != ".webp" => ".webp",
            ImageKind.Jxl when extension != ".jxl" => ".jxl",
            ImageKind.Png when extension is not (".png" or ".apng") => ".png",
            ImageKind.Heif when extension is not (".heic" or ".heif" or ".hif") => ".heif",
            ImageKind.Avif when extension != ".avif" => ".avif",
            _ => null
        };
        return canonical is null ? null : Path.ChangeExtension(relative, canonical);
    }
    private static bool IsCompanionExtension(string extension) => extension.ToLowerInvariant() is ".xmp" or ".aae" or ".mov";
    private static bool IsMovie(string path) => Path.GetExtension(path).Equals(".mov", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<string> FindPossibleCompanions(InventoryItem item)
    {
        if (!IsImageKind(item.Kind)) yield break;
        var path = item.FilePath;
        var parent = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        var comparer = FilePaths.GetNameComparer(parent);
        if (comparer == StringComparer.OrdinalIgnoreCase)
        {
            foreach (var extension in new[] { ".xmp", ".aae", ".mov" })
            {
                var byName = Path.Combine(parent, name + extension);
                var byStem = Path.Combine(parent, stem + extension);
                if (FilePaths.Attributes(byName) is { } full && !full.HasFlag(FileAttributes.Directory)) yield return byName;
                if (!comparer.Equals(byName, byStem) && FilePaths.Attributes(byStem) is { } basic &&
                    !basic.HasFlag(FileAttributes.Directory) && StemMatches())
                    yield return byStem;
            }
        }
        else
        {
            foreach (var candidate in Directory.EnumerateFiles(parent))
            {
                if (!IsCompanionExtension(Path.GetExtension(candidate))) continue;
                var key = Path.GetFileNameWithoutExtension(candidate);
                if (comparer.Equals(key, name) || comparer.Equals(key, stem) && StemMatches()) yield return candidate;
            }
        }

        bool StemMatches()
        {
            var competingFullName = Path.Combine(parent, stem);
            return FilePaths.Attributes(competingFullName) is not { } existing || existing.HasFlag(FileAttributes.Directory) ||
                !IsPotentialPrimary(competingFullName);
        }
    }

    internal static IEnumerable<string> PossibleCompetingPrimaries(InventoryItem companion, IEnumerable<InventoryItem> members)
    {
        var path = companion.FilePath;
        var parent = Path.GetDirectoryName(path)!;
        var key = Path.GetFileNameWithoutExtension(path);
        var comparer = FilePaths.GetNameComparer(parent);
        // An approved exact full-name match takes priority over every same-stem image.
        if (members.Any(item => IsImageKind(item.Kind) &&
            comparer.Equals(Path.GetFileName(item.FilePath), key))) yield break;
        var options = new EnumerationOptions { MatchType = MatchType.Win32, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var candidate in Directory.EnumerateFiles(parent, key + ".*", options))
        {
            var extension = Path.GetExtension(candidate);
            if (IsCompanionExtension(extension) || (!comparer.Equals(Path.GetFileName(candidate), key) &&
                !comparer.Equals(Path.GetFileNameWithoutExtension(candidate), key)) ||
                members.Any(item => FilePaths.SamePath(item.FilePath, candidate))) continue;
            if (IsPotentialPrimary(candidate)) yield return candidate;
        }
    }

    private static bool IsPotentialPrimary(string path)
    {
        var extension = Path.GetExtension(path);
        if (IsSupportedExtension(extension) || OtherImageExtensions.Contains(extension)) return true;
        using var file = FilePaths.OpenRead(path);
        var buffer = new byte[(int)Math.Min(HeaderBytes, file.Length)];
        file.ReadExactly(buffer);
        return IsImageKind(Classify(buffer));
    }

    private static ImageKind Classify(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return ImageKind.Jpeg;
        if (header.StartsWith(new byte[] { 0xFF, 0x0A }) || header.StartsWith("\0\0\0\x0C"u8) && header.Length >= 12
            && header.Slice(4, 4).SequenceEqual("JXL "u8) && header.Slice(8, 4).SequenceEqual(new byte[] { 0x0D, 0x0A, 0x87, 0x0A })) return ImageKind.Jxl;
        if (header.StartsWith("RIFF"u8) && header.Length >= 12 && header.Slice(8, 4).SequenceEqual("WEBP"u8)) return ImageKind.WebP;
        if (header.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ImageKind.Png;
        if (header.StartsWith("GIF87a"u8)
            || header.StartsWith("GIF89a"u8) || header.StartsWith("II*\0"u8) || header.StartsWith("MM\0*"u8)
            || header.StartsWith("II+\0"u8) || header.StartsWith("MM\0+"u8) || header.StartsWith("FUJIFILMCCD-RAW"u8)
            || header.StartsWith("IIRO"u8) || header.StartsWith("IIRS"u8) || header.StartsWith("IIU\0"u8) || header.StartsWith("FOVb"u8)
            || header.StartsWith("8BPS"u8) || header.StartsWith("\0\0\x01\0"u8) || header.StartsWith("\0\0\0\x0CjP  "u8)
            || (header.Length >= 14 && header.StartsWith("BM"u8) && header[6..10].SequenceEqual("\0\0\0\0"u8))) return ImageKind.OtherImage;
        if (header.Length >= 8 && header.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            ulong length = BinaryPrimitives.ReadUInt32BigEndian(header);
            int start = 8;
            if (length == 1 && header.Length >= 16)
            {
                length = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                start = 16;
            }
            int end = (int)Math.Min(length, (ulong)header.Length);
            if (end < start + 8) return ImageKind.Uncertain;
            if (header.Slice(start, 4).SequenceEqual("mif3"u8))
                return header.Slice(start + 4, 4).SequenceEqual("avif"u8) ? ImageKind.Avif : ImageKind.Heif;
            ImageKind kind = ImageKind.Uncertain;
            for (int offset = start; offset + 4 <= end; offset += offset == start ? 8 : 4)
            {
                var brand = Encoding.ASCII.GetString(header.Slice(offset, 4));
                if (brand is "crx " or "cr3 " or "jxl ") return ImageKind.OtherImage;
                if (brand is "avif" or "avis") kind = ImageKind.Avif;
                if (kind != ImageKind.Avif && brand is ("heic" or "heix" or "hevc" or "hevx" or "heim" or "heis" or "hevm" or "hevs"
                    or "mif1" or "msf1" or "MiHB" or "miaf" or "mif2" or "msf2")) kind = ImageKind.Heif;
            }
            return kind;
        }
        if (header.StartsWith(new byte[] { 0xFF, 0xD8 }) || header.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })
            || header.StartsWith("GIF8"u8) || header.StartsWith("FUJIFILM"u8) || header.StartsWith("RIFF"u8) && header.Length < 12)
            return ImageKind.Uncertain;
        if (header[..Math.Min(header.Length, 4096)].IndexOf("<svg"u8) >= 0) return ImageKind.OtherImage;
        return ImageKind.OtherFile;
    }

    private static async Task<Guid?> ReadIdentifierAsync(InventoryItem item, CancellationToken ct)
    {
        try
        {
            using var guard = FilePaths.GuardParent(item.FilePath);
            await using var file = FilePaths.OpenRead(item.FilePath);
            var snapshot = await FileSnapshot.CaptureAsync(file, item.FilePath, item.Snapshot?.Sha256 is not null, ct,
                fingerprint: item.Snapshot?.SampleSha256 is not null).ConfigureAwait(false);
            if (item.Snapshot is null || !item.Snapshot.Matches(snapshot)) return null;
            var buffer = new byte[(int)Math.Min(CompanionBytes, file.Length)];
            await file.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            var id = FindIdentifier(buffer);
            if (id is not null || file.Length <= buffer.Length) return id;
            file.Position = file.Length - buffer.Length;
            await file.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            return FindIdentifier(buffer);
        }
        catch (Exception ex) when (FilePaths.Recoverable(ex)) { return null; }
    }

    private static Guid? FindIdentifier(byte[] bytes)
    {
        var content = Encoding.ASCII.GetString(bytes);
        foreach (var name in new[] { "com.apple.quicktime.content.identifier", "apple-fi:AssetIdentifier", "apple-fi:ContentIdentifier" })
        {
            var offset = content.IndexOf(name, StringComparison.OrdinalIgnoreCase);
            if (offset < 0) continue;
            var match = GuidPattern().Match(content.Substring(offset + name.Length, Math.Min(1024, content.Length - offset - name.Length)));
            if (match.Success && Guid.TryParse(match.Value, out var guid)) return guid;
        }
        return null;
    }

    [GeneratedRegex("[A-Fa-f0-9]{8}-[A-Fa-f0-9]{4}-[A-Fa-f0-9]{4}-[A-Fa-f0-9]{4}-[A-Fa-f0-9]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();
}
