using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Enabot.Tutk;

internal enum SeMediaKind
{
    Photo,
    Video
}

internal sealed record SeMediaEntry(
    string DevicePath,
    string FileName,
    SeMediaKind Kind,
    long? SizeBytes,
    DateTimeOffset? CapturedAt,
    string Directory,
    string RawEntry)
{
    public string KindLabel => Kind == SeMediaKind.Photo ? "Photo" : "Video";
    public SeMediaEntry? VideoPreview { get; init; }
    public bool IsPreview => FileName.StartsWith(".THUMBNAIL", StringComparison.OrdinalIgnoreCase);
    public string SizeLabel => SizeBytes is > 0
        ? $"{SizeBytes.Value / 1024d / 1024d:0.##} MB"
        : "unknown";
}

internal sealed record SeMediaPacket(
    int PayloadLength,
    int Offset,
    ushort Sequence,
    byte Session,
    byte Opcode,
    byte RequestOpcode,
    byte BurstComplete,
    byte[] Payload)
{
    public bool IsAck => Opcode == SeMediaProtocol.AckOpcode;
    public bool IsNak => Opcode == SeMediaProtocol.NakOpcode;
    public int ErrorCode => Payload.Length == 0 ? 0 : Payload[0];
}

internal static class SeMediaProtocol
{
    internal static (int Width, int Height) PreviewSize(int width, int height)
    {
        var scale = Math.Max(0.30, Math.Max(576d / width, 324d / height));
        return ((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    internal static IEnumerable<SeMediaEntry> PairPreviews(IEnumerable<SeMediaEntry> files)
    {
        // SE Android n3.a.a maps .THUMBNAIL_<name>_AVI.jpg to <name>.avi.
        static string VideoName(SeMediaEntry preview)
        {
            const string prefix = ".THUMBNAIL_";
            var name = preview.FileName;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
            name = name[prefix.Length..];
            var marker = name.LastIndexOf("_AVI.jpg", StringComparison.OrdinalIgnoreCase);
            if (marker > 0) return name[..marker] + ".avi";
            // Some listings include the full video filename before the image extension.
            return Path.GetFileNameWithoutExtension(name);
        }

        var entries = files.ToArray();
        var previews = entries.Where(f => f.IsPreview).ToLookup(VideoName, StringComparer.OrdinalIgnoreCase);
        var videos = entries.Where(f => !f.IsPreview && f.Kind == SeMediaKind.Video)
            .ToLookup(f => f.FileName, StringComparer.OrdinalIgnoreCase);
        foreach (var file in entries)
        {
            if (file.IsPreview) continue;
            if (file.Kind != SeMediaKind.Video)
            {
                yield return file;
                continue;
            }
            var matches = previews[file.FileName];
            var parent = Path.GetDirectoryName(file.DevicePath);
            var preview = matches.FirstOrDefault(p =>
                string.Equals(Path.GetDirectoryName(p.DevicePath), parent, StringComparison.OrdinalIgnoreCase));
            if (preview is null && matches.Count() == 1 && videos[file.FileName].Count() == 1)
                preview = matches.First();
            yield return file with { VideoPreview = preview };
        }
    }

    public const int DataHeaderLength = 16;
    public static ReadOnlySpan<byte> RequestFrameInfo => [0];
    public const int DirectoryPageLimit = 512;
    public const int MaximumEntryBytes = 8192;
    public const int MaximumPayloadBytes = 64 * 1024;
    public const byte AckOpcode = 128;
    public const byte NakOpcode = 129;

    private static readonly Regex FileTokenRegex = new(
        @"(?<path>(?:/[A-Za-z0-9_ .()\-\u0080-\uFFFF]+/)*[A-Za-z0-9_ .()\-\u0080-\uFFFF]+\.(?:jpe?g|png|bmp|webp|mp4|avi|mov|mkv|h264|h265))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Android files2/h.invokeSuspend writes the FTP header to the AV data buffer.
    public static byte[] CreateRequestFrame(
        ushort sequence,
        byte session,
        byte opcode,
        int offset,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaximumPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var frame = new byte[DataHeaderLength + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), offset);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8, 2), sequence);
        frame[10] = session;
        frame[11] = opcode;
        payload.CopyTo(frame.AsSpan(DataHeaderLength));
        return frame;
    }

    public static byte[] EncodePath(string path)
    {
        ValidateRemotePath(path);
        var bytes = Encoding.UTF8.GetBytes(path);
        return [.. bytes, 0];
    }

    public static SeMediaPacket ParsePacket(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < DataHeaderLength)
            throw new InvalidDataException($"Album frame shorter than {DataHeaderLength} bytes. ");

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(frame[..4]);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(4, 4));
        if (payloadLength < 0 || payloadLength > MaximumPayloadBytes)
            throw new InvalidDataException($"Album frame payload invalid length: {payloadLength}. ");
        if (offset < 0)
            throw new InvalidDataException($"Album frame offset invalid: {offset}. ");
        if (payloadLength > frame.Length - DataHeaderLength)
            throw new InvalidDataException(
                $"Frame declares payload={payloadLength}, but contains only {frame.Length - DataHeaderLength} bytes. ");

