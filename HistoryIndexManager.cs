using FreneticUtilities.FreneticExtensions;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;
using SwarmUI.WebAPI;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace FastImageHistoryExtension;

/// <summary>Persistent and in-memory record for an indexed media file.</summary>
public class IndexedImageRecord
{
    [BsonId]
    public string RelPath { get; set; } = "";

    public string Folder { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Extension { get; set; } = "";
    public string MediaKind { get; set; } = "image";
    public long FileTimeUtc { get; set; }
    public long CreatedTimeUtc { get; set; }
    public long FileSize { get; set; }
    public long SidecarTimeUtc { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsStarred { get; set; }
    public string RawMetadata { get; set; }
    public string Prompt { get; set; } = "";
    public string NegativePrompt { get; set; } = "";
    public string Model { get; set; } = "";
    public string Loras { get; set; } = "";
    public string Sampler { get; set; } = "";
    public string Seed { get; set; } = "";
    public string Steps { get; set; } = "";
    public string CfgScale { get; set; } = "";
    public string ExifTagsJson { get; set; } = "{}";
    public string ExifSearchText { get; set; } = "";
    public string ThumbStamp { get; set; } = "";
    public bool MetadataIndexed { get; set; } = true;
    public int ExtractorVersion { get; set; } = 1;

    public const int CurrentExtractorVersion = 10;

    [BsonIgnore]
    public string CurrentStamp => $"{FileTimeUtc}_{FileSize}";

    public bool NeedsReextraction() => !MetadataIndexed || (ExtractorVersion < CurrentExtractorVersion && (MediaKind == "video" || string.IsNullOrWhiteSpace(RawMetadata) || string.IsNullOrWhiteSpace(ExifTagsJson) || ExifTagsJson == "{}" || !ExifTagsJson.Contains(',')));

    public string GetMetadataForClient()
    {
        if (!IsStarred)
        {
            return RawMetadata;
        }
        if (string.IsNullOrWhiteSpace(RawMetadata))
        {
            return "{\"is_starred\":true}";
        }
        try
        {
            string trimmed = RawMetadata.TrimStart();
            if (trimmed.StartsWith('{'))
            {
                JObject obj = JObject.Parse(RawMetadata);
                obj["is_starred"] = true;
                return obj.ToString(Newtonsoft.Json.Formatting.None);
            }
        }
        catch (Exception) { }
        return RawMetadata;
    }

    public JObject ToListJson()
    {
        return new JObject
        {
            ["src"] = RelPath,
            ["folder"] = Folder,
            ["name"] = FileName,
            ["ext"] = Extension,
            ["kind"] = MediaKind,
            ["mtime"] = FileTimeUtc,
            ["ctime"] = CreatedTimeUtc,
            ["size"] = FileSize,
            ["width"] = Width,
            ["height"] = Height,
            ["starred"] = IsStarred,
            ["prompt"] = Prompt,
            ["model"] = Model,
            ["metadata"] = GetMetadataForClient()
        };
    }
}

/// <summary>Notification pushed to WebSocket subscribers when the index or background tasks change.</summary>
public class HistoryChangeNotice
{
    public string Type { get; set; } = "delta";
    public long Seq { get; set; }
    public int TotalIndexed { get; set; }
    public bool FoldersChanged { get; set; }
    public List<JObject> Added { get; set; }
    public List<JObject> Updated { get; set; }
    public List<string> Removed { get; set; }
    public JObject Progress { get; set; }
}

/// <summary>Manages per-root FastImageHistory indexes, watchers, thumbnail services, and queries.</summary>
public static class HistoryIndexManager
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "webp", "gif", "bmp", "tiff", "tif", "tga",
        "html",
        "webm", "mp4", "mov", "mkv", "avi",
        "mp3", "aac", "wav", "flac", "ogg"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "webm", "mp4", "mov", "mkv", "avi"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "aac", "wav", "flac", "ogg"
    };

    private static readonly ConcurrentDictionary<string, RootHistoryIndex> _roots = new(StringComparer.OrdinalIgnoreCase);

    public static string GetUserRootPath(User user)
    {
        string raw = Utilities.CombinePathWithAbsolute(Environment.CurrentDirectory, user.OutputDirectory);
        return Path.GetFullPath(raw).Replace('\\', '/').TrimEnd('/');
    }

    public static RootHistoryIndex GetOrCreateForUser(User user)
    {
        string root = GetUserRootPath(user);
        return _roots.GetOrCreate(root, () => new RootHistoryIndex(root));
    }

    public static string GetMediaKind(string ext)
    {
        if (ext.Equals("html", StringComparison.OrdinalIgnoreCase))
        {
            return "html";
        }
        if (VideoExtensions.Contains(ext))
        {
            return "video";
        }
        if (AudioExtensions.Contains(ext))
        {
            return "audio";
        }
        return "image";
    }

    public static void ShutdownAll()
    {
        RootHistoryIndex[] all = [.. _roots.Values];
        _roots.Clear();
        foreach (RootHistoryIndex idx in all)
        {
            idx.Dispose();
        }
    }
}

/// <summary>Maintains an indexed database, FileSystemWatcher, and thumbnail cache for a single output root.</summary>
public class RootHistoryIndex : IDisposable
{
    public string RootPath { get; }
    public string CacheDir { get; }
    public ThumbnailService Thumbnails { get; }

    private readonly object _dbLock = new();
    private LiteDatabase _db;
    private ILiteCollection<IndexedImageRecord> _col;

    private readonly ConcurrentDictionary<string, IndexedImageRecord> _entries = new(StringComparer.Ordinal);
    private readonly object _folderLock = new();
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, PendingFsAction> _pendingFs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Channel<HistoryChangeNotice>> _subscribers = new();

    private readonly CancellationTokenSource _cts = new();
    private long _changeSeq = 1;
    private volatile bool _disposed = false;
    private volatile bool _isScanning = false;
    private int _scanProcessed = 0;
    private int _scanTotal = 0;

    private volatile bool _isPrewarming = false;
    private int _prewarmDone = 0;
    private int _prewarmTotal = 0;
    private CancellationTokenSource _prewarmCts;
    private readonly object _prewarmLock = new();

    private record struct PendingFsAction(string FullPath, string RelPath, bool Deleted, bool IsDirectory, long ReadyTick);

    public long ChangeSeq => Interlocked.Read(ref _changeSeq);
    public int TotalIndexed => _entries.Count;
    public bool IsScanning => _isScanning;
    public int ScanProcessed => Volatile.Read(ref _scanProcessed);
    public int ScanTotal => Volatile.Read(ref _scanTotal);
    public bool IsPrewarming => _isPrewarming;
    public int PrewarmDone => Volatile.Read(ref _prewarmDone);
    public int PrewarmTotal => Volatile.Read(ref _prewarmTotal);

    public RootHistoryIndex(string rootPath)
    {
        RootPath = rootPath.Replace('\\', '/').TrimEnd('/');
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(RootPath));
        string shortHash = Convert.ToHexString(hash)[..16].ToLowerInvariant();
        CacheDir = Path.Combine(Program.DataDir, "FastImageHistory", shortHash);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(RootPath);

