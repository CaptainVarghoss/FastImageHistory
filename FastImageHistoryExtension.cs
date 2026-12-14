using FreneticUtilities.FreneticExtensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;
using SwarmUI.WebAPI;
using System.IO;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace FastImageHistoryExtension;

/// <summary>
/// High-performance Image History extension for SwarmUI:
/// - Persistent LiteDB index + in-memory query engine (no 1000-item cap)
/// - Real-time FileSystemWatcher sync + WebSocket delta push
/// - Disk-backed WebP thumbnail cache with priority on-demand + background pre-warming
/// - Full EXIF / PNG / XMP / IPTC / SwarmUI metadata keyword & field search
/// </summary>
public class FastImageHistoryExtension : Extension
{
    public override void OnPreInit()
    {
        ExtensionAuthor = "Local Extension";
        Description = "High-performance Image History replacement tab with live filesystem watching, unlimited cached thumbnails, and full EXIF keyword search.";
        License = "MIT";
        Version = "1.0.1";
        Tags = ["tabs", "ui"];

        ScriptFiles.Add("Assets/fast_history.js");
        StyleSheetFiles.Add("Assets/fast_history.css");
    }

    public override void OnInit()
    {
        Logs.Info("[FastImageHistory] Initialized (build v10).");
        API.RegisterAPICall(FastHistoryList, false, Permissions.ViewImageHistory);
        API.RegisterAPICall(FastHistoryStatus, false, Permissions.ViewImageHistory);
        API.RegisterAPICall(FastHistoryRescan, false, Permissions.ViewImageHistory);
        API.RegisterAPICall(FastHistoryPrewarmThumbs, false, Permissions.ViewImageHistory);
        API.RegisterAPICall(FastHistoryGetExif, false, Permissions.ViewImageHistory);
        API.RegisterAPICall(FastHistoryMoveFiles, true, Permissions.UserDeleteImage);
    }

    public override void OnPreLaunch()
    {
        WebServer.WebApp.MapGet("/FastHistoryThumb/{*Path}", HandleThumbnailRequest);
        WebServer.WebApp.Map("/FastHistoryWS", HandleWatchWebSocket);
    }

    public override void OnShutdown()
    {
        HistoryIndexManager.ShutdownAll();
    }

    /// <summary>Lists and searches indexed history images without any 1000-item cap.</summary>
    public static async Task<JObject> FastHistoryList(
        Session session,
        string path = "",
        int depth = 3,
        string sortBy = "Date",
        bool sortReverse = false,
        string query = "",
        bool searchAllFolders = false,
        string mediaType = "all",
        bool starredOnly = false,
        int offset = 0,
        int limit = 200)
    {
        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
        return index.Query(
            rawPath: path,
            depth: depth,
            sortBy: sortBy,
            sortReverse: sortReverse,
            searchQuery: query,
            searchAllFolders: searchAllFolders,
            mediaTypeFilter: mediaType,
            starredOnly: starredOnly,
            starNoFolders: session.User.Settings.StarNoFolders,
            offset: offset,
            limit: limit);
    }

    /// <summary>Returns current index, thumbnail cache, and background task status.</summary>
    public static async Task<JObject> FastHistoryStatus(Session session)
    {
        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
        (int thumbCount, long thumbBytes) = index.Thumbnails.GetCacheStats();
        return new JObject
        {
            ["totalIndexed"] = index.TotalIndexed,
            ["seq"] = index.ChangeSeq,
            ["scanning"] = index.IsScanning,
            ["scanProcessed"] = index.ScanProcessed,
            ["scanTotal"] = index.ScanTotal,
            ["prewarming"] = index.IsPrewarming,
            ["prewarmDone"] = index.PrewarmDone,
            ["prewarmTotal"] = index.PrewarmTotal,
            ["thumbCount"] = thumbCount,
            ["thumbBytes"] = thumbBytes
        };
    }

