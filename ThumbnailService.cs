using FreneticUtilities.FreneticExtensions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;
using System.IO;
using System.Security.Cryptography;
using ISImage = SixLabors.ImageSharp.Image;
using ISImage32 = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;
using ISImageFrame32 = SixLabors.ImageSharp.ImageFrame<SixLabors.ImageSharp.PixelFormats.Rgba32>;

namespace FastImageHistoryExtension;

/// <summary>Result of fetching or generating a cached thumbnail.</summary>
public readonly record struct ThumbResult(string FilePath, string ContentType);

/// <summary>High-performance disk-cached thumbnail generator with no item limit and priority scheduling.</summary>
public class ThumbnailService
{
    public const int MaxThumbEdge = 280;

    private static readonly WebpEncoder StaticThumbEncoder = new()
    {
        FileFormat = WebpFileFormatType.Lossy,
        Quality = 80
    };

    private static readonly WebpEncoder AnimThumbEncoder = new()
    {
        FileFormat = WebpFileFormatType.Lossy,
        Quality = 65
    };

    private static readonly HashSet<string> ImageExts =
    [
        "png", "jpg", "jpeg", "webp", "gif", "bmp", "tiff", "tif", "tga", "qoi", "pbm"
    ];

    private static readonly HashSet<string> AnimatedExts = ["gif", "webp"];

    private static readonly HashSet<string> VideoExts = ["mp4", "webm", "mov", "mkv", "avi"];

    private readonly string _thumbsDir;
    private readonly SemaphoreSlim _workerSem;
    private readonly ConcurrentDictionary<string, Task<bool>> _inFlight = new();
    private int _activeOnDemand = 0;

    public ThumbnailService(string cacheRootDir)
    {
        _thumbsDir = Path.Combine(cacheRootDir, "thumbs");
        Directory.CreateDirectory(_thumbsDir);
        int workers = Math.Max(2, Math.Min(8, Environment.ProcessorCount / 2));
        _workerSem = new SemaphoreSlim(workers, workers);
    }

    public static bool IsThumbnailableExtension(string ext)
    {
        return ImageExts.Contains(ext) || VideoExts.Contains(ext);
    }

    public bool HasActiveOnDemand => Volatile.Read(ref _activeOnDemand) > 0;