        Thumbnails = new ThumbnailService(CacheDir);
        InitDatabase();
        LoadFromDatabase();
        StartWatchers();
        _ = Task.Run(DebounceWorkerLoop, _cts.Token);
        _ = Task.Run(() => RunReconciliationScanAsync(fullRebuild: false), _cts.Token);
    }

    private void InitDatabase()
    {
        string dbPath = Path.Combine(CacheDir, "index.ldb");
        lock (_dbLock)
        {
            try
            {
                _db = new LiteDatabase(dbPath);
                _col = _db.GetCollection<IndexedImageRecord>("images");
            }
            catch (Exception ex)
            {
                Logs.Warning($"[FastImageHistory] Index DB '{dbPath}' was corrupt ({ex.Message}); rebuilding.");
                try { _db?.Dispose(); } catch (Exception) { }
                try { File.Delete(dbPath); } catch (Exception) { }
                _db = new LiteDatabase(dbPath);
                _col = _db.GetCollection<IndexedImageRecord>("images");
            }
        }
    }

    private void LoadFromDatabase()
    {
        List<IndexedImageRecord> loaded;
        lock (_dbLock)
        {
            loaded = [.. _col.FindAll()];
        }
        foreach (IndexedImageRecord rec in loaded)
        {
            _entries[rec.RelPath] = rec;
            AddFolderAncestors(rec.Folder);
        }
        Logs.Info($"[FastImageHistory] Loaded {loaded.Count} cached image records for '{RootPath}'.");
    }

    private void AddFolderAncestors(string folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }
        lock (_folderLock)
        {
            string cur = folder;
            while (!string.IsNullOrEmpty(cur))
            {
                if (!_folders.Add(cur))
                {
                    break;
                }
                int slash = cur.LastIndexOf('/');
                cur = slash > 0 ? cur[..slash] : "";
            }
        }
    }

    private void RebuildFoldersFromEntries()
    {
        lock (_folderLock)
        {
            _folders.Clear();
            foreach (IndexedImageRecord rec in _entries.Values)
            {
                string cur = rec.Folder;
                while (!string.IsNullOrEmpty(cur))
                {
                    if (!_folders.Add(cur))
                    {
                        break;
                    }
                    int slash = cur.LastIndexOf('/');
                    cur = slash > 0 ? cur[..slash] : "";
                }
            }
            // Also include empty directories currently present on disk
            AddExistingDirectoriesRecursive(RootPath, "");
            foreach ((string prefix, string realDir) in UserImageHistoryHelper.SharedSpecialFolders)
            {
                string cleanPrefix = prefix.Trim('/');
                if (Directory.Exists(realDir))
                {
                    AddExistingDirectoriesRecursive(realDir.Replace('\\', '/').TrimEnd('/'), cleanPrefix);
                }
            }
        }
    }

    private void AddExistingDirectoriesRecursive(string absDir, string relPrefix)
    {
        try
        {
            if (!string.IsNullOrEmpty(relPrefix))
            {
                _folders.Add(relPrefix);
            }
            foreach (string sub in Directory.EnumerateDirectories(absDir))
            {
                string name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.'))
                {
                    continue;
                }
                string subRel = string.IsNullOrEmpty(relPrefix) ? name : $"{relPrefix}/{name}";
                AddExistingDirectoriesRecursive(sub, subRel);
            }
        }
        catch (Exception) { }
    }

    private void StartWatchers()
    {
        AttachWatcher(RootPath, "");
        foreach ((string exposedPrefix, string realDir) in UserImageHistoryHelper.SharedSpecialFolders)
        {
            string normDir = Path.GetFullPath(realDir).Replace('\\', '/').TrimEnd('/');
            string normPrefix = exposedPrefix.Replace('\\', '/').Trim('/');
            AttachWatcher(normDir, normPrefix);
        }
    }

    private void AttachWatcher(string directory, string relPrefix)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }
        try
        {
            FileSystemWatcher watcher = new(directory)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += (_, e) => OnFsEvent(e.FullPath, directory, relPrefix, deleted: false);
            watcher.Changed += (_, e) => OnFsEvent(e.FullPath, directory, relPrefix, deleted: false);
            watcher.Deleted += (_, e) => OnFsEvent(e.FullPath, directory, relPrefix, deleted: true);
            watcher.Renamed += (_, e) =>
            {
                OnFsEvent(e.OldFullPath, directory, relPrefix, deleted: true);
                OnFsEvent(e.FullPath, directory, relPrefix, deleted: false);
            };
            watcher.Error += (_, e) =>
            {
                Logs.Warning($"[FastImageHistory] FileSystemWatcher error on '{directory}': {e.GetException().Message}. Triggering reconciliation scan.");
                _ = Task.Run(() => RunReconciliationScanAsync(fullRebuild: false), _cts.Token);
            };
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception ex)
        {
            Logs.Warning($"[FastImageHistory] Failed to attach FileSystemWatcher on '{directory}': {ex.Message}");
        }
    }

    private void OnFsEvent(string fullPath, string watchRoot, string relPrefix, bool deleted)
    {
        if (_disposed)
        {
            return;
        }
        string normFull = fullPath.Replace('\\', '/');
        string rel = Path.GetRelativePath(watchRoot, normFull).Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(rel) || rel == ".")
        {
            return;
        }
        if (!string.IsNullOrEmpty(relPrefix))
        {
            rel = $"{relPrefix}/{rel}";
        }
        if (IsHiddenOrInternalRelPath(rel))
        {
            return;
        }

        // If a sidecar metadata file changed, enqueue any matching image/video files in the same directory
        if (rel.EndsWith(".swarm.json", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            string baseNoExt = rel.EndsWith(".swarm.json", StringComparison.OrdinalIgnoreCase)
                ? rel[..^".swarm.json".Length]
                : rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? rel[..^".json".Length]
                    : rel[..^".txt".Length];
            long ready = Environment.TickCount64 + 250;
            foreach (IndexedImageRecord rec in _entries.Values)
            {
                if (rec.RelPath.Equals(baseNoExt, StringComparison.Ordinal) || rec.RelPath.StartsWith(baseNoExt + ".", StringComparison.Ordinal))
                {
                    string absTarget = ResolveAbsolutePath(rec.RelPath);
                    _pendingFs[rec.RelPath] = new PendingFsAction(absTarget, rec.RelPath, false, false, ready);
                }
            }
            return;
        }

        bool isDir = !deleted && Directory.Exists(normFull);
        if (!isDir && !deleted)
        {
            string ext = rel.AfterLast('.');
            if (!HistoryIndexManager.SupportedExtensions.Contains(ext))
            {
                return;
            }
        }
        long delayMs = deleted ? 60 : 220;
        _pendingFs[rel] = new PendingFsAction(normFull, rel, deleted, isDir, Environment.TickCount64 + delayMs);
    }

    private static bool IsHiddenOrInternalRelPath(string rel)
    {
        if (rel.EndsWith(".swarmpreview.jpg", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".swarmpreview.webp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        foreach (string seg in rel.Split('/'))
        {
            if (seg.StartsWith('.'))
            {
                return true;
            }
        }
        return false;
    }

    private async Task DebounceWorkerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(150, _cts.Token);
                if (_pendingFs.IsEmpty)
                {
                    continue;
                }
                long now = Environment.TickCount64;
                List<PendingFsAction> ready = [];
                foreach (KeyValuePair<string, PendingFsAction> kv in _pendingFs)
                {
                    if (kv.Value.ReadyTick <= now && _pendingFs.TryRemove(kv.Key, out PendingFsAction item))
                    {
                        ready.Add(item);
                    }
                }
                if (ready.Count > 0)
                {
                    await ProcessPendingBatchAsync(ready);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] Debounce loop error: {ex.Message}");
            }
        }
    }

    private async Task ProcessPendingBatchAsync(List<PendingFsAction> batch)
    {
        List<IndexedImageRecord> toUpsert = [];
        List<string> toDelete = [];
        List<JObject> addedJson = [];
        List<JObject> updatedJson = [];
        List<string> removedPaths = [];
        bool foldersChanged = false;

        foreach (PendingFsAction act in batch)
        {
            if (act.Deleted)
            {
                // Could be either a deleted file OR a deleted/renamed directory!
                if (_entries.TryRemove(act.RelPath, out _))
                {
                    toDelete.Add(act.RelPath);
                    removedPaths.Add(act.RelPath);
                    Thumbnails.DeleteThumb(act.RelPath);
                    SyncStarredCounterpart(act.RelPath, isNowStarred: false, toUpsert, updatedJson);
                }
                else
                {
                    string prefix = act.RelPath + "/";
                    List<string> underDir = [.. _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
                    if (underDir.Count > 0)
                    {
                        foldersChanged = true;
                        foreach (string child in underDir)
                        {
                            if (_entries.TryRemove(child, out _))
                            {
                                toDelete.Add(child);
                                removedPaths.Add(child);
                                Thumbnails.DeleteThumb(child);
                            }
                        }
                    }
                    lock (_folderLock)
                    {
                        if (_folders.Remove(act.RelPath) || _folders.RemoveWhere(f => f.StartsWith(prefix, StringComparison.Ordinal)) > 0)
                        {
                            foldersChanged = true;
                        }
                    }
                }
                continue;
            }

            if (act.IsDirectory)
            {
                lock (_folderLock)
                {
                    if (_folders.Add(act.RelPath))
                    {
                        foldersChanged = true;
                    }
                }
                // If a directory was renamed/moved into place, index files inside it
                await IndexDirectoryTreeAsync(act.FullPath, act.RelPath, toUpsert, addedJson, updatedJson);
                continue;
            }

            if (!File.Exists(act.FullPath))
            {
                continue;
            }

            bool existed = _entries.ContainsKey(act.RelPath);
            IndexedImageRecord rec = await BuildRecordSafeAsync(act.FullPath, act.RelPath);
            if (rec is not null)
            {
                if (!existed)
                {
                    foldersChanged = AddFolderAndCheckNew(rec.Folder) || foldersChanged;
                    addedJson.Add(rec.ToListJson());
                }
                else
                {
                    updatedJson.Add(rec.ToListJson());
                }
                _entries[rec.RelPath] = rec;
                toUpsert.Add(rec);
                if (rec.RelPath.StartsWith("Starred/", StringComparison.Ordinal))
                {
                    SyncStarredCounterpart(rec.RelPath, isNowStarred: true, toUpsert, updatedJson);
                }
            }
        }

        if (toUpsert.Count > 0 || toDelete.Count > 0)
        {
            CommitDbBatch(toUpsert, toDelete);
        }

        if (foldersChanged)
        {
            RebuildFoldersFromEntries();
        }

        if (addedJson.Count > 0 || updatedJson.Count > 0 || removedPaths.Count > 0 || foldersChanged)
        {
            long seq = Interlocked.Increment(ref _changeSeq);
            if (addedJson.Count + updatedJson.Count + removedPaths.Count > 100)
            {
                BroadcastNotice(new HistoryChangeNotice
                {
                    Type = "bulk_refresh",
                    Seq = seq,
                    TotalIndexed = _entries.Count,
                    FoldersChanged = foldersChanged
                });
            }
            else
            {
                BroadcastNotice(new HistoryChangeNotice
                {
                    Type = "delta",
                    Seq = seq,
                    TotalIndexed = _entries.Count,
                    FoldersChanged = foldersChanged,
                    Added = addedJson.Count > 0 ? addedJson : null,
                    Updated = updatedJson.Count > 0 ? updatedJson : null,
                    Removed = removedPaths.Count > 0 ? removedPaths : null
                });
            }
        }
    }

    private bool AddFolderAndCheckNew(string folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return false;
        }
        bool addedAny = false;
        lock (_folderLock)
        {
            string cur = folder;
            while (!string.IsNullOrEmpty(cur))
            {
                if (_folders.Add(cur))
                {
                    addedAny = true;
                }
                int slash = cur.LastIndexOf('/');
                cur = slash > 0 ? cur[..slash] : "";
            }
        }
        return addedAny;
    }

    private void SyncStarredCounterpart(string starredRelPath, bool isNowStarred, List<IndexedImageRecord> toUpsert, List<JObject> updatedJson)
    {
        if (!starredRelPath.StartsWith("Starred/", StringComparison.Ordinal))
        {
            return;
        }
        string sub = starredRelPath["Starred/".Length..];
        if (_entries.TryGetValue(sub, out IndexedImageRecord direct))
        {
            if (direct.IsStarred != isNowStarred)
            {
                direct.IsStarred = isNowStarred;
                toUpsert.Add(direct);
                updatedJson.Add(direct.ToListJson());
            }
            return;
        }
        // StarNoFolders fallback: match any entry whose path with '/' removed equals sub
        foreach (IndexedImageRecord candidate in _entries.Values)
        {
            if (!candidate.RelPath.StartsWith("Starred/", StringComparison.Ordinal) && candidate.RelPath.Replace("/", "") == sub)
            {
                if (candidate.IsStarred != isNowStarred)
                {
                    candidate.IsStarred = isNowStarred;
                    toUpsert.Add(candidate);
                    updatedJson.Add(candidate.ToListJson());
                }
            }
        }
    }

    private async Task IndexDirectoryTreeAsync(string absDir, string relPrefix, List<IndexedImageRecord> toUpsert, List<JObject> addedJson, List<JObject> updatedJson)
    {
        if (!Directory.Exists(absDir))
        {
            return;
        }
        try
        {
            foreach (string file in Directory.EnumerateFiles(absDir, "*", SearchOption.AllDirectories))
            {
                string norm = file.Replace('\\', '/');
                string relSub = Path.GetRelativePath(absDir, norm).Replace('\\', '/').Trim('/');
                string rel = string.IsNullOrEmpty(relPrefix) ? relSub : $"{relPrefix}/{relSub}";
                if (IsHiddenOrInternalRelPath(rel))
                {
                    continue;
                }
                string ext = rel.AfterLast('.');
                if (!HistoryIndexManager.SupportedExtensions.Contains(ext))
                {
                    continue;
                }
                bool existed = _entries.ContainsKey(rel);
                IndexedImageRecord rec = await BuildRecordSafeAsync(norm, rel);
                if (rec is not null)
                {
                    AddFolderAncestors(rec.Folder);
                    _entries[rec.RelPath] = rec;
                    toUpsert.Add(rec);
                    if (existed) updatedJson.Add(rec.ToListJson());
                    else addedJson.Add(rec.ToListJson());
                }
            }
        }
        catch (Exception) { }
    }

    public async Task RunReconciliationScanAsync(bool fullRebuild)
    {
        if (_isScanning || _disposed)
        {
            return;
        }
        _isScanning = true;
        Volatile.Write(ref _scanProcessed, 0);
        Volatile.Write(ref _scanTotal, 0);
        long startTick = Environment.TickCount64;
        try
        {
            if (fullRebuild)
            {
                _entries.Clear();
                lock (_dbLock)
                {
                    _col.DeleteAll();
                }
            }

            List<(string FullPath, string RelPath, long FileTimeUtc, long CreatedTimeUtc, long Size)> discovered = [];
            Dictionary<string, long> jsonSidecars = new(StringComparer.Ordinal);
            Dictionary<string, long> txtSidecars = new(StringComparer.Ordinal);
            HashSet<string> diskRelPaths = new(StringComparer.Ordinal);
            HashSet<string> diskFolders = new(StringComparer.Ordinal);

            void ScanSourceRoot(string sourceDir, string relPrefix)
            {
                if (!Directory.Exists(sourceDir))
                {
                    return;
                }
                if (!string.IsNullOrEmpty(relPrefix))
                {
                    diskFolders.Add(relPrefix);
                }
                EnumerationOptions opts = new()
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                };
                DirectoryInfo rootDi = new(sourceDir);
                foreach (FileSystemInfo fsi in rootDi.EnumerateFileSystemInfos("*", opts))
                {
                    if (_cts.IsCancellationRequested)
                    {
                        return;
                    }
                    string fullNorm = fsi.FullName.Replace('\\', '/');
                    string rel = Path.GetRelativePath(sourceDir, fullNorm).Replace('\\', '/').Trim('/');
                    if (string.IsNullOrEmpty(rel) || rel == ".")
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(relPrefix))
                    {
                        rel = $"{relPrefix}/{rel}";
                    }
                    if (IsHiddenOrInternalRelPath(rel))
                    {
                        continue;
                    }
                    if (fsi is DirectoryInfo)
                    {
                        diskFolders.Add(rel);
                        continue;
                    }
                    if (fsi is FileInfo fi)
                    {
                        if (fullNorm.EndsWith(".swarm.json", StringComparison.OrdinalIgnoreCase))
                        {
                            string baseNoExt = fullNorm[..^".swarm.json".Length];
                            jsonSidecars[baseNoExt] = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                            continue;
                        }
                        if (fullNorm.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            string baseNoExt = fullNorm[..^".json".Length];
                            jsonSidecars.TryAdd(baseNoExt, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds());
                            continue;
                        }
                        if (fullNorm.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                        {
                            string baseNoExt = fullNorm[..^".txt".Length];
                            txtSidecars[baseNoExt] = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                            continue;
                        }
                        string ext = rel.AfterLast('.');
                        if (!HistoryIndexManager.SupportedExtensions.Contains(ext))
                        {
                            continue;
                        }
                        long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        long ctime = new DateTimeOffset(fi.CreationTimeUtc).ToUnixTimeMilliseconds();
                        diskRelPaths.Add(rel);
                        discovered.Add((fullNorm, rel, mtime, ctime, fi.Length));
                    }
                }
            }

            ScanSourceRoot(RootPath, "");
            foreach ((string exposedPrefix, string realDir) in UserImageHistoryHelper.SharedSpecialFolders)
            {
                string normDir = Path.GetFullPath(realDir).Replace('\\', '/').TrimEnd('/');
                string normPrefix = exposedPrefix.Replace('\\', '/').Trim('/');
                ScanSourceRoot(normDir, normPrefix);
            }

            lock (_folderLock)
            {
                _folders.Clear();
                foreach (string f in diskFolders)
                {
                    _folders.Add(f);
                }
            }

            // Compute starred lookup set from discovered files
            HashSet<string> starredSubpaths = new(StringComparer.Ordinal);
            foreach (var item in discovered)
            {
                if (item.RelPath.StartsWith("Starred/", StringComparison.Ordinal))
                {
                    starredSubpaths.Add(item.RelPath["Starred/".Length..]);
                }
            }

            // Determine deletions
            List<string> removed = [];
            foreach (string existingKey in _entries.Keys)
            {
                if (!diskRelPaths.Contains(existingKey))
                {
                    if (_entries.TryRemove(existingKey, out _))
                    {
                        removed.Add(existingKey);
                        Thumbnails.DeleteThumb(existingKey);
                    }
                }
            }

            // Determine files needing metadata extraction vs star-only update vs untouched
            List<(string FullPath, string RelPath, long FileTimeUtc, long CreatedTimeUtc, long Size, long SidecarTimeUtc, bool IsStarred, bool HasJsonSidecar, bool HasTxtSidecar)> toIndex = [];
            List<IndexedImageRecord> starUpdated = [];

            foreach (var item in discovered)
            {
                bool isStarred = item.RelPath.StartsWith("Starred/", StringComparison.Ordinal)
                    || starredSubpaths.Contains(item.RelPath)
                    || starredSubpaths.Contains(item.RelPath.Replace("/", ""));

                string baseNoExt = item.FullPath.BeforeLast('.');
                bool hasJsonSidecar = jsonSidecars.TryGetValue(baseNoExt, out long jsonTime) || jsonSidecars.TryGetValue(item.FullPath, out jsonTime);
                long txtTime = 0;
                bool hasTxtSidecar = !hasJsonSidecar && txtSidecars.TryGetValue(baseNoExt, out txtTime);
                long sidecarTime = hasJsonSidecar ? jsonTime : (hasTxtSidecar ? txtTime : 0);

                if (!fullRebuild && _entries.TryGetValue(item.RelPath, out IndexedImageRecord existing)
                    && !existing.NeedsReextraction()
                    && existing.FileTimeUtc == item.FileTimeUtc
                    && existing.FileSize == item.Size
                    && existing.SidecarTimeUtc == sidecarTime)
                {
                    if (existing.IsStarred != isStarred)
                    {
                        existing.IsStarred = isStarred;
                        starUpdated.Add(existing);
                    }
                    continue;
                }

                // Phase 1: Insert lightweight stub immediately into memory so all files & folders are browsable right away
                if (!_entries.ContainsKey(item.RelPath) || fullRebuild)
                {
                    string ext = item.RelPath.AfterLast('.').ToLowerFast();
                    string folder = item.RelPath.Contains('/') ? item.RelPath.BeforeLast('/') : "";
                    string fileName = item.RelPath.Contains('/') ? item.RelPath.AfterLast('/') : item.RelPath;
                    _entries[item.RelPath] = new IndexedImageRecord
                    {
                        RelPath = item.RelPath,
                        Folder = folder,
                        FileName = fileName,
                        Extension = ext,
                        MediaKind = HistoryIndexManager.GetMediaKind(ext),
                        FileTimeUtc = item.FileTimeUtc,
                        CreatedTimeUtc = item.CreatedTimeUtc,
                        FileSize = item.Size,
                        SidecarTimeUtc = sidecarTime,
                        IsStarred = isStarred,
                        ExifSearchText = item.RelPath.ToLowerFast(),
                        MetadataIndexed = false
                    };
                }

                toIndex.Add((item.FullPath, item.RelPath, item.FileTimeUtc, item.CreatedTimeUtc, item.Size, sidecarTime, isStarred, hasJsonSidecar, hasTxtSidecar));
            }

            // Sort newest-first so visible files at top of history get full EXIF/metadata first
            toIndex.Sort((a, b) => b.FileTimeUtc.CompareTo(a.FileTimeUtc));
            Volatile.Write(ref _scanTotal, toIndex.Count);

            if (removed.Count > 0 || starUpdated.Count > 0)
            {
                CommitDbBatch(starUpdated, removed);
            }

            // Immediately notify clients that Phase 1 file/folder discovery is ready for browsing
            long phase1Seq = Interlocked.Increment(ref _changeSeq);
            BroadcastNotice(new HistoryChangeNotice
            {
                Type = "bulk_refresh",
                Seq = phase1Seq,
                TotalIndexed = _entries.Count,
                FoldersChanged = true,
                Progress = new JObject
                {
                    ["scanning"] = toIndex.Count > 0,
                    ["scanProcessed"] = 0,
                    ["scanTotal"] = toIndex.Count
                }
            });

            if (toIndex.Count > 0)
            {
                int concurrency = Math.Max(2, Math.Min(8, Environment.ProcessorCount));
                ConcurrentQueue<IndexedImageRecord> batchBuffer = new();
                long lastProgressTick = Environment.TickCount64;
                object progressTickLock = new();

                await Parallel.ForEachAsync(toIndex, new ParallelOptions
                {
                    MaxDegreeOfParallelism = concurrency,
                    CancellationToken = _cts.Token
                }, async (item, ct) =>
                {
                    IndexedImageRecord rec = await BuildRecordSafeAsync(
                        item.FullPath,
                        item.RelPath,
                        item.FileTimeUtc,
                        item.CreatedTimeUtc,
                        item.Size,
                        item.SidecarTimeUtc,
                        item.IsStarred,
                        item.HasJsonSidecar,
                        item.HasTxtSidecar);
                    if (rec is not null)
                    {
                        if (_entries.TryGetValue(rec.RelPath, out IndexedImageRecord prev))
                        {
                            if (!string.IsNullOrEmpty(prev.ThumbStamp) && prev.CurrentStamp == rec.CurrentStamp)
                            {
                                rec.ThumbStamp = prev.ThumbStamp;
                            }
                            _entries[rec.RelPath] = rec;
                            batchBuffer.Enqueue(rec);
                        }
                    }

                    int done = Interlocked.Increment(ref _scanProcessed);
                    long nowTick = Environment.TickCount64;
                    bool shouldEmit = false;
                    if (nowTick - Volatile.Read(ref lastProgressTick) >= 500)
                    {
                        lock (progressTickLock)
                        {
                            if (nowTick - lastProgressTick >= 500)
                            {
                                lastProgressTick = nowTick;
                                shouldEmit = true;
                            }
                        }
                    }
                    if (shouldEmit)
                    {
                        FlushQueueToDb(batchBuffer);
                        BroadcastProgressNotice("scan_progress", done, toIndex.Count);
                    }
                });

                FlushQueueToDb(batchBuffer);
            }

            long seq = Interlocked.Increment(ref _changeSeq);
            BroadcastNotice(new HistoryChangeNotice
            {
                Type = "bulk_refresh",
                Seq = seq,
                TotalIndexed = _entries.Count,
                FoldersChanged = true,
                Progress = new JObject
                {
                    ["scanning"] = false,
                    ["scanProcessed"] = Volatile.Read(ref _scanProcessed),
                    ["scanTotal"] = Volatile.Read(ref _scanTotal)
                }
            });

            long elapsedMs = Environment.TickCount64 - startTick;
            Logs.Info($"[FastImageHistory] Reconciliation scan finished in {elapsedMs}ms: {_entries.Count} total indexed ({toIndex.Count} newly parsed, {removed.Count} removed).");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logs.Error($"[FastImageHistory] Reconciliation scan failed: {ex.ReadableString()}");
        }
        finally
        {
            _isScanning = false;
        }
    }

    private void FlushQueueToDb(ConcurrentQueue<IndexedImageRecord> queue)
    {
        List<IndexedImageRecord> items = [];
        while (queue.TryDequeue(out IndexedImageRecord rec))
        {
            items.Add(rec);
        }
        if (items.Count > 0)
        {
            CommitDbBatch(items, null);
        }
    }

    private void CommitDbBatch(List<IndexedImageRecord> upserts, List<string> deletes)
    {
        lock (_dbLock)
        {
            try
            {
                _db.BeginTrans();
                if (deletes is not null)
                {
                    foreach (string id in deletes)
                    {
                        _col.Delete(id);
                    }
                }
                if (upserts is not null && upserts.Count > 0)
                {
                    _col.Upsert(upserts);
                }
                _db.Commit();
            }
            catch (Exception ex)
            {
                Logs.Warning($"[FastImageHistory] LiteDB commit error: {ex.Message}");
                try { _db.Rollback(); } catch (Exception) { }
            }
        }
    }

    private static long GetSidecarTimeUtc(string filePath)
    {
        try
        {
            string baseNoExt = filePath.BeforeLast('.');
            foreach (string candidate in new[] { baseNoExt + ".swarm.json", filePath + ".swarm.json", baseNoExt + ".json", baseNoExt + ".txt" })
            {
                if (File.Exists(candidate))
                {
                    return new DateTimeOffset(File.GetLastWriteTimeUtc(candidate)).ToUnixTimeMilliseconds();
                }
            }
        }
        catch (Exception) { }
        return 0;
    }

    private async Task<IndexedImageRecord> BuildRecordSafeAsync(string fullPath, string relPath)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                FileInfo fi = new(fullPath);
                if (!fi.Exists)
                {
                    return null;
                }
                long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                long ctime = new DateTimeOffset(fi.CreationTimeUtc).ToUnixTimeMilliseconds();
                long sidecarTime = GetSidecarTimeUtc(fullPath);
                bool isStarred = relPath.StartsWith("Starred/", StringComparison.Ordinal)
                    || _entries.ContainsKey("Starred/" + relPath)
                    || _entries.ContainsKey("Starred/" + relPath.Replace("/", ""));

                return await BuildRecordSafeAsync(fullPath, relPath, mtime, ctime, fi.Length, sidecarTime, isStarred);
            }
            catch (IOException) when (attempt < 2)
            {
                await Task.Delay(150);
            }
            catch (Exception)
            {
                return null;
            }
        }
        return null;
    }

    private Task<IndexedImageRecord> BuildRecordSafeAsync(string fullPath, string relPath, long mtime, long ctime, long size, long sidecarTime, bool isStarred, bool? hasJsonSidecar = null, bool? hasTxtSidecar = null)
    {
        string ext = relPath.AfterLast('.').ToLowerFast();
        string folder = relPath.Contains('/') ? relPath.BeforeLast('/') : "";
        string fileName = relPath.Contains('/') ? relPath.AfterLast('/') : relPath;
        ExtractedMediaMetadata meta = ExifMetadataExtractor.Extract(fullPath, relPath, ext, hasJsonSidecar, hasTxtSidecar);

        // If a Starred/ copy lacks its own .swarm.json sidecar, check the unstarred original file/sidecar
        if (string.IsNullOrWhiteSpace(meta.RawMetadata) && relPath.StartsWith("Starred/", StringComparison.Ordinal))
        {
            string unstarredRel = relPath["Starred/".Length..];
            if (_entries.TryGetValue(unstarredRel, out IndexedImageRecord unstarredRec) && !string.IsNullOrWhiteSpace(unstarredRec.RawMetadata))
            {
                meta.RawMetadata = unstarredRec.RawMetadata;
                meta.Prompt = unstarredRec.Prompt;
                meta.NegativePrompt = unstarredRec.NegativePrompt;
                meta.Model = unstarredRec.Model;
                meta.Loras = unstarredRec.Loras;
                meta.Sampler = unstarredRec.Sampler;
                meta.Seed = unstarredRec.Seed;
                meta.Steps = unstarredRec.Steps;
                meta.CfgScale = unstarredRec.CfgScale;
                if (meta.Width <= 0) meta.Width = unstarredRec.Width;
                if (meta.Height <= 0) meta.Height = unstarredRec.Height;
                meta.ExifSearchText = (meta.ExifSearchText + " " + unstarredRec.ExifSearchText).Trim();
            }
            else
            {
                string unstarredFull = ResolveAbsolutePath(unstarredRel);
                if (File.Exists(unstarredFull))
                {
                    ExtractedMediaMetadata altMeta = ExifMetadataExtractor.Extract(unstarredFull, unstarredRel, ext);
                    if (!string.IsNullOrWhiteSpace(altMeta.RawMetadata))
                    {
                        meta = altMeta;
                    }
                }
            }
        }

        IndexedImageRecord rec = new()
        {
            RelPath = relPath,
            Folder = folder,
            FileName = fileName,
            Extension = ext,
            MediaKind = HistoryIndexManager.GetMediaKind(ext),
            FileTimeUtc = mtime,
            CreatedTimeUtc = ctime,
            FileSize = size,
            SidecarTimeUtc = sidecarTime,
            Width = meta.Width,
            Height = meta.Height,
            IsStarred = isStarred,
            RawMetadata = meta.RawMetadata,
            Prompt = meta.Prompt,
            NegativePrompt = meta.NegativePrompt,
            Model = meta.Model,
            Loras = meta.Loras,
            Sampler = meta.Sampler,
            Seed = meta.Seed,
            Steps = meta.Steps,
            CfgScale = meta.CfgScale,
            ExifTagsJson = meta.ExifTagsJson,
            ExifSearchText = meta.ExifSearchText,
            MetadataIndexed = true,
            ExtractorVersion = IndexedImageRecord.CurrentExtractorVersion
        };
        return Task.FromResult(rec);
    }

    /// <summary>Enriches a Phase-1 stub or outdated video record on demand if background indexing has not updated it yet.</summary>
    public async Task<IndexedImageRecord> EnsureMetadataEnrichedAsync(IndexedImageRecord rec)
    {
        if (rec is null || !rec.NeedsReextraction())
        {
            return rec;
        }
        string abs = ResolveAbsolutePath(rec.RelPath);
        IndexedImageRecord enriched = await BuildRecordSafeAsync(abs, rec.RelPath);
        if (enriched is not null)
        {
            if (!string.IsNullOrEmpty(rec.ThumbStamp) && rec.CurrentStamp == enriched.CurrentStamp)
            {
                enriched.ThumbStamp = rec.ThumbStamp;
            }
            _entries[enriched.RelPath] = enriched;
            CommitDbBatch([enriched], null);
            return enriched;
        }
        return rec;
    }

    public string ResolveAbsolutePath(string relPath)
    {
        relPath = relPath.Replace('\\', '/').TrimStart('/');
        foreach ((string exposedPrefix, string realDir) in UserImageHistoryHelper.SharedSpecialFolders)
        {
            string cleanPrefix = exposedPrefix.Replace('\\', '/').TrimStart('/');
            if (relPath.StartsWith(cleanPrefix, StringComparison.Ordinal))
            {
                string sub = relPath[cleanPrefix.Length..];
                return Path.GetFullPath(Path.Combine(realDir, sub));
            }
        }
        return Path.GetFullPath(Path.Combine(RootPath, relPath));
    }

    public bool TryGetRecord(string relPath, out IndexedImageRecord record)
    {
        relPath = relPath.Replace('\\', '/').Trim('/');
        return _entries.TryGetValue(relPath, out record);
    }

    public List<string> GetAllFoldersList()
    {
        lock (_folderLock)
        {
            return [.. _folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)];
        }
    }

    private static readonly string[] MoveCompanionExtensions = [".swarm.json", ".json", ".txt", ".metadata.js", ".swarmpreview.jpg", ".swarmpreview.webp"];

    public async Task<(bool Ok, string NewRel, string Error)> MoveFileAsync(string rawSrcRel, string rawTargetFolder)
    {
        string cleanSrcRel = Uri.UnescapeDataString((rawSrcRel ?? "").Before('?')).Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(cleanSrcRel))
        {
            return (false, null, "Missing source path.");
        }
        (string checkedSrc, string consoleErr, string userErr) = WebServer.CheckFilePath(RootPath, cleanSrcRel);
        if (consoleErr is not null)
        {
            Logs.Warning($"[FastImageHistory] Move rejected source '{cleanSrcRel}': {consoleErr}");
            return (false, null, userErr);
        }
        cleanSrcRel = Path.GetRelativePath(RootPath, checkedSrc).Replace('\\', '/').Trim('/');
        if (cleanSrcRel == "." || cleanSrcRel.StartsWith("../", StringComparison.Ordinal))
        {
            return (false, null, "Invalid source path.");
        }

        string cleanTargetFolder = (rawTargetFolder ?? "").Replace('\\', '/').Trim('/');
        if (!string.IsNullOrEmpty(cleanTargetFolder))
        {
            (string checkedTarget, string targetConsoleErr, string targetUserErr) = WebServer.CheckFilePath(RootPath, $"{cleanTargetFolder}/placeholder.tmp");
            if (targetConsoleErr is not null)
            {
                Logs.Warning($"[FastImageHistory] Move rejected target folder '{cleanTargetFolder}': {targetConsoleErr}");
                return (false, null, targetUserErr);
            }
            string checkedTargetDir = checkedTarget.Replace('\\', '/').BeforeLast('/');
            cleanTargetFolder = Path.GetRelativePath(RootPath, checkedTargetDir).Replace('\\', '/').Trim('/');
            if (cleanTargetFolder == ".")
            {
                cleanTargetFolder = "";
            }
            else if (cleanTargetFolder.StartsWith("../", StringComparison.Ordinal))
            {
                return (false, null, "Invalid destination folder.");
            }
        }

        string srcAbs = ResolveAbsolutePath(cleanSrcRel);
        if (!File.Exists(srcAbs))
        {
            return (false, null, $"File '{cleanSrcRel}' does not exist.");
        }

        string fileName = Path.GetFileName(srcAbs);
        string destRel = string.IsNullOrEmpty(cleanTargetFolder) ? fileName : $"{cleanTargetFolder}/{fileName}";
        if (cleanSrcRel.Equals(destRel, StringComparison.Ordinal))
        {
            return (false, cleanSrcRel, null);
        }

        string destDirAbs = string.IsNullOrEmpty(cleanTargetFolder) ? RootPath : ResolveAbsolutePath(cleanTargetFolder);
        Directory.CreateDirectory(destDirAbs);

        string destAbs = ResolveAbsolutePath(destRel);
        if (File.Exists(destAbs))
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            int suffix = 1;
            while (File.Exists(destAbs))
            {
                string uniqueName = $"{stem}_{suffix}{ext}";
                destRel = string.IsNullOrEmpty(cleanTargetFolder) ? uniqueName : $"{cleanTargetFolder}/{uniqueName}";
                destAbs = ResolveAbsolutePath(destRel);
                suffix++;
            }
        }

        try
        {
            File.Move(srcAbs, destAbs);
            string srcBase = srcAbs.BeforeLast('.');
            string destBase = destAbs.BeforeLast('.');
            foreach (string sideExt in MoveCompanionExtensions)
            {
                string srcSide = srcBase + sideExt;
                if (File.Exists(srcSide))
                {
                    string destSide = destBase + sideExt;
                    if (!File.Exists(destSide))
                    {
                        File.Move(srcSide, destSide);
                    }
                }
            }
            string altFullSideSrc = srcAbs + ".swarm.json";
            if (File.Exists(altFullSideSrc))
            {
                string altFullSideDest = destAbs + ".swarm.json";
                if (!File.Exists(altFullSideDest))
                {
                    File.Move(altFullSideSrc, altFullSideDest);
                }
            }
        }
        catch (Exception ex)
        {
            return (false, null, $"Failed moving '{cleanSrcRel}': {ex.Message}");
        }

        _entries.TryRemove(cleanSrcRel, out _);
        Thumbnails.DeleteThumb(cleanSrcRel);

        IndexedImageRecord rec = await BuildRecordSafeAsync(destAbs, destRel);
        bool foldersChanged = false;
        List<IndexedImageRecord> toUpsert = [];
        if (rec is not null)
        {
            foldersChanged = AddFolderAndCheckNew(rec.Folder);
            _entries[rec.RelPath] = rec;
            toUpsert.Add(rec);
        }
        CommitDbBatch(toUpsert, [cleanSrcRel]);

        long seq = Interlocked.Increment(ref _changeSeq);
        BroadcastNotice(new HistoryChangeNotice
        {
            Type = "delta",
            Seq = seq,
            TotalIndexed = _entries.Count,
            FoldersChanged = foldersChanged,
            Added = rec is not null ? [rec.ToListJson()] : null,
            Removed = [cleanSrcRel]
        });

        return (true, destRel, null);
    }

    public void UpdateThumbStamp(string relPath, string stamp)
    {
        if (_entries.TryGetValue(relPath, out IndexedImageRecord rec))
        {
            rec.ThumbStamp = stamp;
            lock (_dbLock)
            {
                try
                {
                    _col.Upsert(rec);
                }
                catch (Exception) { }
            }
        }
    }

    public void StartThumbnailPrewarm()
    {
        lock (_prewarmLock)
        {
            if (_isPrewarming)
            {
                return;
            }
            _prewarmCts?.Dispose();
            _prewarmCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _isPrewarming = true;
            Volatile.Write(ref _prewarmDone, 0);
            Volatile.Write(ref _prewarmTotal, 0);
        }

        CancellationToken token = _prewarmCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                List<IndexedImageRecord> pending = [.. _entries.Values.Where(r =>
                    ThumbnailService.IsThumbnailableExtension(r.Extension)
                    && (r.ThumbStamp != r.CurrentStamp || !Thumbnails.IsThumbCached(r.RelPath, r.ThumbStamp)))];

                Volatile.Write(ref _prewarmTotal, pending.Count);
                BroadcastProgressNotice("prewarm_progress", 0, pending.Count);

                if (pending.Count == 0)
                {
                    return;
                }

                // Newest first
                pending.Sort((a, b) => b.FileTimeUtc.CompareTo(a.FileTimeUtc));
                List<IndexedImageRecord> stampDirty = [];
                object stampLock = new();
                int sinceBroadcast = 0;

                await Parallel.ForEachAsync(pending, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(2, Math.Min(6, Environment.ProcessorCount / 2)),
                    CancellationToken = token
                }, async (rec, ct) =>
                {
                    string absPath = ResolveAbsolutePath(rec.RelPath);
                    string stamp = rec.CurrentStamp;
                    bool ok = await Thumbnails.EnsureGeneratedAsync(absPath, rec.RelPath, rec.Extension, stamp, newStamp =>
                    {
                        rec.ThumbStamp = newStamp;
                        lock (stampLock)
                        {
                            stampDirty.Add(rec);
                        }
                    }, isBackground: true, ct);

                    int done = Interlocked.Increment(ref _prewarmDone);
                    int ping = Interlocked.Increment(ref sinceBroadcast);
                    if (ping >= 50)
                    {
                        Interlocked.Exchange(ref sinceBroadcast, 0);
                        List<IndexedImageRecord> toFlush;
                        lock (stampLock)
                        {
                            toFlush = [.. stampDirty];
                            stampDirty.Clear();
                        }
                        if (toFlush.Count > 0)
                        {
                            CommitDbBatch(toFlush, null);
                        }
                        BroadcastProgressNotice("prewarm_progress", done, pending.Count);
                    }
                });

                List<IndexedImageRecord> finalFlush;
                lock (stampLock)
                {
                    finalFlush = [.. stampDirty];
                    stampDirty.Clear();
                }
                if (finalFlush.Count > 0)
                {
                    CommitDbBatch(finalFlush, null);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] Prewarm error: {ex.Message}");
            }
            finally
            {
                _isPrewarming = false;
                BroadcastProgressNotice("prewarm_progress", Volatile.Read(ref _prewarmDone), Volatile.Read(ref _prewarmTotal));
            }
        }, token);
    }

    public void CancelThumbnailPrewarm()
    {
        lock (_prewarmLock)
        {
            _prewarmCts?.Cancel();
        }
    }

    private void BroadcastProgressNotice(string type, int done, int total)
    {
        BroadcastNotice(new HistoryChangeNotice
        {
            Type = type,
            Seq = ChangeSeq,
            TotalIndexed = _entries.Count,
            Progress = new JObject
            {
                ["scanning"] = _isScanning,
                ["scanProcessed"] = Volatile.Read(ref _scanProcessed),
                ["scanTotal"] = Volatile.Read(ref _scanTotal),
                ["prewarming"] = _isPrewarming,
                ["prewarmDone"] = done,
                ["prewarmTotal"] = total
            }
        });
    }

    public (Guid Id, ChannelReader<HistoryChangeNotice> Reader) Subscribe()
    {
        Guid id = Guid.NewGuid();
        Channel<HistoryChangeNotice> ch = Channel.CreateBounded<HistoryChangeNotice>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _subscribers[id] = ch;
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out Channel<HistoryChangeNotice> ch))
        {
            ch.Writer.TryComplete();
        }
    }

    private void BroadcastNotice(HistoryChangeNotice notice)
    {
        foreach (Channel<HistoryChangeNotice> ch in _subscribers.Values)
        {
            ch.Writer.TryWrite(notice);
        }
    }

    /// <summary>Queries the in-memory index with folder, depth, EXIF search syntax, sorting, and pagination (no 1000 cap).</summary>
    public JObject Query(
        string rawPath,
        int depth,
        string sortBy,
        bool sortReverse,
        string searchQuery,
        bool searchAllFolders,
        string mediaTypeFilter,
        bool starredOnly,
        bool starNoFolders,
        int offset,
        int limit)
    {
        long t0 = Environment.TickCount64;
        string baseFolder = (rawPath ?? "").Replace('\\', '/').Trim('/');
        int baseSlashCount = string.IsNullOrEmpty(baseFolder) ? 0 : baseFolder.CountCharacter('/') + 1;

        // Gather visible subfolders for the folder tree
        List<string> visibleFolders = [];
        lock (_folderLock)
        {
            foreach (string f in _folders)
            {
                string rel;
                if (string.IsNullOrEmpty(baseFolder))
                {
                    rel = f;
                }
                else if (f.StartsWith(baseFolder + "/", StringComparison.Ordinal))
                {
                    rel = f[(baseFolder.Length + 1)..];
                }
                else
                {
                    continue;
                }
                if (string.IsNullOrEmpty(rel))
                {
                    continue;
                }
                int subSegments = rel.CountCharacter('/') + 1;
                if (depth <= 0 || subSegments <= depth)
                {
                    visibleFolders.Add(rel);
                }
            }
        }
        visibleFolders.Sort((a, b) => string.Compare(b, a, StringComparison.OrdinalIgnoreCase));
        if (sortReverse)
        {
            visibleFolders.Reverse();
        }

        // Parse EXIF/keyword search query
        ParsedSearchQuery parsedQuery = string.IsNullOrWhiteSpace(searchQuery) ? null : ParsedSearchQuery.Parse(searchQuery);
        bool ignorePathFilter = searchAllFolders && (parsedQuery is not null || starredOnly || (!string.IsNullOrWhiteSpace(mediaTypeFilter) && mediaTypeFilter != "all"));

        List<IndexedImageRecord> matching = new(Math.Min(4096, _entries.Count));
        foreach (IndexedImageRecord rec in _entries.Values)
        {
            if (!ignorePathFilter)
            {
                if (!MatchesFolderAndDepth(rec.Folder, baseFolder, baseSlashCount, depth))
                {
                    continue;
                }
            }
            if (starredOnly && !rec.IsStarred)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(mediaTypeFilter) && mediaTypeFilter != "all" && !rec.MediaKind.Equals(mediaTypeFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (parsedQuery is not null && !parsedQuery.Matches(rec))
            {
                continue;
            }
            matching.Add(rec);
        }

        // Deduplicate Starred/ copies when both original and Starred copy are in the same result set
        if (matching.Count > 1)
        {
            HashSet<string> included = new(matching.Count, StringComparer.Ordinal);
            foreach (IndexedImageRecord r in matching)
            {
                included.Add(r.RelPath);
            }
            List<IndexedImageRecord> deduped = new(matching.Count);
            foreach (IndexedImageRecord r in matching)
            {
                if (!r.RelPath.StartsWith("Starred/", StringComparison.Ordinal))
                {
                    string starKey = "Starred/" + (starNoFolders ? r.RelPath.Replace("/", "") : r.RelPath);
                    if (included.Contains(starKey))
                    {
                        continue;
                    }
                }
                deduped.Add(r);
            }
            matching = deduped;
        }

        // Sort
        Comparison<IndexedImageRecord> cmp = (sortBy ?? "Date").ToLowerInvariant() switch
        {
            "name" => (a, b) => string.Compare(b.RelPath, a.RelPath, StringComparison.OrdinalIgnoreCase),
            "created" => (a, b) =>
            {
                int c = b.CreatedTimeUtc.CompareTo(a.CreatedTimeUtc);
                return c != 0 ? c : string.Compare(b.RelPath, a.RelPath, StringComparison.OrdinalIgnoreCase);
            },
            "size" => (a, b) =>
            {
                int c = b.FileSize.CompareTo(a.FileSize);
                return c != 0 ? c : string.Compare(b.RelPath, a.RelPath, StringComparison.OrdinalIgnoreCase);
            },
            "resolution" => (a, b) =>
            {
                long ra = (long)a.Width * a.Height;
                long rb = (long)b.Width * b.Height;
                int c = rb.CompareTo(ra);
                return c != 0 ? c : string.Compare(b.RelPath, a.RelPath, StringComparison.OrdinalIgnoreCase);
            },
            _ => (a, b) =>
            {
                int c = b.FileTimeUtc.CompareTo(a.FileTimeUtc);
                return c != 0 ? c : string.Compare(b.RelPath, a.RelPath, StringComparison.OrdinalIgnoreCase);
            }
        };
        matching.Sort(cmp);
        if (sortReverse)
        {
            matching.Reverse();
        }

        int totalMatching = matching.Count;
        int safeOffset = Math.Max(0, offset);
        int safeLimit = limit <= 0 ? totalMatching : limit;
        int takeCount = Math.Max(0, Math.Min(safeLimit, totalMatching - safeOffset));

        JArray filesArr = [];
        for (int i = safeOffset; i < safeOffset + takeCount; i++)
        {
            filesArr.Add(matching[i].ToListJson());
        }

        long elapsedMs = Environment.TickCount64 - t0;
        JArray allFoldersArr = null;
        if (safeOffset == 0)
        {
            List<string> allFoldersList;
            lock (_folderLock)
            {
                allFoldersList = [.. _folders];
            }
            allFoldersList.Sort((a, b) => string.Compare(b, a, StringComparison.OrdinalIgnoreCase));
            if (sortReverse)
            {
                allFoldersList.Reverse();
            }
            allFoldersArr = JArray.FromObject(allFoldersList);
        }
        JObject resultObj = new()
        {
            ["folders"] = JArray.FromObject(visibleFolders),
            ["files"] = filesArr,
            ["totalMatching"] = totalMatching,
            ["totalIndexed"] = _entries.Count,
            ["offset"] = safeOffset,
            ["hasMore"] = safeOffset + takeCount < totalMatching,
            ["seq"] = ChangeSeq,
            ["queryMs"] = elapsedMs,
            ["scanning"] = _isScanning,
            ["scanProcessed"] = Volatile.Read(ref _scanProcessed),
            ["scanTotal"] = Volatile.Read(ref _scanTotal),
            ["prewarming"] = _isPrewarming,
            ["prewarmDone"] = Volatile.Read(ref _prewarmDone),
            ["prewarmTotal"] = Volatile.Read(ref _prewarmTotal)
        };
        if (allFoldersArr is not null)
        {
            resultObj["allFolders"] = allFoldersArr;
        }
        return resultObj;
    }

    private static bool MatchesFolderAndDepth(string fileFolder, string baseFolder, int baseSlashCount, int depth)
    {
        if (string.IsNullOrEmpty(baseFolder))
        {
            if (depth <= 0)
            {
                return true;
            }
            if (string.IsNullOrEmpty(fileFolder))
            {
                return true;
            }
            int fileDepth = fileFolder.CountCharacter('/') + 1;
            return fileDepth < depth;
        }

        if (fileFolder == baseFolder)
        {
            return true;
        }
        if (!fileFolder.StartsWith(baseFolder + "/", StringComparison.Ordinal))
        {
            return false;
        }
        if (depth <= 0)
        {
            return true;
        }
        int totalSegs = fileFolder.CountCharacter('/') + 1;
        return (totalSegs - baseSlashCount) < depth;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cts.Cancel();
        foreach (FileSystemWatcher w in _watchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch (Exception) { }
        }
        _watchers.Clear();
        foreach (Guid id in _subscribers.Keys)
        {
            Unsubscribe(id);
        }
        lock (_dbLock)
        {
            try { _db?.Dispose(); } catch (Exception) { }
        }
        _cts.Dispose();
    }
}