    /// <summary>Triggers an incremental reconciliation scan or full index rebuild.</summary>
    public static async Task<JObject> FastHistoryRescan(Session session, bool fullRebuild = false)
    {
        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
        _ = Task.Run(() => index.RunReconciliationScanAsync(fullRebuild), Program.GlobalProgramCancel);
        return new JObject
        {
            ["started"] = true,
            ["fullRebuild"] = fullRebuild
        };
    }

    /// <summary>Starts or cancels background thumbnail pre-warming across all indexed files.</summary>
    public static async Task<JObject> FastHistoryPrewarmThumbs(Session session, bool cancel = false)
    {
        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
        if (cancel)
        {
            index.CancelThumbnailPrewarm();
            return new JObject { ["prewarming"] = false };
        }
        index.StartThumbnailPrewarm();
        return new JObject { ["prewarming"] = true };
    }

    /// <summary>Returns full extracted EXIF, PNG, XMP, IPTC, and Swarm metadata for a single file.</summary>
    public static async Task<JObject> FastHistoryGetExif(Session session, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new JObject { ["error"] = "Missing path." };
        }
        string cleanRel = Uri.UnescapeDataString(path.Before('?')).Replace('\\', '/').Trim('/');
        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
        if (!index.TryGetRecord(cleanRel, out IndexedImageRecord rec))
        {
            string abs = index.ResolveAbsolutePath(cleanRel);
            if (!File.Exists(abs))
            {
                return new JObject { ["error"] = "File not found in index or on disk." };
            }
            string ext = cleanRel.AfterLast('.').ToLowerFast();
            ExtractedMediaMetadata extracted = ExifMetadataExtractor.Extract(abs, cleanRel, ext);
            if (HistoryIndexManager.GetMediaKind(ext) == "video")
            {
                Logs.Info($"[FastImageHistory] Video EXIF fallback check '{cleanRel}': rawLen={extracted.RawMetadata?.Length ?? 0}, ffmpeg='{Utilities.FfmegLocation.Value}', tagsLen={extracted.ExifTagsJson?.Length ?? 0}");
            }
            return new JObject
            {
                ["src"] = cleanRel,
                ["width"] = extracted.Width,
                ["height"] = extracted.Height,
                ["rawMetadata"] = extracted.RawMetadata,
                ["exifTags"] = ParseTagsSafe(extracted.ExifTagsJson)
            };
        }

        if (rec.NeedsReextraction())
        {
            rec = await index.EnsureMetadataEnrichedAsync(rec);
        }

        string clientMeta = rec.GetMetadataForClient();
        JObject parsedTags = ParseTagsSafe(rec.ExifTagsJson);
        if (rec.MediaKind == "video")
        {
            string abs = index.ResolveAbsolutePath(rec.RelPath);
            string baseNoExt = abs.BeforeLast('.');
            string rawPreview = string.IsNullOrEmpty(rec.RawMetadata) ? "<empty>" : (rec.RawMetadata.Length > 200 ? rec.RawMetadata[..200].Replace('\n', ' ') + "..." : rec.RawMetadata.Replace('\n', ' '));
            string tagKeys = string.Join(",", parsedTags.Properties().Select(p => p.Name).Take(20));
            Logs.Info($"[FastImageHistory] Video EXIF check '{rec.RelPath}': ver={rec.ExtractorVersion}/{IndexedImageRecord.CurrentExtractorVersion}, rawLen={rec.RawMetadata?.Length ?? 0}, clientLen={clientMeta?.Length ?? 0}, promptLen={rec.Prompt?.Length ?? 0}, ffmpeg='{Utilities.FfmegLocation.Value}', swarmJson={File.Exists(baseNoExt + ".swarm.json")}, fullSwarmJson={File.Exists(abs + ".swarm.json")}, json={File.Exists(baseNoExt + ".json")}, previewJpg={File.Exists(baseNoExt + ".swarmpreview.jpg")}, tags=[{tagKeys}], rawPreview={rawPreview}");
        }

