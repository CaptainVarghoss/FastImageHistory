using ATL;
using FreneticUtilities.FreneticExtensions;
using ImageMagick;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using System.Buffers.Binary;
using System.IO;
using System.Text.RegularExpressions;

namespace FastImageHistoryExtension;

/// <summary>Extracted metadata and searchable EXIF/PNG/XMP/IPTC fields for a media file.</summary>
public class ExtractedMediaMetadata
{
    public int Width { get; set; }
    public int Height { get; set; }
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
}

/// <summary>Fast zero-pixel-decode EXIF, PNG chunk, XMP, IPTC, and SwarmUI metadata extractor.</summary>
public static class ExifMetadataExtractor
{
    private static readonly HashSet<string> ImageIdentifiableExtensions =
    [
        "png", "jpg", "jpeg", "webp", "gif", "bmp", "tiff", "tif", "tga", "qoi", "pbm"
    ];

    private static readonly HashSet<string> Mp4ContainerExtensions =
    [
        "mp4", "mov", "m4v"
    ];

    private static readonly HashSet<string> AudioExtensions =
    [
        "mp3", "aac", "wav", "flac", "ogg"
    ];

    private static readonly HashSet<string> SkippedAttributePrefixes =
    [
        "date:", "png:ihdr", "png:chrm", "png:gama", "png:phys", "png:srgb", "png:time", "png:text", "icc:"
    ];

    private static readonly Regex XmlTagRegex = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new("\\s+", RegexOptions.Compiled);

