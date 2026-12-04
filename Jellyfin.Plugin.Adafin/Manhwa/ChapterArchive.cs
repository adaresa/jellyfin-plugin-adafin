using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>A chapter file could not be read as a comic archive of images.</summary>
public sealed class ChapterUnreadableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A chapter's CBZ: its image entries in page order. Pages are ordered by file name (ordinal), as Jellyfin's web
/// reader orders them, so page indexes mean the same in both readers.
/// </summary>
public sealed class ChapterArchive : IDisposable
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];

    /// <summary>Most headers sit in the first few kilobytes; a page whose header is later is read whole.</summary>
    private const int ProbeBytes = 256 * 1024;

    /// <summary>A page larger than this is refused rather than read into memory.</summary>
    public const long MaxPageBytes = 64L * 1024 * 1024;

    private readonly ZipArchive _zip;
    private readonly IReadOnlyList<ZipArchiveEntry> _pages;

    private ChapterArchive(ZipArchive zip)
    {
        _zip = zip;
        _pages = zip.Entries
            .Where(IsPage)
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    public int PageCount => _pages.Count;

    public static ChapterArchive Open(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".cbz", StringComparison.OrdinalIgnoreCase))
            throw new ChapterUnreadableException("Only CBZ chapters are supported.");
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024);
            var archive = new ChapterArchive(new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false));
            if (archive.PageCount == 0)
            {
                archive.Dispose();
                throw new ChapterUnreadableException("The chapter has no image pages.");
            }
            return archive;
        }
        catch (InvalidDataException ex)
        {
            stream?.Dispose();
            throw new ChapterUnreadableException("The chapter is not a valid zip archive.", ex);
        }
    }

    /// <summary>
    /// The file's fingerprint: changes when the chapter is replaced, and with the tile rules, so stale tiles are
    /// never served.
    /// </summary>
    public static string Version(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The chapter file is missing.", path);
        return Version(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    public static string Version(long length, long modifiedTicks)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"{length}:{modifiedTicks}:{TileLayout.Revision}:{TileLayout.MaxWidth}:{TileLayout.MaxAspect}:{TileRenderer.Quality}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));
    }

    /// <summary>Every page's source size, from image headers where possible.</summary>
    public IReadOnlyList<(int Width, int Height)> PageSizes()
    {
        var sizes = new (int, int)[_pages.Count];
        for (var i = 0; i < _pages.Count; i++) sizes[i] = Probe(i);
        return sizes;
    }

    /// <summary>A page's encoded bytes.</summary>
    public byte[] ReadPage(int index)
    {
        var entry = _pages[index];
        if (entry.Length > MaxPageBytes) throw new ChapterUnreadableException($"Page {index} is too large.");
        try
        {
            using var stream = entry.Open();
            var buffer = new byte[entry.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }
        catch (InvalidDataException ex)
        {
            throw new ChapterUnreadableException($"Page {index} could not be read.", ex);
        }
    }

    private (int Width, int Height) Probe(int index)
    {
        var entry = _pages[index];
        if (entry.Length > ProbeBytes)
        {
            try
            {
                using var stream = entry.Open();
                var prefix = new byte[ProbeBytes];
                var read = stream.ReadAtLeast(prefix, ProbeBytes, throwOnEndOfStream: false);
                if (HeaderSize(prefix.AsSpan(0, read)) is { } size) return size;
            }
            catch (InvalidDataException ex)
            {
                throw new ChapterUnreadableException($"Page {index} could not be read.", ex);
            }
        }
        return HeaderSize(ReadPage(index)) ?? throw new ChapterUnreadableException($"Page {index} is not a supported image.");
    }

    /// <summary>The image's size from its header, without decoding pixels; null when unknown.</summary>
    public static (int Width, int Height)? HeaderSize(ReadOnlySpan<byte> bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
        return (codec.Info.Width, codec.Info.Height);
    }

    private static bool IsPage(ZipArchiveEntry entry)
    {
        if (entry.Name.Length == 0 || entry.Name.StartsWith('.')) return false;
        if (entry.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal)) return false;
        var extension = Path.GetExtension(entry.Name);
        return ImageExtensions.Any(known => string.Equals(known, extension, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose() => _zip.Dispose();
}