        return new JObject
        {
            ["src"] = rec.RelPath,
            ["width"] = rec.Width,
            ["height"] = rec.Height,
            ["size"] = rec.FileSize,
            ["mtime"] = rec.FileTimeUtc,
            ["ctime"] = rec.CreatedTimeUtc,
            ["starred"] = rec.IsStarred,
            ["prompt"] = rec.Prompt,
            ["negativePrompt"] = rec.NegativePrompt,
            ["model"] = rec.Model,
            ["loras"] = rec.Loras,
            ["sampler"] = rec.Sampler,
            ["seed"] = rec.Seed,
            ["steps"] = rec.Steps,
            ["cfgScale"] = rec.CfgScale,
            ["rawMetadata"] = clientMeta,
            ["exifTags"] = parsedTags
        };
    }

    /// <summary>Moves one or more indexed media files and their companion sidecars to a target folder.</summary>
    public static async Task<JObject> FastHistoryMoveFiles(Session session, string[] paths, string targetFolder = "")
    {
        if (paths is null || paths.Length == 0)
        {
            return new JObject { ["error"] = "No file paths provided." };
        }
        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
        JArray moved = [];
        JArray errors = [];
        foreach (string p in paths)
        {
            (bool ok, string newRel, string err) = await index.MoveFileAsync(p, targetFolder);
            if (ok)
            {
                moved.Add(new JObject { ["from"] = p, ["to"] = newRel });
            }
            else if (!string.IsNullOrEmpty(err))
            {
                errors.Add(err);
            }
        }
        return new JObject
        {
            ["moved"] = moved,
            ["errors"] = errors,
            ["targetFolder"] = (targetFolder ?? "").Replace('\\', '/').Trim('/'),
            ["allFolders"] = new JArray(index.GetAllFoldersList())
        };
    }

    private static JObject ParseTagsSafe(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            return JObject.Parse(json);
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Dedicated WebSocket route pushing real-time filesystem and progress updates without API.CloseAsync shutdown errors.</summary>
    public static async Task HandleWatchWebSocket(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await context.YieldJsonOutput(null, 400, Utilities.ErrorObj("WebSocket request required.", "bad_request_method"));
            return;
        }

        WebSocket socket = null;
        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync();
            JObject input = await socket.ReceiveJson(TimeSpan.FromSeconds(30), 64 * 1024);
            string sessionId = input?["session_id"]?.ToString();
            if (string.IsNullOrWhiteSpace(sessionId) || !Program.Sessions.TryGetSession(sessionId, out Session session))
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendJson(Utilities.ErrorObj("Invalid session ID.", "invalid_session_id"), API.WebsocketTimeout);
                }
                return;
            }
            session.User.TickIsPresent();
            if (!session.User.HasPermission(Permissions.ViewImageHistory))
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendJson(Utilities.ErrorObj("You lack permissions for this route.", "bad_permissions"), API.WebsocketTimeout);
                }
                return;
            }

            RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(session.User);
            (Guid subId, ChannelReader<HistoryChangeNotice> reader) = index.Subscribe();
            using CancellationTokenSource wsCts = CancellationTokenSource.CreateLinkedTokenSource(Program.GlobalProgramCancel, context.RequestAborted);

            await socket.SendJson(new JObject
            {
                ["type"] = "hello",
                ["seq"] = index.ChangeSeq,
                ["totalIndexed"] = index.TotalIndexed,
                ["scanning"] = index.IsScanning,
                ["scanProcessed"] = index.ScanProcessed,
                ["scanTotal"] = index.ScanTotal,
                ["prewarming"] = index.IsPrewarming,
                ["prewarmDone"] = index.PrewarmDone,
                ["prewarmTotal"] = index.PrewarmTotal
            }, API.WebsocketTimeout);

            Task receiveTask = Task.Run(async () =>
            {
                byte[] buf = new byte[256];
                try
                {
                    while (socket.State == WebSocketState.Open && !wsCts.IsCancellationRequested)
                    {
                        WebSocketReceiveResult res = await socket.ReceiveAsync(buf, wsCts.Token);
                        if (res.MessageType == WebSocketMessageType.Close)
                        {
                            wsCts.Cancel();
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    wsCts.Cancel();
                }
            });

            try
            {
                while (socket.State == WebSocketState.Open && !wsCts.IsCancellationRequested)
                {
                    using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(wsCts.Token);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(25));
                    try
                    {
                        if (await reader.WaitToReadAsync(waitCts.Token))
                        {
                            while (reader.TryRead(out HistoryChangeNotice notice))
                            {
                                if (socket.State != WebSocketState.Open || wsCts.IsCancellationRequested)
                                {
                                    break;
                                }
                                JObject payload = new()
                                {
                                    ["type"] = notice.Type,
                                    ["seq"] = notice.Seq,
                                    ["totalIndexed"] = notice.TotalIndexed,
                                    ["foldersChanged"] = notice.FoldersChanged
                                };
                                if (notice.Added is not null) payload["added"] = new JArray(notice.Added);
                                if (notice.Updated is not null) payload["updated"] = new JArray(notice.Updated);
                                if (notice.Removed is not null) payload["removed"] = new JArray(notice.Removed);
                                if (notice.Progress is not null) payload["progress"] = notice.Progress;
                                await socket.SendJson(payload, API.WebsocketTimeout);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!wsCts.IsCancellationRequested)
                    {
                        if (socket.State == WebSocketState.Open)
                        {
                            await socket.SendJson(new JObject
                            {
                                ["type"] = "ping",
                                ["seq"] = index.ChangeSeq,
                                ["totalIndexed"] = index.TotalIndexed
                            }, API.WebsocketTimeout);
                        }
                    }
                }
            }
            catch (Exception)
            {
                wsCts.Cancel();
            }
            finally
            {
                index.Unsubscribe(subId);
                wsCts.Cancel();
                try { await receiveTask; } catch (Exception) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            if (!Program.GlobalProgramCancel.IsCancellationRequested)
            {
                Logs.Debug($"[FastImageHistory] WebSocket handler ended: {ex.Message}");
            }
        }
        finally
        {
            if (socket is not null && !Program.GlobalProgramCancel.IsCancellationRequested && (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived))
            {
                try
                {
                    using CancellationTokenSource closeCts = new(TimeSpan.FromSeconds(5));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closeCts.Token);
                }
                catch (Exception) { }
            }
        }
    }

    /// <summary>Serves cached thumbnails asynchronously over HTTP with full auth & path validation.</summary>
    public static async Task HandleThumbnailRequest(HttpContext context)
    {
        User user = WebServer.GetUserFor(context);
        if (user is null || !user.HasPermission(Permissions.ViewImageHistory))
        {
            await context.YieldJsonOutput(null, 401, Utilities.ErrorObj("unauthorized", "unauthorized"));
            return;
        }

        string rawReqPath = context.Request.Path.ToString();
        if (!rawReqPath.StartsWith("/FastHistoryThumb/", StringComparison.Ordinal))
        {
            await context.YieldJsonOutput(null, 400, Utilities.ErrorObj("invalid path", "bad_path"));
            return;
        }
        string path = Uri.UnescapeDataString(rawReqPath["/FastHistoryThumb/".Length..]).Replace('\\', '/');

        User targetUser = user;
        if (Program.ServerSettings.Paths.AppendUserNameToOutputPath)
        {
            (string forUser, string subPath) = path.BeforeAndAfter('/');
            if (string.IsNullOrEmpty(forUser) || string.IsNullOrEmpty(subPath))
            {
                await context.YieldJsonOutput(null, 400, Utilities.ErrorObj("bad path", "bad_path"));
                return;
            }
            if (forUser != user.UserID)
            {
                if (!user.HasPermission(Permissions.ViewOthersOutputs))
                {
                    await context.YieldJsonOutput(null, 403, Utilities.ErrorObj("unauthorized", "unauthorized"));
                    return;
                }
                targetUser = Program.Sessions.GetUser(forUser);
                if (targetUser is null)
                {
                    await context.YieldJsonOutput(null, 404, Utilities.ErrorObj("unknown user", "bad_user"));
                    return;
                }
            }
            path = subPath;
        }

        string root = HistoryIndexManager.GetUserRootPath(targetUser);
        (string checkedPath, string consoleError, string userError) = WebServer.CheckFilePath(root, path);
        if (consoleError is not null)
        {
            Logs.Error(consoleError);
            await context.YieldJsonOutput(null, 400, Utilities.ErrorObj(userError, "bad_path"));
            return;
        }

        string realFullPath = UserImageHistoryHelper.GetRealPathFor(targetUser, checkedPath, root: root);
        string cleanRel = path.Trim('/');
        bool noAnim = context.Request.Query.TryGetValue("noanim", out StringValues noAnimVal) && $"{noAnimVal}" == "true";

        RootHistoryIndex index = HistoryIndexManager.GetOrCreateForUser(targetUser);
        string currentStamp;
        string existingBuiltStamp = null;
        string ext = cleanRel.AfterLast('.').ToLowerFast();

        if (index.TryGetRecord(cleanRel, out IndexedImageRecord rec))
        {
            currentStamp = rec.CurrentStamp;
            existingBuiltStamp = rec.ThumbStamp;
        }
        else if (File.Exists(realFullPath))
        {
            FileInfo fi = new(realFullPath);
            long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            currentStamp = $"{mtime}_{fi.Length}";
        }
        else
        {
            await context.YieldJsonOutput(null, 404, Utilities.ErrorObj("404, file not found.", "file_not_found"));
            return;
        }

        ThumbResult? result = await index.Thumbnails.GetOrCreateThumbnailAsync(
            sourceFullPath: realFullPath,
            relPath: cleanRel,
            ext: ext,
            currentStamp: currentStamp,
            existingBuiltStamp: existingBuiltStamp,
            noAnim: noAnim,
            onStampUpdated: newStamp => index.UpdateThumbStamp(cleanRel, newStamp),
            cancel: context.RequestAborted);

        if (result is null || !File.Exists(result.Value.FilePath))
        {
            // Fallback to original file if format isn't thumbnailable (e.g. svg/other) or ffmpeg missing
            if (!File.Exists(realFullPath))
            {
                await context.YieldJsonOutput(null, 404, Utilities.ErrorObj("404, file not found.", "file_not_found"));
                return;
            }
            byte[] fallbackBytes = await File.ReadAllBytesAsync(realFullPath, context.RequestAborted);
            context.Response.Headers.CacheControl = $"private, max-age={Program.ServerSettings.Network.OutputCacheSeconds}";
            await Results.Bytes(fallbackBytes, Utilities.GuessContentType(realFullPath)).ExecuteAsync(context);
            return;
        }

        string etag = $"\"fh-{currentStamp}-{(noAnim ? "s" : "a")}\"";
        if (context.Request.Headers.IfNoneMatch.Contains(etag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        byte[] bytes = await File.ReadAllBytesAsync(result.Value.FilePath, context.RequestAborted);
        context.Response.Headers.ETag = etag;
        context.Response.Headers.CacheControl = context.Request.Query.ContainsKey("v")
            ? "private, max-age=31536000, immutable"
            : $"private, max-age={Program.ServerSettings.Network.OutputCacheSeconds}";
        await Results.Bytes(bytes, result.Value.ContentType).ExecuteAsync(context);
    }
}
