using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageMagick;

namespace MemeSearch;

public static class Media
{
    public const int MaxBytes = 10_000_000;

    public static async Task<byte[]> Read(Stream stream, CancellationToken stop = default)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var length = await stream.ReadAsync(buffer, stop);
            if (length == 0) return output.ToArray();
            if (output.Length + length > MaxBytes) throw new InvalidDataException("Image exceeds byte limit");
            output.Write(buffer, 0, length);
        }
    }

    public static async Task<byte[]> ReadFile(string file)
    {
        await using var stream = File.OpenRead(file);
        return await Read(stream);
    }

    private static MagickFormat Inspect(byte[] bytes)
    {
        ReadOnlySpan<byte> header = bytes;
        MagickFormat format;
        if (bytes is [255, 216, 255, ..]) format = MagickFormat.Jpeg;
        else if (bytes is [137, 80, 78, 71, 13, 10, 26, 10, ..])
        {
            format = MagickFormat.Png;
            // The animation control chunk must precede the first image data chunk.
            var chunks = header[8..];
            while (chunks.Length >= 12)
            {
                var type = chunks.Slice(4, 4);
                if (type.SequenceEqual("IDAT"u8)) break;
                if (type.SequenceEqual("acTL"u8)) throw new InvalidDataException("Animated PNG");
                var size = BinaryPrimitives.ReadUInt32BigEndian(chunks);
                if (size > chunks.Length - 12) throw new InvalidDataException("Invalid PNG chunk");
                chunks = chunks[(12 + (int)size)..];
            }
        }
        else if (header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) &&
            header.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            format = MagickFormat.WebP;
            if (header.Length > 20 && header.Slice(12, 4).SequenceEqual("VP8X"u8) && (header[20] & 2) != 0)
                throw new InvalidDataException("Animated WebP");
        }
        else
            throw new InvalidDataException("Unsupported image format");

        var info = new MagickImageInfo(bytes, new MagickReadSettings { Format = format });
        if (info.Width == 0 || info.Height == 0 || (ulong)info.Width * info.Height > 25_000_000)
            throw new InvalidDataException("Invalid image dimensions");
        return format;
    }

    public static string Validate(byte[] bytes) => Inspect(bytes) switch
    {
        MagickFormat.Jpeg => "jpg",
        MagickFormat.Png => "png",
        _ => "webp"
    };

    public static byte[] ForVision(byte[] bytes)
    {
        using var image = new MagickImage(bytes, Inspect(bytes));
        image.AutoOrient();
        if (Math.Max(image.Width, image.Height) > 1600)
            image.Resize(1600, 1600);
        image.Strip();
        return image.ToByteArray(MagickFormat.Jpeg);
    }
}

public static class JsonFields
{
    public static JsonElement Field(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field : default;

    public static string? String(this JsonElement element, string name) =>
        element.Field(name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    public static long Number(this JsonElement element, string name) =>
        element.Field(name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var value) ? value : 0;

    public static DateTimeOffset? UnixDate(this JsonElement element, string name)
    {
        var seconds = element.Number(name);
        if (seconds == 0) long.TryParse(element.String(name), out seconds);
        return seconds is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    }

    public static string RawOrNull(this JsonElement field) =>
        field.ValueKind == JsonValueKind.Undefined ? "" : field.GetRawText();
}

public record ImportCounts(int Eligible, int Missing, int Skipped, int Known, int Queued);

public static class ExportImport
{
    public static string FindArchive(string root)
    {
        var matches = ListArchives(root).Take(2).ToArray();
        return matches.Length switch
        {
            0 => throw new InvalidDataException("No result.json found in the export folder. Export the channel as JSON first."),
            1 => matches[0],
            _ => throw new InvalidDataException("Multiple result.json files found. Keep one archive or use import --export FILE --channel-id ID --scope main|buffer.")
        };
    }

    private static IEnumerable<string> ListArchives(string root)
    {
        var directory = new DirectoryInfo(root);
        if (!directory.Exists || directory.LinkTarget is not null)
            throw new InvalidDataException("Export folder is missing or is a symbolic link.");

        return directory.EnumerateFiles("result.json", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseSensitive
        }).Select(file => file.FullName);
    }

    public static string RestrictedPath(string root, string file)
    {
        if (Path.IsPathRooted(file) || file.Contains('\\') || file.Split('/').Any(p => p is "" or "." or ".."))
            throw new InvalidDataException("Invalid media path");
        string current = Path.GetFullPath(root);
        if (new DirectoryInfo(current).LinkTarget is not null)
            throw new InvalidDataException("Export root is a symbolic link");
        var parts = file.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            FileSystemInfo info = index == parts.Length - 1 ? new FileInfo(current) : new DirectoryInfo(current);
            if (info.LinkTarget is not null) throw new InvalidDataException("Symbolic links are not accepted");
        }
        return current;
    }

    private static bool IsArchiveFor(JsonElement chat, long channel)
    {
        var id = chat.Number("id");
        return chat.String("type") is "public_channel" or "private_channel" &&
            (id == channel || id == Publication.ChannelNumber(channel)) &&
            chat.Field("messages").ValueKind == JsonValueKind.Array;
    }

