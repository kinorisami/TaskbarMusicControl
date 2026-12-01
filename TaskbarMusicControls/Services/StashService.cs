using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;

namespace TaskbarMusicControls.Services;

internal enum StashItemKind
{
    File,
    Image,
    Text
}

/// <summary>
/// One thing in the stash. Files and images are copied into the stash folder;
/// text lives in the index. The item is the single source of truth for what a
/// chip shows and what a drag-out puts on the clipboard or the drag data.
/// </summary>
internal sealed class StashItem
{
    public string Id { get; set; } = "";
    public StashItemKind Kind { get; set; }
    public string Name { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? RelativePath { get; set; }
    public string? Text { get; set; }
    public string? OriginalPath { get; set; }
    public DateTimeOffset AddedAt { get; set; }

    /// <summary>
    /// A file whose background copy has not finished yet. Pending items show a
    /// placeholder chip and are never written to the index.
    /// </summary>
    [JsonIgnore]
    public bool IsPending { get; set; }

    [JsonIgnore]
    public string HoverText => IsPending
        ? $"Copying {Name}…"
        : Kind == StashItemKind.Text
            ? $"{Name} · {Text?.Length ?? 0} chars"
            : $"{Name} · {StashService.FormatSize(SizeBytes)}";
}

/// <summary>
/// The file stash behind the taskbar shelf. Files are copied so a drop from a
/// browser cache or a chat app still works after the source is gone; text is
/// kept inline in the index. The index is rewritten after every change, the
/// same way the lyrics cache writes its own files.
/// </summary>
internal sealed class StashService
{
    private const int MaxItems = 30;
    private const long MaxFileBytes = 200L * 1024 * 1024;
    private const int MaxTextCharacters = 100_000;

    private static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico"
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly List<StashItem> _items = [];
    private readonly Dictionary<string, BitmapSource> _thumbnailCache = new();

    private static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMusicControls", "Stash");

    private static string IndexPath => Path.Combine(Root, "stash.json");

    public event EventHandler? ItemsChanged;