    private (string StaticPath, string AnimPath) GetThumbPaths(string relPath)
    {
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(relPath));
        string hex = Convert.ToHexString(hashBytes).ToLowerFast();
        string shardDir = Path.Combine(_thumbsDir, hex[..2]);
        string basePath = Path.Combine(shardDir, hex);
        return (basePath + ".webp", basePath + ".anim.webp");
    }

    public bool IsThumbCached(string relPath, string expectedStamp)
    {
        (string staticPath, _) = GetThumbPaths(relPath);
        return !string.IsNullOrEmpty(expectedStamp) && File.Exists(staticPath);
    }

    /// <summary>Deletes any cached thumbnail files for a relative path.</summary>
    public void DeleteThumb(string relPath)
    {
        try
        {
            (string staticPath, string animPath) = GetThumbPaths(relPath);
            if (File.Exists(staticPath))
            {
                File.Delete(staticPath);
            }
            if (File.Exists(animPath))
            {
                File.Delete(animPath);
            }
        }
        catch (Exception) { }
    }

    /// <summary>Gets cached thumbnail path or generates it on demand with priority over background pre-warming.</summary>
    public async Task<ThumbResult?> GetOrCreateThumbnailAsync(
        string sourceFullPath,
        string relPath,
        string ext,
        string currentStamp,
        string existingBuiltStamp,
        bool noAnim,
        Action<string> onStampUpdated,
        CancellationToken cancel = default)
    {
        if (!IsThumbnailableExtension(ext) || !File.Exists(sourceFullPath))
        {
            return null;
        }

        (string staticPath, string animPath) = GetThumbPaths(relPath);
        bool stampMatches = !string.IsNullOrEmpty(currentStamp) && currentStamp == existingBuiltStamp;

        if (stampMatches)
        {
            if (!noAnim && File.Exists(animPath))
            {
                return new ThumbResult(animPath, "image/webp");
            }
            if (File.Exists(staticPath))
            {
                return new ThumbResult(staticPath, "image/webp");
            }
        }

        Interlocked.Increment(ref _activeOnDemand);
        try
        {
            bool ok = await EnsureGeneratedAsync(sourceFullPath, relPath, ext, currentStamp, onStampUpdated, isBackground: false, cancel);
            if (!ok)
            {
                return null;
            }
            if (!noAnim && File.Exists(animPath))
            {
                return new ThumbResult(animPath, "image/webp");
            }
            if (File.Exists(staticPath))
            {
                return new ThumbResult(staticPath, "image/webp");
            }
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _activeOnDemand);
        }
    }

    /// <summary>Ensures a thumbnail exists on disk for the given file, deduplicating concurrent requests.</summary>
    public Task<bool> EnsureGeneratedAsync(
        string sourceFullPath,
        string relPath,
        string ext,
        string currentStamp,
        Action<string> onStampUpdated,
        bool isBackground,
        CancellationToken cancel = default)
    {
        if (!IsThumbnailableExtension(ext))
        {
            return Task.FromResult(false);
        }

        string flightKey = $"{relPath}|{currentStamp}";
        return _inFlight.GetOrAdd(flightKey, _ => GenerateInternalAsync(flightKey, sourceFullPath, relPath, ext, currentStamp, onStampUpdated, isBackground, cancel));
    }

    private async Task<bool> GenerateInternalAsync(
        string flightKey,
        string sourceFullPath,
        string relPath,
        string ext,
        string currentStamp,
        Action<string> onStampUpdated,
        bool isBackground,
        CancellationToken cancel)
    {
        try
        {
            if (isBackground)
            {
                while (HasActiveOnDemand && !cancel.IsCancellationRequested)
                {
                    await Task.Delay(50, cancel);
                }
            }

            await _workerSem.WaitAsync(cancel);
            try
            {
                if (cancel.IsCancellationRequested || !File.Exists(sourceFullPath))
                {
                    return false;
                }

                (string staticPath, string animPath) = GetThumbPaths(relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(staticPath)!);

                bool generated = false;
                if (ImageExts.Contains(ext))
                {
                    generated = await GenerateImageThumbAsync(sourceFullPath, ext, staticPath, animPath, cancel);
                }
                else if (VideoExts.Contains(ext))
                {
                    generated = await GenerateVideoThumbAsync(sourceFullPath, staticPath, animPath, cancel);
                }

                if (generated)
                {
                    onStampUpdated?.Invoke(currentStamp);
                }
                return generated;
            }
            finally
            {
                _workerSem.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logs.Debug($"[FastImageHistory] Thumbnail generation error for '{relPath}': {ex.Message}");
            return false;
        }
        finally
        {
            _inFlight.TryRemove(flightKey, out _);
        }
    }

    private static async Task<bool> GenerateImageThumbAsync(string sourceFullPath, string ext, string staticPath, string animPath, CancellationToken cancel)
    {
        byte[] sourceBytes = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                sourceBytes = await File.ReadAllBytesAsync(sourceFullPath, cancel);
                break;
            }
            catch (IOException) when (attempt < 2)
            {
                await Task.Delay(120, cancel);
            }
        }
        if (sourceBytes is null || sourceBytes.Length == 0)
        {
            return false;
        }

        using ISImage img = ISImage.Load(sourceBytes);
        bool isAnimated = AnimatedExts.Contains(ext) && img.Frames.Count > 1;

        if (!isAnimated)
        {
            img.Mutate(x =>
            {
                x.AutoOrient();
                if (img.Width > MaxThumbEdge || img.Height > MaxThumbEdge)
                {
                    x.Resize(new ResizeOptions
                    {
                        Size = new Size(MaxThumbEdge, MaxThumbEdge),
                        Mode = ResizeMode.Max,
                        Sampler = KnownResamplers.Triangle
                    });
                }
            });
            img.Metadata.ExifProfile = null;
            img.Metadata.XmpProfile = null;
            img.Metadata.IptcProfile = null;

            string tempStatic = staticPath + $".tmp.{Guid.NewGuid():N}";
            await img.SaveAsWebpAsync(tempStatic, StaticThumbEncoder, cancel);
            File.Move(tempStatic, staticPath, overwrite: true);
            if (File.Exists(animPath))
            {
                File.Delete(animPath);
            }
            return true;
        }

        // Multi-frame GIF / animated WebP: build static first-frame + animated WebP thumb
        using (ISImage firstFrame = img.Frames.CloneFrame(0))
        {
            if (firstFrame.Width > MaxThumbEdge || firstFrame.Height > MaxThumbEdge)
            {
                firstFrame.Mutate(x => x.Resize(new ResizeOptions
                {
                    Size = new Size(MaxThumbEdge, MaxThumbEdge),
                    Mode = ResizeMode.Max,
                    Sampler = KnownResamplers.Triangle
                }));
            }
            string tempStatic = staticPath + $".tmp.{Guid.NewGuid():N}";
            await firstFrame.SaveAsWebpAsync(tempStatic, StaticThumbEncoder, cancel);
            File.Move(tempStatic, staticPath, overwrite: true);
        }

        try
        {
            using ISImage32 oldImage = img.CloneAs<Rgba32>();
            int targetWidth = oldImage.Width;
            int targetHeight = oldImage.Height;
            if (targetWidth > MaxThumbEdge || targetHeight > MaxThumbEdge)
            {
                float scale = (float)MaxThumbEdge / Math.Max(targetWidth, targetHeight);
                targetWidth = Math.Max(1, (int)Math.Round(targetWidth * scale));
                targetHeight = Math.Max(1, (int)Math.Round(targetHeight * scale));
            }
            using ISImage32 newAnim = new(targetWidth, targetHeight);
            int timeTotal = 0;
            int timeAccum = 166;
            for (int i = 0; i < oldImage.Frames.Count; i++)
            {
                ISImageFrame32 frame = oldImage.Frames[i];
                int timeMs = ext == "webp"
                    ? (int)frame.Metadata.GetWebpMetadata().FrameDelay
                    : frame.Metadata.GetGifMetadata().FrameDelay * 10;
                if (timeMs <= 0)
                {
                    timeMs = 100;
                }
                timeTotal += timeMs;
                timeAccum += timeMs;
                if (timeAccum > 99)
                {
                    if (frame.Width != targetWidth || frame.Height != targetHeight)
                    {
                        using ISImage32 frameImg = new(frame.Width, frame.Height);
                        frameImg.Frames.AddFrame(frame);
                        frameImg.Frames.RemoveFrame(0);
                        frameImg.Mutate(m => m.Resize(targetWidth, targetHeight, KnownResamplers.Triangle));
                        frame = frameImg.Frames[0];
                        frame.Metadata.GetWebpMetadata().FrameDelay = (uint)timeAccum;
                        newAnim.Frames.AddFrame(frame);
                    }
                    else
                    {
                        frame.Metadata.GetWebpMetadata().FrameDelay = (uint)timeAccum;
                        newAnim.Frames.AddFrame(frame);
                    }
                    timeAccum = 0;
                }
                if (timeTotal > 5000)
                {
                    break;
                }
            }
            if (newAnim.Frames.Count > 1)
            {
                newAnim.Frames.RemoveFrame(0);
                newAnim.Metadata.GetWebpMetadata().RepeatCount = 0;
                string tempAnim = animPath + $".tmp.{Guid.NewGuid():N}";
                await newAnim.SaveAsWebpAsync(tempAnim, AnimThumbEncoder, cancel);
                File.Move(tempAnim, animPath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Logs.Debug($"[FastImageHistory] Animated thumb fallback to static for '{sourceFullPath}': {ex.Message}");
        }

        return true;
    }

    private static async Task<bool> GenerateVideoThumbAsync(string sourceFullPath, string staticPath, string animPath, CancellationToken cancel)
    {
        // Reuse existing Swarm preview files if present to skip ffmpeg overhead
        string baseNoExt = sourceFullPath.BeforeLast('.');
        string existingJpg = baseNoExt + ".swarmpreview.jpg";
        if (File.Exists(existingJpg))
        {
            try
            {
                byte[] jpgBytes = await File.ReadAllBytesAsync(existingJpg, cancel);
                using ISImage img = ISImage.Load(jpgBytes);
                if (img.Width > MaxThumbEdge || img.Height > MaxThumbEdge)
                {
                    img.Mutate(x => x.Resize(new ResizeOptions
                    {
                        Size = new Size(MaxThumbEdge, MaxThumbEdge),
                        Mode = ResizeMode.Max,
                        Sampler = KnownResamplers.Triangle
                    }));
                }
                string tempStatic = staticPath + $".tmp.{Guid.NewGuid():N}";
                await img.SaveAsWebpAsync(tempStatic, StaticThumbEncoder, cancel);
                File.Move(tempStatic, staticPath, overwrite: true);

                string existingAnim = baseNoExt + ".swarmpreview.webp";
                if (Program.ServerSettings.UI.AllowAnimatedPreviews && File.Exists(existingAnim))
                {
                    byte[] animBytes = await File.ReadAllBytesAsync(existingAnim, cancel);
                    string tempAnim = animPath + $".tmp.{Guid.NewGuid():N}";
                    await File.WriteAllBytesAsync(tempAnim, animBytes, cancel);
                    File.Move(tempAnim, animPath, overwrite: true);
                }
                return true;
            }
            catch (Exception) { }
        }

        string ffmpeg = Utilities.FfmegLocation.Value;
        if (string.IsNullOrWhiteSpace(ffmpeg))
        {
            return false;
        }

        string tempStaticOut = staticPath + $".tmp.{Guid.NewGuid():N}.webp";
        string tempAnimOut = animPath + $".tmp.{Guid.NewGuid():N}.webp";
        await UserImageHistoryHelper.FfmpegLock.WaitAsync(cancel);
        try
        {
            await Utilities.QuickRunProcess(ffmpeg,
            [
                "-y", "-i", sourceFullPath,
                "-vf", $"select=eq(n\\,0),scale='min({MaxThumbEdge},iw)':'min({MaxThumbEdge},ih)':force_original_aspect_ratio=decrease",
                "-vframes", "1", "-c:v", "libwebp", "-q:v", "80",
                tempStaticOut
            ]);
            if (File.Exists(tempStaticOut) && new FileInfo(tempStaticOut).Length > 0)
            {
                File.Move(tempStaticOut, staticPath, overwrite: true);
            }
            else
            {
                return false;
            }

            if (Program.ServerSettings.UI.AllowAnimatedPreviews)
            {
                await Utilities.QuickRunProcess(ffmpeg,
                [
                    "-y", "-i", sourceFullPath,
                    "-vcodec", "libwebp",
                    "-filter:v", $"fps=fps=6,scale='min({MaxThumbEdge},iw)':'min({MaxThumbEdge},ih)':force_original_aspect_ratio=decrease",
                    "-lossless", "0", "-compression_level", "2", "-q:v", "60",
                    "-loop", "0", "-preset", "picture", "-an", "-t", "5",
                    tempAnimOut
                ]);
                if (File.Exists(tempAnimOut) && new FileInfo(tempAnimOut).Length > 0)
                {
                    File.Move(tempAnimOut, animPath, overwrite: true);
                }
            }
            return true;
        }
        finally
        {
            UserImageHistoryHelper.FfmpegLock.Release();
            try { if (File.Exists(tempStaticOut)) File.Delete(tempStaticOut); } catch (Exception) { }
            try { if (File.Exists(tempAnimOut)) File.Delete(tempAnimOut); } catch (Exception) { }
        }
    }

    public (int ThumbFileCount, long TotalBytes) GetCacheStats()
    {
        int count = 0;
        long bytes = 0;
        try
        {
            if (!Directory.Exists(_thumbsDir))
            {
                return (0, 0);
            }
            foreach (FileInfo fi in new DirectoryInfo(_thumbsDir).EnumerateFiles("*.webp", SearchOption.AllDirectories))
            {
                count++;
                bytes += fi.Length;
            }
        }
        catch (Exception) { }
        return (count, bytes);
    }
}
