namespace ImageReducer.Batch.Files;

public static partial class FileInventory
{
    /// <summary>Reserves file names without writing to user directories. All source names receive precedence, even when they are alternative outcomes.</summary>
    /// <remarks>In place, <c>trip/photo.jpg</c> to <c>trip/photo.jxl</c> maps to a sibling of the source. A second conversion to the same name gives each conversion its original extension as part of the new name.</remarks>
    public static IReadOnlyList<DestinationReservation> ReserveDestinations(InventorySnapshot inventory, IReadOnlyList<DestinationRequest> requests)
        => ReserveDestinations(inventory, requests, inventory.Items);

    internal static IReadOnlyList<DestinationReservation> ReserveDestinations(InventorySnapshot inventory,
        IReadOnlyList<DestinationRequest> requests, IReadOnlyList<InventoryItem> nameOwners,
        IEnumerable<DestinationReservation>? reservedCorrections = null, DestinationPaths? paths = null)
    {
        if (requests.Count == 0) return [];
        var items = inventory.Items.ToDictionary(x => x.FilePath, StringComparer.Ordinal);
        var cache = paths ?? new DestinationPaths(inventory.OutputRoot);
        var originals = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var item in nameOwners)
            ClaimOriginal(item, item.RelativePath);
        if (reservedCorrections is not null)
            foreach (var reservation in reservedCorrections)
                if (reservation.RelativePath is { } corrected && items.TryGetValue(reservation.FilePath, out var item) && corrected != item.RelativePath)
                    ClaimOriginal(item, corrected);

        void ClaimOriginal(InventoryItem item, string relativePath)
        {
            try
            {
                var target = ResolveDestination(inventory, item, relativePath);
                var key = cache.Key(target);
                if (!originals.TryGetValue(key, out var owners)) originals.Add(key, owners = []);
                owners.Add(item.FilePath);
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex)) { /* A request for this item will surface the unsafe name. */ }
        }

        var pending = new List<(int Index, DestinationRequest Request, InventoryItem Item, string Key)>();
        var results = new DestinationReservation[requests.Count];
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            try
            {
                if (!items.TryGetValue(request.FilePath, out var item)) throw new IOException("The source is outside the scan.");
                if (request.IsUnchanged && request.RelativePath != item.RelativePath) throw new IOException("An unchanged transfer must keep its relative name.");
                var target = ResolveDestination(inventory, item, request.RelativePath);
                pending.Add((i, request, item, cache.Key(target)));
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex)) { results[i] = new DestinationReservation(request.FilePath, null, ex.Message); }
        }

        var counts = pending.Where(x => !x.Request.IsUnchanged).GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        var allocated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in pending.OrderByDescending(x => x.Request.IsUnchanged))
        {
            var (index, request, item, key) = entry;
            try
            {
                if ((request.IsUnchanged || counts[key] == 1) && Available(key, item))
                {
                    allocated.Add(key);
                    results[index] = new DestinationReservation(request.FilePath, request.RelativePath, null);
                    continue;
                }
                if (!request.IsUnchanged && Path.GetExtension(request.RelativePath) is { Length: > 0 } extension
                    && !request.RelativePath.Equals(item.RelativePath, StringComparison.Ordinal))
                {
                    var alternate = item.RelativePath + extension;
                    var alternateTarget = ResolveDestination(inventory, item, alternate);
                    var alternateKey = cache.Key(alternateTarget);
                    if ((!counts.ContainsKey(alternateKey) || alternateKey == key) && Available(alternateKey, item))
                    {
                        allocated.Add(alternateKey);
                        results[index] = new DestinationReservation(request.FilePath, alternate, "The source extension distinguishes this destination name.");
                        continue;
                    }
                }
                results[index] = new DestinationReservation(request.FilePath, null, "Another input claims the destination name.");
            }
            catch (Exception ex) when (FilePaths.Recoverable(ex)) { results[index] = new DestinationReservation(request.FilePath, null, ex.Message); }
        }
        return results;

        // Existing target files are handled at publication. Disambiguation is for input name claims only.
        bool Available(string key, InventoryItem item) => !allocated.Contains(key)
            && (!originals.TryGetValue(key, out var owners) || owners.Count == 1 && owners[0] == item.FilePath);
    }

    internal static string ResolveDestination(InventorySnapshot inventory, InventoryItem item, string relative)
    {
        if (Path.GetDirectoryName(relative) != Path.GetDirectoryName(item.RelativePath))
            throw new IOException("A destination must keep the source directory structure.");
        if (inventory.OutputRoot is not null) return FilePaths.Combine(inventory.OutputRoot, relative);
        return FilePaths.Combine(Path.GetDirectoryName(item.FilePath)!, Path.GetFileName(relative));
    }

    internal sealed class DestinationPaths(string? outputRoot)
    {
        private readonly Dictionary<string, string> parentKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, StringComparer> comparers = new(StringComparer.Ordinal);
        private readonly HashSet<string> checkedParents = new(StringComparer.Ordinal);

        internal string Key(string target)
        {
            var parent = Path.GetDirectoryName(target)!;
            if (!checkedParents.Contains(parent))
            {
                var current = parent;
                while (!Directory.Exists(current))
                {
                    if (FilePaths.Attributes(current) is not null) throw new IOException("A destination folder name is occupied or redirected.");
                    current = Path.GetDirectoryName(current) ?? throw new IOException("No accessible destination volume was found.");
                }
                using var guard = FilePaths.GuardDirectory(current);
                checkedParents.Add(parent);
            }
            return DirectoryKey(parent) + "\0" + NameKey(parent, Path.GetFileName(target));
        }

        private string DirectoryKey(string path)
        {
            if (parentKeys.TryGetValue(path, out var key)) return key;
            var parent = Path.GetDirectoryName(path);
            if (parent is null || outputRoot is not null && FilePaths.SamePath(path, outputRoot))
                key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            else
                key = DirectoryKey(parent) + "\0" + NameKey(parent, Path.GetFileName(path));
            parentKeys.Add(path, key);
            return key;
        }

        private string NameKey(string directory, string name)
        {
            if (!comparers.TryGetValue(directory, out var comparer)) comparers.Add(directory, comparer = FilePaths.GetNameComparer(directory));
            return comparer == StringComparer.OrdinalIgnoreCase ? name.ToUpperInvariant() : name;
        }
    }
}