/// <summary>Structured EXIF/metadata search query parser supporting AND, OR, quotes, negation, and field operators.</summary>
public class ParsedSearchQuery
{
    private readonly List<List<SearchTerm>> _orClauses = [];

    private record struct SearchTerm(bool Negated, string Field, string Value, NumericFilter? NumFilter);

    private readonly record struct NumericFilter(string Op, double Val1, double Val2);

    public static ParsedSearchQuery Parse(string raw)
    {
        List<string> tokens = Tokenize(raw);
        if (tokens.Count == 0)
        {
            return null;
        }

        ParsedSearchQuery q = new();
        List<SearchTerm> currentClause = [];
        foreach (string tok in tokens)
        {
            if (tok.Equals("OR", StringComparison.Ordinal) || tok == "|")
            {
                if (currentClause.Count > 0)
                {
                    q._orClauses.Add(currentClause);
                    currentClause = [];
                }
                continue;
            }
            currentClause.Add(ParseTerm(tok));
        }
        if (currentClause.Count > 0)
        {
            q._orClauses.Add(currentClause);
        }
        return q._orClauses.Count == 0 ? null : q;
    }

    private static List<string> Tokenize(string input)
    {
        List<string> tokens = [];
        StringBuilder cur = new();
        bool inQuotes = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (cur.Length > 0)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                }
                continue;
            }
            cur.Append(c);
        }
        if (cur.Length > 0)
        {
            tokens.Add(cur.ToString());
        }
        return tokens;
    }

    private static SearchTerm ParseTerm(string tok)
    {
        bool negated = false;
        if (tok.StartsWith('-') && tok.Length > 1)
        {
            negated = true;
            tok = tok[1..];
        }
        int colon = tok.IndexOf(':');
        if (colon > 0 && colon < tok.Length - 1)
        {
            string field = tok[..colon].ToLowerInvariant();
            if (IsKnownField(field))
            {
                string val = tok[(colon + 1)..].ToLowerInvariant();
                NumericFilter? num = null;
                if (field is "steps" or "cfg" or "cfgscale" or "width" or "w" or "height" or "h" or "size")
                {
                    num = TryParseNumericFilter(val);
                }
                return new SearchTerm(negated, field, val, num);
            }
        }
        return new SearchTerm(negated, "", tok.ToLowerInvariant(), null);
    }

    private static bool IsKnownField(string field)
    {
        return field is "prompt" or "neg" or "negative" or "model" or "lora" or "loras"
            or "sampler" or "seed" or "steps" or "cfg" or "cfgscale"
            or "width" or "w" or "height" or "h" or "size"
            or "exif" or "file" or "path" or "folder" or "ext" or "type"
            or "starred" or "is" or "has" or "no";
    }

    private static NumericFilter? TryParseNumericFilter(string val)
    {
        int rangeIdx = val.IndexOf("..", StringComparison.Ordinal);
        if (rangeIdx > 0)
        {
            if (double.TryParse(val[..rangeIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out double min)
                && double.TryParse(val[(rangeIdx + 2)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double max))
            {
                return new NumericFilter("range", min, max);
            }
        }
        foreach (string op in new[] { ">=", "<=", ">", "<", "=" })
        {
            if (val.StartsWith(op, StringComparison.Ordinal)
                && double.TryParse(val[op.Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
            {
                return new NumericFilter(op, num, 0);
            }
        }
        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double exact))
        {
            return new NumericFilter("=", exact, 0);
        }
        return null;
    }

    public bool Matches(IndexedImageRecord rec)
    {
        foreach (List<SearchTerm> clause in _orClauses)
        {
            bool clauseOk = true;
            foreach (SearchTerm term in clause)
            {
                bool hit = MatchesTerm(rec, term);
                if (term.Negated ? hit : !hit)
                {
                    clauseOk = false;
                    break;
                }
            }
            if (clauseOk)
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesTerm(IndexedImageRecord rec, SearchTerm term)
    {
        if (string.IsNullOrEmpty(term.Field))
        {
            return rec.ExifSearchText.Contains(term.Value, StringComparison.Ordinal);
        }

        switch (term.Field)
        {
            case "prompt":
                return rec.Prompt.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "neg":
            case "negative":
                return rec.NegativePrompt.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "model":
                return rec.Model.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "lora":
            case "loras":
                return rec.Loras.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "sampler":
                return rec.Sampler.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "seed":
                return rec.Seed.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "steps":
                return MatchNumericOrText(rec.Steps, term);
            case "cfg":
            case "cfgscale":
                return MatchNumericOrText(rec.CfgScale, term);
            case "width":
            case "w":
                return term.NumFilter.HasValue && MatchNum(rec.Width, term.NumFilter.Value);
            case "height":
            case "h":
                return term.NumFilter.HasValue && MatchNum(rec.Height, term.NumFilter.Value);
            case "size":
                return term.NumFilter.HasValue && MatchNum(rec.FileSize, term.NumFilter.Value);
            case "exif":
                return rec.ExifTagsJson.Contains(term.Value, StringComparison.OrdinalIgnoreCase)
                    || rec.ExifSearchText.Contains(term.Value, StringComparison.Ordinal);
            case "file":
            case "path":
                return rec.RelPath.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "folder":
                return rec.Folder.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
            case "ext":
                return rec.Extension.Equals(term.Value.TrimStart('.'), StringComparison.OrdinalIgnoreCase);
            case "type":
                return rec.MediaKind.Equals(term.Value, StringComparison.OrdinalIgnoreCase);
            case "starred":
                return rec.IsStarred == (term.Value == "true" || term.Value == "1" || term.Value == "yes");
            case "is":
                if (term.Value == "starred") return rec.IsStarred;
                if (term.Value is "image" or "video" or "audio" or "html") return rec.MediaKind == term.Value;
                return false;
            case "has":
                if (term.Value is "exif" or "metadata") return !string.IsNullOrWhiteSpace(rec.RawMetadata) || (rec.ExifTagsJson.Length > 2);
                if (term.Value == "prompt") return !string.IsNullOrWhiteSpace(rec.Prompt);
                return false;
            case "no":
                if (term.Value is "exif" or "metadata") return string.IsNullOrWhiteSpace(rec.RawMetadata) && rec.ExifTagsJson.Length <= 2;
                if (term.Value == "prompt") return string.IsNullOrWhiteSpace(rec.Prompt);
                return false;
            default:
                return rec.ExifSearchText.Contains(term.Value, StringComparison.Ordinal);
        }
    }

    private static bool MatchNumericOrText(string rawVal, SearchTerm term)
    {
        if (term.NumFilter.HasValue && double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double actual))
        {
            return MatchNum(actual, term.NumFilter.Value);
        }
        return rawVal.Contains(term.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchNum(double actual, NumericFilter f)
    {
        return f.Op switch
        {
            ">" => actual > f.Val1,
            ">=" => actual >= f.Val1,
            "<" => actual < f.Val1,
            "<=" => actual <= f.Val1,
            "=" => Math.Abs(actual - f.Val1) < 0.0001,
            "range" => actual >= f.Val1 && actual <= f.Val2,
            _ => false
        };
    }
}