    private static string? PhotoPath(JsonElement msg) => msg.String("photo") ??
        (msg.String("mime_type") is "image/jpeg" or "image/png" or "image/webp" ? msg.String("file") : null);

    public static Task<Dictionary<Publication, AlbumPhoto>> FindAlbumPhotos(
        string root, IEnumerable<SearchHit> hits, CancellationToken stop) =>
        FindExportPhotos(root, hits.Where(hit => hit.ExportFingerprint is not null)
            .ToDictionary(hit => hit.Id, hit => hit.ExportFingerprint!), stop);

    private static async Task<Dictionary<Publication, AlbumPhoto>> FindExportPhotos(
        string root, Dictionary<Publication, string> needed, CancellationToken stop)
    {
        Dictionary<Publication, AlbumPhoto> photos = [];
        if (needed.Count == 0 || !Directory.Exists(root)) return photos;

        foreach (var archive in ListArchives(root))
        {
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(archive, stop));
            var chat = doc.RootElement;
            var channels = needed.Keys.Select(id => id.Chat).Distinct().Where(id => IsArchiveFor(chat, id)).ToArray();
            if (channels.Length == 0) continue;
            foreach (var msg in chat.Field("messages").EnumerateArray())
            {
                var number = msg.Number("id");
                if (msg.String("type") != "message" || number is <= 0 or > int.MaxValue ||
                    msg.Field("has_protected_content").ValueKind == JsonValueKind.True || PhotoPath(msg) is not { } relative)
                    continue;
                foreach (var channel in channels)
                {
                    var id = new Publication(channel, (int)number);
                    if (!needed.TryGetValue(id, out var fingerprint)) continue;
                    var file = RestrictedPath(Path.GetDirectoryName(archive)!, relative);
                    if (!File.Exists(file)) continue;
                    var bytes = await Media.ReadFile(file);
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    if (!fingerprint.StartsWith(hash + ":", StringComparison.Ordinal)) continue;
                    var extension = Media.Validate(bytes);
                    photos[id] = new(null, bytes, $"meme.{extension}");
                    needed.Remove(id);
                }
                if (needed.Count == 0) return photos;
            }
        }
        return photos;
    }

    public static async Task<bool> Reindex(Publication id, string fingerprint, string root, string staging,
        string pipeline, MvpStore store)
    {
        var photos = await FindExportPhotos(root, new() { [id] = fingerprint }, CancellationToken.None);
        if (!photos.TryGetValue(id, out var photo) || photo.Bytes is null) return false;

        Directory.CreateDirectory(staging);
        var locator = Guid.NewGuid().ToString("N") + ".image";
        var path = Path.Combine(staging, locator);
        await File.WriteAllBytesAsync(path, photo.Bytes);
        if (await store.ReindexExport(id, fingerprint, locator, pipeline)) return true;
        File.Delete(path);
        return false;
    }

    public static async Task<ImportCounts> Run(string export, long channel, string scope, string staging,
        string pipeline, MvpStore? store, bool dry)
    {
        if (!dry && store is null) throw new ArgumentException("A database is required");
        var path = Path.GetFullPath(export);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        var chat = json.RootElement;
        if (!IsArchiveFor(chat, channel))
            throw new InvalidDataException("Expected the selected channel's single-chat JSON export");
        int eligible = 0, missing = 0, skipped = 0, known = 0, queued = 0;
        foreach (var msg in chat.Field("messages").EnumerateArray())
        {
            var file = PhotoPath(msg);
            var number = msg.Number("id");
            if (msg.String("type") != "message" || number is <= 0 or > int.MaxValue || file is null)
            {
                skipped++;
                continue;
            }
            byte[] bytes;
            try
            {
                var media = RestrictedPath(Path.GetDirectoryName(path)!, file);
                bytes = await Media.ReadFile(media);
                Media.Validate(bytes);
            }
            catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                missing++;
                continue;
            }
            catch (Exception e) when (e is InvalidDataException or MagickException)
            {
                skipped++;
                continue;
            }
            eligible++;
            var text = msg.Field("text");
            var caption = text.ValueKind == JsonValueKind.Array
                ? string.Concat(text.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.String("text")))
                : msg.String("text") ?? "";
            var fingerprint = Convert.ToHexString(SHA256.HashData(bytes)) + ":" +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(caption)));
            var post = new SourcePost(new(channel, (int)number), scope, "export", Guid.NewGuid().ToString("N") + ".image",
                fingerprint, pipeline, caption, msg.String("forwarded_from"), msg.UnixDate("date_unixtime"));
            if (store is not null && await store.Known(post))
            {
                known++;
                continue;
            }
            if (dry) continue;
            Directory.CreateDirectory(staging);
            var staged = Path.Combine(staging, post.Locator);
            await File.WriteAllBytesAsync(staged, bytes);
            if (await store!.Enqueue(post)) queued++;
            else File.Delete(staged);
        }
        return new(eligible, missing, skipped, known, queued);
    }
}