    public StashService()
    {
        try
        {
            Load();
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"stash load failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>A snapshot, newest first, safe to read off the UI thread.</summary>
    public IReadOnlyList<StashItem> Items
    {
        get
        {
            lock (_gate)
                return _items.ToArray();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _items.Count;
        }
    }

    /// <summary>
    /// Queues the file copies. The source handles are opened before this
    /// returns, so a browser cache or a chat app cannot delete its temp file
    /// while the copy runs in the background; the placeholder chips appear
    /// immediately. Pending items are never written to the index.
    /// </summary>
    public void QueueFiles(IReadOnlyList<string> paths)
    {
        var jobs = new List<CopyJob>();
        lock (_gate)
        {
            foreach (var path in paths)
            {
                if (_items.Count >= MaxItems)
                {
                    StashDiagnostics.WriteError($"stash is full ({MaxItems} items)");
                    break;
                }

                if (Directory.Exists(path))
                {
                    StashDiagnostics.WriteError($"folders are not stashed: {path}");
                    continue;
                }

                if (!File.Exists(path))
                {
                    StashDiagnostics.WriteError($"missing file: {path}");
                    continue;
                }

                var info = new FileInfo(path);
                if (info.Length > MaxFileBytes)
                {
                    StashDiagnostics.WriteError(
                        $"file too large ({info.Length} bytes): {path}");
                    continue;
                }

                var name = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                FileStream source;
                try
                {
                    source = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                catch (Exception ex)
                {
                    StashDiagnostics.WriteError(
                        $"open failed: {path}: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                var id = Guid.NewGuid().ToString("N");
                var kind = ImageExtensions.Contains(Path.GetExtension(name))
                    ? StashItemKind.Image
                    : StashItemKind.File;
                var item = new StashItem
                {
                    Id = id,
                    Kind = kind,
                    Name = name,
                    SizeBytes = info.Length,
                    OriginalPath = path,
                    AddedAt = DateTimeOffset.Now,
                    IsPending = true
                };
                _items.Insert(0, item);
                jobs.Add(new CopyJob(
                    item,
                    source,
                    Path.Combine(Root, id, name),
                    Path.Combine(Root, id)));
            }
        }

        if (jobs.Count == 0)
            return;

        StashDiagnostics.Write($"queued {jobs.Count} file copies");
        ItemsChanged?.Invoke(this, EventArgs.Empty);
        _ = Task.Run(() => CopyFiles(jobs));
    }

    private void CopyFiles(IReadOnlyList<CopyJob> jobs)
    {
        var completed = false;
        foreach (var job in jobs)
        {
            using (job.Source)
            {
                try
                {
                    Directory.CreateDirectory(job.Folder);
                    using (var destination = File.Create(job.Destination))
                        job.Source.CopyTo(destination);

                    var length = new FileInfo(job.Destination).Length;
                    lock (_gate)
                    {
                        if (_items.Contains(job.Item))
                        {
                            job.Item.RelativePath =
                                Path.Combine(job.Item.Id, job.Item.Name);
                            job.Item.SizeBytes = length;
                            job.Item.IsPending = false;
                            completed = true;
                            StashDiagnostics.Write(
                                $"stored {job.Item.Kind} " +
                                $"'{job.Item.Name}' ({length} bytes)");
                        }
                        else
                        {
                            // Cleared while the copy was running.
                            TryDeleteFolder(job.Folder);
                        }
                    }
                }
                catch (Exception ex)
                {
                    StashDiagnostics.WriteError(
                        $"copy failed: {job.Item.Name}: " +
                        $"{ex.GetType().Name}: {ex.Message}");
                    lock (_gate)
                        _items.Remove(job.Item);
                    TryDeleteFolder(job.Folder);
                }
            }
        }

        if (completed)
        {
            lock (_gate)
                SaveLocked();
        }

        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed record CopyJob(
        StashItem Item,
        FileStream Source,
        string Destination,
        string Folder);

    public void AddText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        var value = text.Length > MaxTextCharacters
            ? text[..MaxTextCharacters]
            : text;

        lock (_gate)
        {
            if (_items.Count >= MaxItems)
            {
                StashDiagnostics.WriteError($"stash is full ({MaxItems} items)");
                return;
            }

            _items.Insert(0, new StashItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = StashItemKind.Text,
                Name = FirstLine(value, 60),
                Text = value,
                AddedAt = DateTimeOffset.Now
            });
            SaveLocked();
        }

        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddBitmap(BitmapSource image)
    {
        if (image.PixelWidth <= 0 || image.PixelHeight <= 0)
            return;

        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(Root, id);
        const string name = "image.png";
        long length;
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(path))
                encoder.Save(stream);
            length = new FileInfo(path).Length;
            if (length > MaxFileBytes)
            {
                StashDiagnostics.WriteError($"image too large ({length} bytes)");
                TryDeleteFolder(folder);
                return;
            }
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"image encode failed: {ex.GetType().Name}: {ex.Message}");
            TryDeleteFolder(folder);
            return;
        }

        lock (_gate)
        {
            if (_items.Count >= MaxItems)
            {
                StashDiagnostics.WriteError($"stash is full ({MaxItems} items)");
                TryDeleteFolder(folder);
                return;
            }

            _items.Insert(0, new StashItem
            {
                Id = id,
                Kind = StashItemKind.Image,
                Name = name,
                SizeBytes = length,
                RelativePath = Path.Combine(id, name),
                AddedAt = DateTimeOffset.Now
            });
            SaveLocked();
        }

        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(StashItem item)
    {
        lock (_gate)
        {
            if (!_items.Remove(item))
                return;
            EvictThumbnailsLocked(item.Id);
            TryDeleteFolder(Path.Combine(Root, item.Id));
            SaveLocked();
        }

        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var item in _items)
                TryDeleteFolder(Path.Combine(Root, item.Id));
            _items.Clear();
            _thumbnailCache.Clear();
            SaveLocked();
        }

        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    public string? GetAbsolutePath(StashItem item) =>
        string.IsNullOrEmpty(item.RelativePath)
            ? null
            : Path.Combine(Root, item.RelativePath);

    /// <summary>
    /// The chip rebuilds on every add/remove, so a decoded thumbnail is kept
    /// per item and width; the files are immutable copies, so the cache can
    /// never go stale. It is evicted when the item is removed.
    /// </summary>
    public BitmapSource? LoadThumbnail(StashItem item, int decodeWidth)
    {
        var key = $"{item.Id}:{decodeWidth}";
        lock (_gate)
        {
            if (_thumbnailCache.TryGetValue(key, out var cached))
                return cached;
        }

        var bitmap = LoadImage(item, decodeWidth);
        if (bitmap is not null)
        {
            lock (_gate)
                _thumbnailCache[key] = bitmap;
        }

        return bitmap;
    }

    public BitmapSource? LoadImage(StashItem item, int decodeWidth = 0)
    {
        var path = GetAbsolutePath(item);
        if (path is null)
            return null;

        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0)
                bitmap.DecodePixelWidth = decodeWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"image read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";

        string[] units = ["KB", "MB", "GB", "TB"];
        var value = bytes / 1024.0;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    private static string FirstLine(string text, int maxLength)
    {
        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (line.Length == 0)
            return "Text";
        return line.Length <= maxLength ? line : line[..maxLength] + "…";
    }

    private void EvictThumbnailsLocked(string id)
    {
        var prefix = id + ":";
        foreach (var key in _thumbnailCache.Keys
                     .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                     .ToArray())
            _thumbnailCache.Remove(key);
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"could not delete {folder}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Load()
    {
        if (!File.Exists(IndexPath))
            return;

        var json = File.ReadAllText(IndexPath);
        var index = JsonSerializer.Deserialize<StashIndex>(json, JsonOptions);
        if (index is null || index.Version != 1)
        {
            StashDiagnostics.WriteError("ignoring stash index without version 1");
            return;
        }

        lock (_gate)
        {
            _items.Clear();
            foreach (var item in index.Items)
            {
                if (string.IsNullOrEmpty(item.Id) ||
                    string.IsNullOrEmpty(item.Name))
                    continue;

                if (item.Kind != StashItemKind.Text)
                {
                    var path = GetAbsolutePath(item);
                    if (path is null || !File.Exists(path))
                        continue;
                }

                _items.Add(item);
            }

            _items.Sort((left, right) => right.AddedAt.CompareTo(left.AddedAt));
        }

        CleanOrphanFolders();
        StashDiagnostics.Write($"loaded {Count} stash items");
    }

    /// <summary>
    /// A crash during a background copy leaves an item folder without an index
    /// entry. The index is the source of truth, so those folders are removed
    /// once at startup.
    /// </summary>
    private void CleanOrphanFolders()
    {
        try
        {
            string[] known;
            lock (_gate)
                known = _items.Select(item => item.Id).ToArray();

            var ids = new HashSet<string>(known, StringComparer.Ordinal);
            foreach (var folder in Directory.EnumerateDirectories(Root))
            {
                if (ids.Contains(Path.GetFileName(folder)))
                    continue;
                StashDiagnostics.Write($"removing orphan folder {folder}");
                TryDeleteFolder(folder);
            }
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"orphan cleanup failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Root);
            var json = JsonSerializer.Serialize(
                new StashIndex
                {
                    Version = 1,
                    Items = [.. _items.Where(item => !item.IsPending)]
                },
                JsonOptions);
            var temporary = IndexPath + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, IndexPath, overwrite: true);
        }
        catch (Exception ex)
        {
            StashDiagnostics.WriteError(
                $"stash save failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

}

internal sealed class StashIndex
{
    public int Version { get; set; }
    public List<StashItem> Items { get; set; } = [];
}