        return new SeMediaPacket(
            payloadLength,
            offset,
            BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(8, 2)),
            frame[10],
            frame[11],
            frame[12],
            frame[13],
            frame.Slice(DataHeaderLength, payloadLength).ToArray());
    }

    public static IReadOnlyList<string> ParseListPage(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
            return Array.Empty<string>();
        if (payload.Length > MaximumPayloadBytes)
            throw new InvalidDataException("Directory page exceeds limit. ");

        var text = Encoding.UTF8.GetString(payload);
        var entries = new List<string>();
        foreach (var item in text.Split('\0'))
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            if (Encoding.UTF8.GetByteCount(item) > MaximumEntryBytes)
                throw new InvalidDataException("Directory entry too long. ");
            entries.Add(item.Trim());
        }
        return entries;
    }

    public static bool TryParseMediaEntry(
        string directory,
        string rawEntry,
        out SeMediaEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(rawEntry) || rawEntry.Length > MaximumEntryBytes)
            return false;
        if (rawEntry[0] != 'F')
            return false;

        var body = rawEntry[1..].TrimStart(':', '|', ';', ',', '\t', ' ');
        if (body.Length == 0)
            return false;

        string? candidate = null;
        var match = FileTokenRegex.Match(body);
        if (match.Success)
            candidate = match.Groups["path"].Value.Trim();

        var fields = body.Split(['\t', '|', ';', ','], StringSplitOptions.TrimEntries);
        if (candidate is null && fields.Length > 0)
        {
            candidate = fields[0].Trim().Trim('"', '\'');
            if (candidate.StartsWith('F'))
                candidate = candidate[1..].TrimStart(':', ' ');
        }
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        var normalizedDirectory = NormalizeDirectory(directory);
        var devicePath = NormalizeDevicePath(normalizedDirectory, candidate);
        if (devicePath is null)
            return false;

        var extension = Path.GetExtension(devicePath).ToLowerInvariant();
        var photoExtension = extension is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp";
        var videoExtension = extension is ".mp4" or ".avi" or ".mov" or ".mkv" or ".h264" or ".h265";
        var isPhotoDirectory = normalizedDirectory.StartsWith("/DICM", StringComparison.OrdinalIgnoreCase);
        var isRecordDirectory = normalizedDirectory.StartsWith("/RECORD", StringComparison.OrdinalIgnoreCase);
        if (!photoExtension && !videoExtension)
        {
            if (isPhotoDirectory) photoExtension = true;
            else if (isRecordDirectory) videoExtension = true;
            else return false;
        }

        var metadata = string.Join('|', fields.Skip(1));
        var sizeBytes = TryParseSize(metadata);
        var capturedAt = TryParseDate(metadata);
        entry = new SeMediaEntry(
            devicePath,
            Path.GetFileName(devicePath),
            photoExtension ? SeMediaKind.Photo : SeMediaKind.Video,
            sizeBytes,
            capturedAt,
            normalizedDirectory,
            rawEntry);
        return true;
    }

    public static void ValidateRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 512 || path[0] != '/')
            throw new InvalidDataException("Expected a bounded absolute device path. ");
        if (path.Contains('\0') || path.Contains('\\') || path.Contains(':'))
            throw new InvalidDataException("Invalid device path characters. ");
        if (path.Split('/').Any(part => part is "." or ".."))
            throw new InvalidDataException("Invalid directory traversal. ");
    }

    private static string NormalizeDirectory(string directory)
    {
        var normalized = directory.Replace('\\', '/').TrimEnd('/');
        ValidateRemotePath(normalized);
        return normalized;
    }

    private static string? NormalizeDevicePath(string directory, string candidate)
    {
        candidate = candidate.Replace('\\', '/').Trim();
        var delimiter = candidate.IndexOfAny(['\0', '\t', '|', ';', ',']);
        if (delimiter >= 0)
            candidate = candidate[..delimiter].Trim();
        if (candidate.StartsWith("/", StringComparison.Ordinal))
        {
            try { ValidateRemotePath(candidate); }
            catch { return null; }
            return IsWithin(directory, candidate) ? candidate : null;
        }

        if (candidate.Contains('/'))
        {
            var relative = "/" + candidate.TrimStart('/');
            try { ValidateRemotePath(relative); }
            catch { return null; }
            if (IsWithin(directory, relative))
                return relative;
            candidate = Path.GetFileName(candidate);
        }

        if (candidate.Length == 0 || candidate is "." or ".." ||
            candidate.IndexOfAny(['/', '\\', ':', '\0']) >= 0)
            return null;
        var result = directory + "/" + candidate;
        try { ValidateRemotePath(result); }
        catch { return null; }
        return result;
    }

    private static bool IsWithin(string directory, string path) =>
        path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);

    private static long? TryParseSize(string metadata)
    {
        var match = Regex.Match(
            metadata,
            @"(?:size|length|len)\s*[:=]\s*(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success &&
               long.TryParse(match.Groups[1].Value, NumberStyles.None,
                   CultureInfo.InvariantCulture, out var size) &&
               size is > 0 and <= int.MaxValue
            ? size
            : null;
    }

    private static DateTimeOffset? TryParseDate(string metadata)
    {
        foreach (var token in metadata.Split(['|', ';', ',', '\t', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.IndexOfAny(['-', '/', ':', 'T']) >= 0 &&
                DateTimeOffset.TryParse(token, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var parsed))
                return parsed;
            if (DateTime.TryParseExact(token,
                    ["yyyyMMddHHmmss", "yyyyMMdd_HHmmss", "yyyy-MM-dd_HH-mm-ss"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var exact))
                return new DateTimeOffset(exact);
        }
        return null;
    }
}