    /// <summary>Extracts metadata and EXIF search fields from a file without decoding pixel buffers.</summary>
    public static ExtractedMediaMetadata Extract(string filePath, string relPath, string ext, bool? hasJsonSidecar = null, bool? hasTxtSidecar = null)
    {
        ExtractedMediaMetadata result = new();
        Dictionary<string, string> exifTags = new(StringComparer.OrdinalIgnoreCase);
        StringBuilder searchBuilder = new(512);
        searchBuilder.Append(relPath.ToLowerFast()).Append(' ');

        string pathNoExt = filePath.BeforeLast('.');
        string sidecarJsonPath = pathNoExt + ".swarm.json";
        string altFullSidecarJsonPath = filePath + ".swarm.json";
        string plainJsonSidecarPath = pathNoExt + ".json";
        string sidecarRaw = null;
        string foundJsonPath = null;
        if (hasJsonSidecar != false)
        {
            if (File.Exists(sidecarJsonPath))
            {
                foundJsonPath = sidecarJsonPath;
            }
            else if (File.Exists(altFullSidecarJsonPath))
            {
                foundJsonPath = altFullSidecarJsonPath;
            }
            else if (File.Exists(plainJsonSidecarPath))
            {
                foundJsonPath = plainJsonSidecarPath;
            }
        }
        if (foundJsonPath is not null)
        {
            try
            {
                sidecarRaw = File.ReadAllText(foundJsonPath, Encoding.UTF8);
                if (!string.IsNullOrWhiteSpace(sidecarRaw))
                {
                    result.RawMetadata = sidecarRaw;
                    exifTags["SwarmSidecar"] = TruncateForDisplay(sidecarRaw, 16384);
                    searchBuilder.Append(sidecarRaw.ToLowerFast()).Append(' ');
                }
            }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] Failed reading sidecar '{foundJsonPath}': {ex.Message}");
            }
        }

        string embeddedMeta = null;
        if (ImageIdentifiableExtensions.Contains(ext))
        {
            try
            {
                using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using MagickImage img = new();
                img.Ping(fs);
                if (img.Width > 0 && img.Height > 0)
                {
                    result.Width = (int)img.Width;
                    result.Height = (int)img.Height;
                    exifTags["Dimensions"] = $"{img.Width}x{img.Height}";
                }
                embeddedMeta = ReadImageMetadata(img, exifTags, searchBuilder);
            }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] MagickImage.Ping failed for '{filePath}': {ex.Message}");
            }
        }
        else if (Mp4ContainerExtensions.Contains(ext) || ext is "webm" or "mkv" or "avi" || AudioExtensions.Contains(ext))
        {
            try
            {
                embeddedMeta = ReadAtlMetadata(filePath, result, exifTags, searchBuilder);
            }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] ATL metadata read failed for '{filePath}': {ex.Message}");
            }
            if (Mp4ContainerExtensions.Contains(ext))
            {
                try
                {
                    string mp4Meta = ReadMp4Metadata(filePath, result, exifTags, searchBuilder);
                    if (string.IsNullOrWhiteSpace(embeddedMeta) && !string.IsNullOrWhiteSpace(mp4Meta))
                    {
                        embeddedMeta = mp4Meta;
                    }
                }
                catch (Exception ex)
                {
                    Logs.Warning($"[FastImageHistory] MP4 metadata read failed for '{filePath}': {ex.Message}");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(result.RawMetadata) && string.IsNullOrWhiteSpace(embeddedMeta)
            && (Mp4ContainerExtensions.Contains(ext) || ext is "webm" or "mkv" or "avi"))
        {
            try
            {
                embeddedMeta = ReadFfmpegMetadataFallback(filePath, result, exifTags, searchBuilder);
            }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] ffmpeg/ffprobe metadata read failed for '{filePath}': {ex.Message}");
            }
            if (string.IsNullOrWhiteSpace(embeddedMeta))
            {
                foreach (string previewCandidate in new[] { pathNoExt + ".swarmpreview.jpg", pathNoExt + ".swarmpreview.webp", pathNoExt + ".png" })
                {
                    if (!File.Exists(previewCandidate))
                    {
                        continue;
                    }
                    try
                    {
                        using FileStream fs = new(previewCandidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using MagickImage pImg = new();
                        pImg.Ping(fs);
                        Dictionary<string, string> companionTags = new(StringComparer.OrdinalIgnoreCase);
                        string candidateMeta = ReadImageMetadata(pImg, companionTags, searchBuilder);
                        if (!string.IsNullOrWhiteSpace(candidateMeta))
                        {
                            embeddedMeta = candidateMeta;
                            foreach ((string ck, string cv) in companionTags)
                            {
                                AddTag(exifTags, searchBuilder, ck, cv);
                            }
                            break;
                        }
                    }
                    catch (Exception) { }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(result.RawMetadata) && !string.IsNullOrWhiteSpace(embeddedMeta))
        {
            result.RawMetadata = embeddedMeta;
        }

        string txtSidecarPath = pathNoExt + ".txt";
        if (string.IsNullOrWhiteSpace(result.RawMetadata) && (hasTxtSidecar ?? File.Exists(txtSidecarPath)))
        {
            try
            {
                string txt = File.ReadAllText(txtSidecarPath, Encoding.UTF8);
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    result.RawMetadata = txt;
                    exifTags["TextSidecar"] = TruncateForDisplay(txt, 16384);
                    searchBuilder.Append(txt.ToLowerFast()).Append(' ');
                }
            }
            catch (Exception ex)
            {
                Logs.Debug($"[FastImageHistory] Failed reading text sidecar '{txtSidecarPath}': {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(result.RawMetadata))
        {
            result.RawMetadata = BuildFallbackRawMetadata(exifTags);
        }

        ParseStructuredFields(result);

        if (exifTags.Count > 0)
        {
            result.ExifTagsJson = JsonConvert.SerializeObject(exifTags);
        }
        result.ExifSearchText = searchBuilder.ToString();
        return result;
    }

    private static string BuildFallbackRawMetadata(Dictionary<string, string> exifTags)
    {
        if (exifTags.Count == 0)
        {
            return null;
        }
        JObject obj = [];
        foreach ((string k, string v) in exifTags)
        {
            if (string.IsNullOrWhiteSpace(v) || k.Equals("Dimensions", StringComparison.OrdinalIgnoreCase) || k.Equals("Video:Duration", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string cleanKey = k.Contains(':') ? k.After(':') : k;
            obj[cleanKey] ??= v;
        }
        return obj.Count > 0 ? obj.ToString(Formatting.None) : null;
    }

    private static string ReadImageMetadata(MagickImage img, Dictionary<string, string> exifTags, StringBuilder searchBuilder)
    {
        string primarySwarmMeta = null;
        string comfyPromptChunk = null;
        string comfyWorkflowChunk = null;
        Dictionary<string, string> extraPngChunks = new(StringComparer.OrdinalIgnoreCase);

        // 1. PNG Text Chunks & GIF Comments via ImageMagick attributes
        foreach (string rawAttr in img.AttributeNames)
        {
            if (string.IsNullOrWhiteSpace(rawAttr))
            {
                continue;
            }
            string attrLower = rawAttr.ToLowerFast();
            bool skip = false;
            foreach (string prefix in SkippedAttributePrefixes)
            {
                if (attrLower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    skip = true;
                    break;
                }
            }
            if (skip)
            {
                continue;
            }
            string val = img.GetAttribute(rawAttr)?.Trim();
            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }
            if (attrLower == "comment" || attrLower == "gif:comment")
            {
                AddTag(exifTags, searchBuilder, "GIF:Comments", val);
                primarySwarmMeta ??= val;
                continue;
            }
            string kw = attrLower.StartsWith("png:", StringComparison.Ordinal) ? rawAttr[4..].Trim() : rawAttr.Trim();
            if (kw.Equals("parameters", StringComparison.OrdinalIgnoreCase))
            {
                primarySwarmMeta ??= val;
            }
            else if (kw.Equals("prompt", StringComparison.OrdinalIgnoreCase))
            {
                comfyPromptChunk ??= val;
            }
            else if (kw.Equals("workflow", StringComparison.OrdinalIgnoreCase))
            {
                comfyWorkflowChunk ??= val;
            }
            else
            {
                extraPngChunks[kw] = val;
            }
            AddTag(exifTags, searchBuilder, $"PNG:{kw}", val);
        }

        if (primarySwarmMeta is null && (comfyPromptChunk is not null || comfyWorkflowChunk is not null))
        {
            if (comfyPromptChunk is not null && comfyWorkflowChunk is not null)
            {
                JObject combined = [];
                try { combined["prompt"] = JToken.Parse(comfyPromptChunk); } catch { combined["prompt"] = comfyPromptChunk; }
                try { combined["workflow"] = JToken.Parse(comfyWorkflowChunk); } catch { combined["workflow"] = comfyWorkflowChunk; }
                primarySwarmMeta = combined.ToString(Formatting.None);
            }
            else if (comfyPromptChunk is not null)
            {
                primarySwarmMeta = comfyPromptChunk;
            }
            else
            {
                primarySwarmMeta = comfyWorkflowChunk;
            }
        }
        else if (primarySwarmMeta is null && extraPngChunks.Count > 0)
        {
            primarySwarmMeta = extraPngChunks.Count == 1 ? extraPngChunks.Values.First() : JsonConvert.SerializeObject(extraPngChunks);
        }

        // 2. EXIF Profile
        IExifProfile exif = img.GetExifProfile();
        if (exif?.Values is not null)
        {
            byte[] profileData = exif.ToByteArray();
            string exifModel = null;
            string exifUserComment = null;
            foreach (IExifValue val in exif.Values)
            {
                string tagName = val.Tag.ToString();
                string strVal = FormatExifValue(val, profileData);
                if (string.IsNullOrWhiteSpace(strVal))
                {
                    continue;
                }
                if (val.Tag == ExifTag.Model)
                {
                    exifModel = strVal;
                }
                else if (val.Tag == ExifTag.UserComment)
                {
                    exifUserComment = strVal;
                }
                AddTag(exifTags, searchBuilder, tagName, strVal);
            }
            primarySwarmMeta ??= exifUserComment ?? exifModel;
        }

        // 3. IPTC Profile
        IIptcProfile iptc = img.GetIptcProfile();
        if (iptc?.Values is not null)
        {
            Dictionary<string, List<string>> grouped = new(StringComparer.OrdinalIgnoreCase);
            foreach (IIptcValue item in iptc.Values)
            {
                if (string.IsNullOrWhiteSpace(item.Value))
                {
                    continue;
                }
                string key = $"IPTC:{item.Tag}";
                if (!grouped.TryGetValue(key, out List<string> list))
                {
                    list = [];
                    grouped[key] = list;
                }
                list.Add(item.Value.Trim());
            }
            foreach ((string key, List<string> list) in grouped)
            {
                AddTag(exifTags, searchBuilder, key, string.Join(", ", list));
            }
        }

        // 4. XMP Profile
        byte[] xmpBytes = img.GetXmpProfile()?.ToByteArray() ?? img.GetProfile("xmp")?.ToByteArray();
        if (xmpBytes is not null && xmpBytes.Length > 0 && xmpBytes.Length <= 512 * 1024)
        {
            try
            {
                string xml = Encoding.UTF8.GetString(xmpBytes).Trim('\0', ' ', '\r', '\n');
                if (!string.IsNullOrWhiteSpace(xml))
                {
                    string textOnly = WhitespaceRegex.Replace(XmlTagRegex.Replace(xml, " "), " ").Trim();
                    if (!string.IsNullOrWhiteSpace(textOnly))
                    {
                        AddTag(exifTags, searchBuilder, "XMP", textOnly);
                    }
                    searchBuilder.Append(xml.ToLowerFast()).Append(' ');
                }
            }
            catch (Exception) { }
        }

        return primarySwarmMeta;
    }

    private static string ReadAtlMetadata(string filePath, ExtractedMediaMetadata result, Dictionary<string, string> exifTags, StringBuilder searchBuilder)
    {
        using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Track track = new(fs);
        Dictionary<string, string> atlTags = new(StringComparer.OrdinalIgnoreCase);

        void AddAtl(string key, string val)
        {
            if (string.IsNullOrWhiteSpace(val))
            {
                return;
            }
            string clean = val.Trim('\0', ' ');
            if (string.IsNullOrWhiteSpace(clean))
            {
                return;
            }
            atlTags[key] = clean;
            AddTag(exifTags, searchBuilder, $"ATL:{key}", clean);
        }

        AddAtl("Comment", track.Comment);
        AddAtl("Description", track.Description);
        AddAtl("Title", track.Title);
        AddAtl("Artist", track.Artist);
        AddAtl("Album", track.Album);
        AddAtl("Genre", track.Genre);
        AddAtl("Copyright", track.Copyright);
        if (track.Duration > 0 && !exifTags.ContainsKey("Video:Duration"))
        {
            AddTag(exifTags, searchBuilder, "Video:Duration", $"{track.Duration}s");
        }
        if (track.AdditionalFields is not null)
        {
            foreach ((string k, string v) in track.AdditionalFields)
            {
                AddAtl(k, v);
            }
        }
        return PickPrimaryVideoMetadata(atlTags);
    }

    private static string ReadMp4Metadata(string filePath, ExtractedMediaMetadata result, Dictionary<string, string> exifTags, StringBuilder searchBuilder)
    {
        using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;
        string primaryMeta = null;
        Dictionary<string, string> mp4Tags = new(StringComparer.OrdinalIgnoreCase);
        List<string> mdtaKeys = [];

        void ReadContainerBoxes(long endPos, int depth)
        {
            if (depth > 8)
            {
                return;
            }
            byte[] hdr = new byte[16];
            while (fs.Position + 8 <= endPos)
            {
                long boxStart = fs.Position;
                if (fs.Read(hdr, 0, 8) < 8)
                {
                    break;
                }
                uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
                string boxType = Encoding.Latin1.GetString(hdr, 4, 4);
                long headerSize = 8;
                long boxSize = size32;
                if (size32 == 1)
                {
                    if (fs.Read(hdr, 8, 8) < 8)
                    {
                        break;
                    }
                    boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8, 8));
                    headerSize = 16;
                }
                else if (size32 == 0)
                {
                    boxSize = endPos - boxStart;
                }
                if (boxSize < headerSize)
                {
                    break;
                }
                long boxEnd = Math.Min(endPos, boxStart + boxSize);
                long payloadLen = boxEnd - (boxStart + headerSize);

                if (boxType is "moov" or "trak" or "udta")
                {
                    ReadContainerBoxes(boxEnd, depth + 1);
                }
                else if (boxType == "meta" && payloadLen >= 4)
                {
                    // 'meta' is a FullBox (4-byte version+flags) before child boxes, though QuickTime sometimes omits flags; check first child header
                    mdtaKeys.Clear();
                    long savePos = fs.Position;
                    byte[] probe = new byte[8];
                    if (fs.Read(probe, 0, 8) == 8)
                    {
                        string probeType = Encoding.Latin1.GetString(probe, 4, 4);
                        if (probeType is "hdlr" or "ilst" or "keys")
                        {
                            fs.Position = savePos;
                        }
                        else
                        {
                            fs.Position = savePos + 4;
                        }
                        ReadContainerBoxes(boxEnd, depth + 1);
                    }
                }
                else if (boxType == "keys" && payloadLen >= 8 && payloadLen <= 1024 * 1024)
                {
                    byte[] buf = new byte[payloadLen];
                    if (fs.Read(buf, 0, buf.Length) == buf.Length)
                    {
                        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4, 4));
                        int pos = 8;
                        for (uint i = 0; i < entryCount && pos + 8 <= buf.Length; i++)
                        {
                            uint kSize = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos, 4));
                            if (kSize < 8 || pos + kSize > buf.Length)
                            {
                                break;
                            }
                            string kName = Encoding.UTF8.GetString(buf, pos + 8, (int)kSize - 8).Trim('\0', ' ');
                            mdtaKeys.Add(kName);
                            pos += (int)kSize;
                        }
                    }
                }
                else if (boxType == "ilst")
                {
                    ReadIlstBoxes(boxEnd);
                }
                else if (boxType == "mvhd" && payloadLen >= 24 && payloadLen <= 256)
                {
                    byte[] buf = new byte[payloadLen];
                    if (fs.Read(buf, 0, buf.Length) == buf.Length)
                    {
                        byte ver = buf[0];
                        uint timescale = ver == 1 && buf.Length >= 28 ? BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4)) : BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12, 4));
                        ulong duration = ver == 1 && buf.Length >= 36 ? BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(24, 8)) : BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16, 4));
                        if (timescale > 0 && duration > 0)
                        {
                            double secs = (double)duration / timescale;
                            AddTag(exifTags, searchBuilder, "Video:Duration", $"{secs:0.##}s");
                        }
                    }
                }
                else if (boxType == "tkhd" && payloadLen >= 84 && payloadLen <= 256)
                {
                    byte[] buf = new byte[payloadLen];
                    if (fs.Read(buf, 0, buf.Length) == buf.Length)
                    {
                        byte ver = buf[0];
                        int wOff = ver == 1 ? 88 : 76;
                        if (buf.Length >= wOff + 8)
                        {
                            int w = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(wOff, 4)) >> 16;
                            int h = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(wOff + 4, 4)) >> 16;
                            if (w > 0 && h > 0 && result.Width <= 0)
                            {
                                result.Width = w;
                                result.Height = h;
                                AddTag(exifTags, searchBuilder, "Dimensions", $"{w}x{h}");
                            }
                        }
                    }
                }
                else if (boxType == "XMP_" && payloadLen > 0 && payloadLen <= 2 * 1024 * 1024)
                {
                    byte[] xmpBytes = new byte[payloadLen];
                    if (fs.Read(xmpBytes, 0, xmpBytes.Length) == xmpBytes.Length)
                    {
                        string xml = Encoding.UTF8.GetString(xmpBytes).Trim('\0', ' ', '\r', '\n');
                        if (!string.IsNullOrWhiteSpace(xml))
                        {
                            string textOnly = WhitespaceRegex.Replace(XmlTagRegex.Replace(xml, " "), " ").Trim();
                            if (!string.IsNullOrWhiteSpace(textOnly))
                            {
                                AddTag(exifTags, searchBuilder, "MP4:XMP", textOnly);
                            }
                            searchBuilder.Append(xml.ToLowerFast()).Append(' ');
                        }
                    }
                }
                else if (boxType == "uuid" && payloadLen > 16 && payloadLen <= 2 * 1024 * 1024)
                {
                    byte[] uuidBuf = new byte[payloadLen];
                    if (fs.Read(uuidBuf, 0, uuidBuf.Length) == uuidBuf.Length)
                    {
                        // Adobe XMP UUID: BE7ACFCB-97A9-42E8-9C71-999491E3AFAC
                        if (uuidBuf[0] == 0xBE && uuidBuf[1] == 0x7A && uuidBuf[2] == 0xCF && uuidBuf[3] == 0xCB)
                        {
                            string xml = Encoding.UTF8.GetString(uuidBuf, 16, uuidBuf.Length - 16).Trim('\0', ' ', '\r', '\n');
                            if (!string.IsNullOrWhiteSpace(xml))
                            {
                                string textOnly = WhitespaceRegex.Replace(XmlTagRegex.Replace(xml, " "), " ").Trim();
                                if (!string.IsNullOrWhiteSpace(textOnly))
                                {
                                    mp4Tags["XMP"] = textOnly;
                                    AddTag(exifTags, searchBuilder, "MP4:XMP", textOnly);
                                }
                                searchBuilder.Append(xml.ToLowerFast()).Append(' ');
                            }
                        }
                    }
                }
                else if (depth >= 2 && (boxType.StartsWith('\u00A9') || boxType is "desc" or "name" or "cprt" or "ldes" or "inf " or "cmt ") && payloadLen >= 4 && payloadLen <= 1024 * 1024)
                {
                    // Classic QuickTime udta text atom: uint16 strLen + uint16 lang + text (or raw UTF-8 fallback)
                    byte[] buf = new byte[payloadLen];
                    if (fs.Read(buf, 0, buf.Length) == buf.Length)
                    {
                        ushort strLen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(0, 2));
                        string text = null;
                        if (strLen > 0 && 4 + strLen <= buf.Length)
                        {
                            text = Encoding.UTF8.GetString(buf, 4, strLen).Trim('\0', ' ');
                        }
                        else
                        {
                            string rawUtf8 = Encoding.UTF8.GetString(buf).Trim('\0', ' ');
                            if (!string.IsNullOrWhiteSpace(rawUtf8) && !rawUtf8.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t'))
                            {
                                text = rawUtf8;
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            string label = MapMp4AtomName(boxType);
                            mp4Tags[label] = text;
                            AddTag(exifTags, searchBuilder, $"MP4:{label}", text);
                        }
                    }
                }

                fs.Position = boxEnd;
            }
        }

        void ReadIlstBoxes(long ilstEnd)
        {
            byte[] hdr = new byte[8];
            while (fs.Position + 8 <= ilstEnd)
            {
                long itemStart = fs.Position;
                if (fs.Read(hdr, 0, 8) < 8)
                {
                    break;
                }
                uint itemSize = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
                uint itemKeyIdx = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(4, 4));
                string itemType = Encoding.Latin1.GetString(hdr, 4, 4);
                if (itemSize < 8)
                {
                    break;
                }
                long itemEnd = Math.Min(ilstEnd, itemStart + itemSize);
                string freeformName = null;
                List<string> values = [];

                while (fs.Position + 8 <= itemEnd)
                {
                    long subStart = fs.Position;
                    if (fs.Read(hdr, 0, 8) < 8)
                    {
                        break;
                    }
                    uint subSize = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
                    string subType = Encoding.Latin1.GetString(hdr, 4, 4);
                    if (subSize < 8)
                    {
                        break;
                    }
                    long subEnd = Math.Min(itemEnd, subStart + subSize);
                    long subPayload = subEnd - (subStart + 8);

                    if (subType == "name" && subPayload > 4 && subPayload <= 4096)
                    {
                        byte[] buf = new byte[subPayload];
                        if (fs.Read(buf, 0, buf.Length) == buf.Length)
                        {
                            freeformName = Encoding.UTF8.GetString(buf, 4, buf.Length - 4).Trim('\0', ' ');
                        }
                    }
                    else if (subType == "data" && subPayload > 8 && subPayload <= 4 * 1024 * 1024)
                    {
                        byte[] buf = new byte[subPayload];
                        if (fs.Read(buf, 0, buf.Length) == buf.Length)
                        {
                            uint dataType = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(0, 4)) & 0x00FFFFFF;
                            string text = null;
                            if (dataType == 1 || dataType == 0) // UTF-8 (or implicit 0)
                            {
                                string candidate = Encoding.UTF8.GetString(buf, 8, buf.Length - 8).Trim('\0', ' ');
                                if (dataType == 1 || (!candidate.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')))
                                {
                                    text = candidate;
                                }
                            }
                            else if (dataType == 2) // UTF-16BE
                            {
                                text = Encoding.BigEndianUnicode.GetString(buf, 8, buf.Length - 8).Trim('\0', ' ');
                            }
                            else if (dataType is 21 or 22 && buf.Length >= 12)
                            {
                                text = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(8, 4)).ToString();
                            }
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                values.Add(text);
                            }
                        }
                    }

                    fs.Position = subEnd;
                }

                if (values.Count > 0)
                {
                    string key;
                    if (itemType == "----" && !string.IsNullOrWhiteSpace(freeformName))
                    {
                        key = freeformName;
                    }
                    else if (itemKeyIdx >= 1 && itemKeyIdx <= (uint)mdtaKeys.Count)
                    {
                        key = mdtaKeys[(int)itemKeyIdx - 1];
                        if (key.StartsWith("com.apple.quicktime.", StringComparison.OrdinalIgnoreCase))
                        {
                            key = key["com.apple.quicktime.".Length..];
                        }
                    }
                    else
                    {
                        key = MapMp4AtomName(itemType);
                    }
                    string joined = string.Join(" | ", values);
                    mp4Tags[key] = joined;
                    AddTag(exifTags, searchBuilder, $"MP4:{key}", joined);
                }

                fs.Position = itemEnd;
            }
        }

        ReadContainerBoxes(len, 0);

        primaryMeta = PickPrimaryVideoMetadata(mp4Tags);
        return primaryMeta;
    }

    private static string PickPrimaryVideoMetadata(Dictionary<string, string> tags)
    {
        foreach (string val in tags.Values)
        {
            if (!string.IsNullOrWhiteSpace(val) && val.Contains("sui_image_params", StringComparison.Ordinal))
            {
                return val;
            }
        }
        foreach (string candidateKey in new[] { "parameters", "Comment", "Description", "prompt", "workflow" })
        {
            if (tags.TryGetValue(candidateKey, out string val) && !string.IsNullOrWhiteSpace(val))
            {
                if (candidateKey is "parameters" or "Comment" or "Description" || val.TrimStart().StartsWith('{'))
                {
                    return val;
                }
            }
        }
        foreach (string val in tags.Values)
        {
            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }
            string trimmed = val.TrimStart();
            if ((trimmed.StartsWith('{') && (val.Contains("\"prompt\"", StringComparison.OrdinalIgnoreCase) || val.Contains("\"inputs\"", StringComparison.OrdinalIgnoreCase) || val.Contains("\"steps\"", StringComparison.OrdinalIgnoreCase)))
                || val.Contains("Steps: ", StringComparison.Ordinal))
            {
                return val;
            }
        }
        return null;
    }

    private static readonly Lazy<string> FfprobeLocation = new(() =>
    {
        try
        {
            string ffmpeg = Utilities.FfmegLocation.Value;
            if (!string.IsNullOrWhiteSpace(ffmpeg))
            {
                string dir = Path.GetDirectoryName(ffmpeg);
                if (!string.IsNullOrEmpty(dir))
                {
                    string exeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                int code = -1;
                Utilities.QuickRunProcess("ffprobe", ["-version"], setExitCode: c => code = c).GetAwaiter().GetResult();
                if (code == 0)
                {
                    return "ffprobe";
                }
            }
        }
        catch (Exception) { }
        return null;
    }, true);

    private static string ReadFfmpegMetadataFallback(string filePath, ExtractedMediaMetadata result, Dictionary<string, string> exifTags, StringBuilder searchBuilder)
    {
        Dictionary<string, string> tags = new(StringComparer.OrdinalIgnoreCase);

        string ffprobe = FfprobeLocation.Value;
        if (!string.IsNullOrWhiteSpace(ffprobe))
        {
            try
            {
                int probeCode = -1;
                string probeJson = Utilities.QuickRunProcess(ffprobe, ["-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", filePath], setExitCode: code => probeCode = code).GetAwaiter().GetResult();
                if (probeCode == 0 && !string.IsNullOrWhiteSpace(probeJson) && probeJson.TrimStart().StartsWith('{'))
                {
                    JObject root = JObject.Parse(probeJson);
                    if (root["format"]?["tags"] is JObject fmtTags)
                    {
                        foreach (JProperty prop in fmtTags.Properties())
                        {
                            string v = prop.Value?.ToString();
                            if (!string.IsNullOrWhiteSpace(v))
                            {
                                tags[prop.Name] = v;
                                AddTag(exifTags, searchBuilder, $"Video:{prop.Name}", v);
                            }
                        }
                    }
                    if (root["streams"] is JArray streams)
                    {
                        foreach (JObject st in streams.OfType<JObject>())
                        {
                            if (result.Width <= 0 && st.TryGetValue("width", out JToken wt) && st.TryGetValue("height", out JToken ht))
                            {
                                int w = wt.Value<int>();
                                int h = ht.Value<int>();
                                if (w > 0 && h > 0)
                                {
                                    result.Width = w;
                                    result.Height = h;
                                    AddTag(exifTags, searchBuilder, "Dimensions", $"{w}x{h}");
                                }
                            }
                            if (st["tags"] is JObject stTags)
                            {
                                foreach (JProperty prop in stTags.Properties())
                                {
                                    string v = prop.Value?.ToString();
                                    if (!string.IsNullOrWhiteSpace(v))
                                    {
                                        tags.TryAdd(prop.Name, v);
                                        AddTag(exifTags, searchBuilder, $"Stream:{prop.Name}", v);
                                    }
                                }
                            }
                        }
                    }
                    string picked = PickPrimaryVideoMetadata(tags);
                    if (!string.IsNullOrWhiteSpace(picked))
                    {
                        return picked;
                    }
                }
            }
            catch (Exception) { }
        }

        string ffmpeg = Utilities.FfmegLocation.Value;
        if (string.IsNullOrWhiteSpace(ffmpeg))
        {
            return null;
        }
        int exitCode = -1;
        string raw = Utilities.QuickRunProcess(ffmpeg, ["-v", "error", "-i", filePath, "-f", "ffmetadata", "-"], setExitCode: code => exitCode = code).GetAwaiter().GetResult();
        int ffIdx = string.IsNullOrEmpty(raw) ? -1 : raw.IndexOf(";FFMETADATA", StringComparison.Ordinal);
        if (ffIdx < 0)
        {
            return PickPrimaryVideoMetadata(tags);
        }
        raw = raw[ffIdx..];
        StringBuilder currentVal = null;
        string currentKey = null;
        string[] lines = raw.Split('\n');
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd('\r');
            if (currentKey is not null)
            {
                bool cont = line.EndsWith('\\') && !line.EndsWith("\\\\");
                string piece = UnescapeFfmetadata(cont ? line[..^1] : line);
                currentVal.Append('\n').Append(piece);
                if (!cont)
                {
                    tags[currentKey] = currentVal.ToString();
                    currentKey = null;
                    currentVal = null;
                }
                continue;
            }
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('['))
            {
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            string key = line[..eq].Trim();
            string valPart = line[(eq + 1)..];
            bool continues = valPart.EndsWith('\\') && !valPart.EndsWith("\\\\");
            string unescaped = UnescapeFfmetadata(continues ? valPart[..^1] : valPart);
            if (continues)
            {
                currentKey = key;
                currentVal = new StringBuilder(unescaped);
            }
            else
            {
                tags[key] = unescaped;
            }
        }
        if (currentKey is not null && currentVal is not null)
        {
            tags[currentKey] = currentVal.ToString();
        }
        foreach ((string k, string v) in tags)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                AddTag(exifTags, searchBuilder, $"Video:{k}", v);
            }
        }
        return PickPrimaryVideoMetadata(tags);
    }

    private static string UnescapeFfmetadata(string s)
    {
        if (string.IsNullOrEmpty(s) || !s.Contains('\\'))
        {
            return s;
        }
        StringBuilder sb = new(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char next = s[i + 1];
                sb.Append(next == 'n' ? '\n' : next);
                i++;
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }

    private static string MapMp4AtomName(string atom)
    {
        return atom switch
        {
            "\u00A9cmt" => "Comment",
            "\u00A9des" or "desc" => "Description",
            "\u00A9nam" => "Title",
            "\u00A9ART" => "Artist",
            "\u00A9too" => "Encoder",
            "\u00A9day" => "Date",
            "\u00A9gen" => "Genre",
            "\u00A9alb" => "Album",
            _ => atom.TrimStart('\u00A9')
        };
    }

    private static void AddTag(Dictionary<string, string> exifTags, StringBuilder searchBuilder, string key, string value)
    {
        if (exifTags.ContainsKey(key))
        {
            exifTags[key] = TruncateForDisplay($"{exifTags[key]} | {value}", 16384);
        }
        else
        {
            exifTags[key] = TruncateForDisplay(value, 16384);
        }
        searchBuilder.Append(key.ToLowerFast()).Append(':').Append(value.ToLowerFast()).Append(' ');
    }

    private static string FormatExifValue(IExifValue val, byte[] profileData)
    {
        object raw = val.GetValue();
        if (raw is null)
        {
            return null;
        }
        if (raw is string s)
        {
            return FixPossiblyFlippedUnicode(s).Trim('\0', ' ');
        }
        if (raw is string[] arr)
        {
            return string.Join(", ", arr.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim('\0', ' ')));
        }
        if (raw is byte[] bytes)
        {
            if (bytes.Length == 0)
            {
                return null;
            }
            if (val.Tag == ExifTag.UserComment)
            {
                return MetadataHelper.DecodeExifUserComment(bytes, profileData)?.Trim('\0', ' ');
            }
            if (val.Tag == ExifTag.XPTitle || val.Tag == ExifTag.XPComment || val.Tag == ExifTag.XPAuthor || val.Tag == ExifTag.XPKeywords || val.Tag == ExifTag.XPSubject)
            {
                return Encoding.Unicode.GetString(bytes).Trim('\0', ' ');
            }
            if (bytes.Length > 4096)
            {
                return $"[{bytes.Length} bytes]";
            }
            int printable = bytes.Count(b => b == 0 || b == '\n' || b == '\r' || b == '\t' || (b >= 32 && b < 127));
            if (printable > bytes.Length * 0.85)
            {
                return Encoding.UTF8.GetString(bytes).Trim('\0', ' ');
            }
            return null;
        }
        if (raw is Array array)
        {
            if (array.Length > 32)
            {
                return $"[{array.Length} items]";
            }
            List<string> parts = new(array.Length);
            foreach (object item in array)
            {
                if (item is not null)
                {
                    parts.Add(item.ToString());
                }
            }
            return string.Join(", ", parts);
        }
        return raw.ToString();
    }

    private static string FixPossiblyFlippedUnicode(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return output;
        }
        try
        {
            byte[] encoded = Encoding.Unicode.GetBytes(output);
            if (encoded.Length >= 2 && encoded[0] == 0 && encoded[1] != 0)
            {
                return Encoding.BigEndianUnicode.GetString(encoded);
            }
        }
        catch (Exception) { }
        return output;
    }

    private static string TruncateForDisplay(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
        {
            return text;
        }
        return text[..maxLen] + "... [truncated]";
    }

    private static void ParseStructuredFields(ExtractedMediaMetadata meta)
    {
        if (string.IsNullOrWhiteSpace(meta.RawMetadata))
        {
            return;
        }
        string trimmed = meta.RawMetadata.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                JObject root = JObject.Parse(trimmed);
                if (root["sui_image_params"] is JObject p)
                {
                    meta.Prompt = p["prompt"]?.ToString() ?? "";
                    meta.NegativePrompt = p["negativeprompt"]?.ToString() ?? "";
                    meta.Model = p["model"]?.ToString() ?? "";
                    meta.Sampler = p["sampler"]?.ToString() ?? "";
                    if (p["scheduler"] is JToken sched && !string.IsNullOrWhiteSpace(sched.ToString()))
                    {
                        meta.Sampler = string.IsNullOrWhiteSpace(meta.Sampler) ? sched.ToString() : $"{meta.Sampler} ({sched})";
                    }
                    meta.Seed = p["seed"]?.ToString() ?? "";
                    meta.Steps = p["steps"]?.ToString() ?? "";
                    meta.CfgScale = p["cfgscale"]?.ToString() ?? "";
                    if (p["loras"] is JArray loraArr)
                    {
                        meta.Loras = string.Join(", ", loraArr.Select(x => x.ToString()));
                    }
                    else if (p["loras"] is JToken loraTok)
                    {
                        meta.Loras = loraTok.ToString();
                    }
                    if (meta.Width <= 0 && int.TryParse(p["width"]?.ToString(), out int w))
                    {
                        meta.Width = w;
                    }
                    if (meta.Height <= 0 && int.TryParse(p["height"]?.ToString(), out int h))
                    {
                        meta.Height = h;
                    }
                    return;
                }
                if (root["Prompt"] is not null)
                {
                    // Fooocus JSON
                    meta.Prompt = root["Prompt"]?.ToString() ?? "";
                    meta.NegativePrompt = root["Negative"]?.ToString() ?? "";
                    meta.Model = root["base_model_name"]?.ToString() ?? "";
                    meta.Sampler = root["sampler_name"]?.ToString() ?? "";
                    meta.CfgScale = root["cfg"]?.ToString() ?? "";
                    meta.Seed = root["seed"]?.ToString() ?? "";
                    meta.Steps = root["steps"]?.ToString() ?? "";
                    return;
                }
                if (TrySynthesizeSwarmFromComfy(root, meta))
                {
                    return;
                }
            }
            catch (Exception) { }
        }

        // Best-effort A1111 parameters text parsing
        try
        {
            string remaining = trimmed;
            int negIdx = remaining.IndexOf("\nNegative prompt: ", StringComparison.Ordinal);
            if (negIdx >= 0)
            {
                meta.Prompt = remaining[..negIdx].Trim();
                remaining = remaining[(negIdx + "\nNegative prompt: ".Length)..];
                int nlIdx = remaining.IndexOf('\n');
                if (nlIdx >= 0)
                {
                    meta.NegativePrompt = remaining[..nlIdx].Trim();
                    remaining = remaining[(nlIdx + 1)..];
                }
                else
                {
                    meta.NegativePrompt = remaining.Trim();
                    remaining = "";
                }
            }
            else
            {
                string[] lines = remaining.Split('\n');
                if (lines.Length > 1)
                {
                    meta.Prompt = string.Join('\n', lines[..^1]).Trim();
                    remaining = lines[^1];
                }
            }
            if (!string.IsNullOrWhiteSpace(remaining))
            {
                foreach (string part in remaining.Split(','))
                {
                    int colon = part.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }
                    string k = part[..colon].Trim().ToLowerFast();
                    string v = part[(colon + 1)..].Trim();
                    switch (k)
                    {
                        case "steps": meta.Steps = v; break;
                        case "sampler": meta.Sampler = v; break;
                        case "cfg scale": meta.CfgScale = v; break;
                        case "seed": meta.Seed = v; break;
                        case "model": meta.Model = v; break;
                        case "size":
                            string[] dims = v.Split('x');
                            if (dims.Length == 2)
                            {
                                if (meta.Width <= 0 && int.TryParse(dims[0], out int w)) meta.Width = w;
                                if (meta.Height <= 0 && int.TryParse(dims[1], out int h)) meta.Height = h;
                            }
                            break;
                    }
                }
            }
        }
        catch (Exception) { }
    }

    private static bool TrySynthesizeSwarmFromComfy(JObject root, ExtractedMediaMetadata meta)
    {
        JObject promptGraph = root["prompt"] as JObject;
        if (promptGraph is null)
        {
            // Some Comfy dumps are directly the node-id -> { class_type, inputs } dictionary
            bool looksLikeGraph = root.Properties().Any(p => p.Value is JObject obj && obj["class_type"] is not null);
            if (looksLikeGraph)
            {
                promptGraph = root;
            }
        }
        if (promptGraph is null)
        {
            return false;
        }

        Dictionary<string, JObject> nodes = new(StringComparer.Ordinal);
        foreach (JProperty prop in promptGraph.Properties())
        {
            if (prop.Value is JObject nodeObj && nodeObj["class_type"] is not null)
            {
                nodes[prop.Name] = nodeObj;
            }
        }
        if (nodes.Count == 0)
        {
            return false;
        }

        string ResolveTextFromNode(string nodeId, int depth = 0)
        {
            if (depth > 8 || string.IsNullOrEmpty(nodeId) || !nodes.TryGetValue(nodeId, out JObject node))
            {
                return null;
            }
            JObject inputs = node["inputs"] as JObject;
            if (inputs is null)
            {
                return null;
            }
            foreach (string key in new[] { "text", "prompt", "positive_prompt", "text_g", "text_l", "value", "string" })
            {
                if (inputs[key] is JValue jv && jv.Type == JTokenType.String)
                {
                    string s = jv.ToString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        return s;
                    }
                }
                if (inputs[key] is JArray linkArr && linkArr.Count >= 1)
                {
                    string sub = ResolveTextFromNode(linkArr[0]?.ToString(), depth + 1);
                    if (!string.IsNullOrWhiteSpace(sub))
                    {
                        return sub;
                    }
                }
            }
            foreach (string linkKey in new[] { "conditioning", "clip", "text" })
            {
                if (inputs[linkKey] is JArray arr && arr.Count >= 1)
                {
                    string sub = ResolveTextFromNode(arr[0]?.ToString(), depth + 1);
                    if (!string.IsNullOrWhiteSpace(sub))
                    {
                        return sub;
                    }
                }
            }
            return null;
        }

        JObject suiParams = [];
        List<string> loras = [];

        foreach (JObject node in nodes.Values)
        {
            string classType = node["class_type"]?.ToString() ?? "";
            JObject inputs = node["inputs"] as JObject;
            if (inputs is null)
            {
                continue;
            }

            if (classType.Contains("Sampler", StringComparison.OrdinalIgnoreCase))
            {
                if (suiParams["seed"] is null && (inputs["seed"] ?? inputs["noise_seed"]) is JToken seedTok && seedTok is JValue)
                {
                    suiParams["seed"] = seedTok;
                    meta.Seed = seedTok.ToString();
                }
                if (suiParams["steps"] is null && inputs["steps"] is JValue stepsVal)
                {
                    suiParams["steps"] = stepsVal;
                    meta.Steps = stepsVal.ToString();
                }
                if (suiParams["cfgscale"] is null && inputs["cfg"] is JValue cfgVal)
                {
                    suiParams["cfgscale"] = cfgVal;
                    meta.CfgScale = cfgVal.ToString();
                }
                if (suiParams["sampler"] is null && inputs["sampler_name"] is JValue sampVal)
                {
                    suiParams["sampler"] = sampVal;
                    meta.Sampler = sampVal.ToString();
                }
                if (suiParams["scheduler"] is null && inputs["scheduler"] is JValue schedVal)
                {
                    suiParams["scheduler"] = schedVal;
                }
                if (string.IsNullOrEmpty(meta.Prompt) && inputs["positive"] is JArray posLink && posLink.Count >= 1)
                {
                    string pos = ResolveTextFromNode(posLink[0]?.ToString());
                    if (!string.IsNullOrWhiteSpace(pos))
                    {
                        meta.Prompt = pos;
                        suiParams["prompt"] = pos;
                    }
                }
                if (string.IsNullOrEmpty(meta.NegativePrompt) && inputs["negative"] is JArray negLink && negLink.Count >= 1)
                {
                    string neg = ResolveTextFromNode(negLink[0]?.ToString());
                    if (!string.IsNullOrWhiteSpace(neg))
                    {
                        meta.NegativePrompt = neg;
                        suiParams["negativeprompt"] = neg;
                    }
                }
            }

            if (string.IsNullOrEmpty(meta.Model))
            {
                foreach (string mk in new[] { "ckpt_name", "unet_name", "model_name", "model" })
                {
                    if (inputs[mk] is JValue mv && mv.Type == JTokenType.String && !string.IsNullOrWhiteSpace(mv.ToString()))
                    {
                        meta.Model = mv.ToString();
                        suiParams["model"] = meta.Model;
                        break;
                    }
                }
            }

            if (classType.Contains("Lora", StringComparison.OrdinalIgnoreCase) && inputs["lora_name"] is JValue lv && lv.Type == JTokenType.String)
            {
                string ln = lv.ToString();
                if (!string.IsNullOrWhiteSpace(ln) && !loras.Contains(ln))
                {
                    loras.Add(ln);
                }
            }
        }

        // Fallback prompt scan if sampler link didn't find CLIPTextEncode
        if (string.IsNullOrEmpty(meta.Prompt))
        {
            foreach (JObject node in nodes.Values)
            {
                string classType = node["class_type"]?.ToString() ?? "";
                if (classType.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase)
                    && node["inputs"]?["text"] is JValue tv && tv.Type == JTokenType.String && !string.IsNullOrWhiteSpace(tv.ToString()))
                {
                    meta.Prompt = tv.ToString();
                    suiParams["prompt"] = meta.Prompt;
                    break;
                }
            }
        }

        if (loras.Count > 0)
        {
            meta.Loras = string.Join(", ", loras);
            suiParams["loras"] = JArray.FromObject(loras);
        }
        if (meta.Width > 0) suiParams["width"] = meta.Width;
        if (meta.Height > 0) suiParams["height"] = meta.Height;

        if (suiParams.Count == 0)
        {
            return false;
        }
        // Keep meta.RawMetadata as the original raw ComfyUI JSON so non-Swarm files display under "raw metadata"
        return true;
    }
}
