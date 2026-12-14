using Microsoft.AspNetCore.Http;

namespace TicketMasala.Web.Utilities;

/// <summary>
/// Inspects the first bytes of an upload and decides what the file actually is,
/// independently of the name it arrived with and the content type the client
/// claimed (T-40 / VULN-59).
///
/// An extension allowlist is a check on a string. A caller controls both that
/// string and the multipart part's Content-Type, so the only trustworthy input
/// is the bytes. This class answers two questions: does the content match the
/// extension, and what is the true MIME type to store and serve?
/// </summary>
public static class FileContentInspector
{
    /// <summary>How many bytes are needed to recognise every signature we accept.</summary>
    public const int HeaderLength = 16;

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] JpegSignature = { 0xFF, 0xD8, 0xFF };
    private static readonly byte[] Gif87 = "GIF87a"u8.ToArray();
    private static readonly byte[] Gif89 = "GIF89a"u8.ToArray();
    private static readonly byte[] Riff = "RIFF"u8.ToArray();
    private static readonly byte[] Webp = "WEBP"u8.ToArray();
    private static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();
    private static readonly byte[] ZipSignature = { 0x50, 0x4B, 0x03, 0x04 };

    // Executable containers. Never accepted, whatever the name claims.
    private static readonly byte[] MachO64 = { 0xCF, 0xFA, 0xED, 0xFE };
    private static readonly byte[] MachO32 = { 0xFE, 0xED, 0xFA, 0xCE };
    private static readonly byte[] MachOFat = { 0xCA, 0xFE, 0xBA, 0xBE };
    private static readonly byte[] ElfSignature = { 0x7F, 0x45, 0x4C, 0x46 };
    private static readonly byte[] MzSignature = { 0x4D, 0x5A };

    private static readonly Dictionary<string, string> CanonicalTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
    };

    /// <summary>The MIME type this extension is allowed to carry, or null if not allowed.</summary>
    public static string? CanonicalContentType(string? fileName)
    {
        var extension = Path.GetExtension(Path.GetFileName(fileName ?? string.Empty)).ToLowerInvariant();
        return CanonicalTypes.TryGetValue(extension, out var type) ? type : null;
    }

    /// <summary>
    /// Inspects an upload. Returns null when the content matches the extension,
    /// otherwise a message naming the mismatch — never the raw bytes, so a
    /// rejected payload cannot be replayed out of an error page.
    /// </summary>
    public static string? Validate(IFormFile file)
    {
        var safeName = Path.GetFileName(file.FileName ?? string.Empty);
        var extension = Path.GetExtension(safeName).ToLowerInvariant();

        if (!CanonicalTypes.TryGetValue(extension, out var expected))
        {
            // Extension allowlisting is the caller's job; nothing to compare against.
            return null;
        }

        using var stream = file.OpenReadStream();
        var header = new byte[HeaderLength];
        var read = ReadFully(stream, header);

        if (read == 0)
        {
            return "The uploaded file is empty.";
        }

        if (IsExecutable(header.AsSpan(0, read)))
        {
            return "Executable content is not accepted, whatever the file is named.";
        }

        var detected = Detect(header.AsSpan(0, read), stream);

        var expectsText = expected is "text/plain" or "text/csv";

        if (expectsText)
        {
            // Text extensions must carry text. A binary blob renamed .txt is the
            // classic way to smuggle a payload past an extension allowlist.
            if (detected == DetectedKind.Text)
            {
                stream.Position = 0;
                return ContainsBinary(stream) ? "The uploaded text file contains binary data." : null;
            }

            return detected == DetectedKind.Unknown
                ? "The uploaded file is not valid text: it contains binary data."
                : $"The content of '{safeName}' is {Describe(detected)}, not text. The file does not match its extension.";
        }

        if (detected == DetectedKind.Unknown)
        {
            return $"The content of '{safeName}' is not a recognised {expected}. The file does not match its extension.";
        }

        if (detected == DetectedKind.Text)
        {
            return $"The content of '{safeName}' is plain text but the extension expects {expected}. Upload it as .txt or .csv, or send the real file.";
        }

        if (!ContentMatchesExtension(detected, extension))
        {
            return $"The content of '{safeName}' is {Describe(detected)}, which does not match the extension '{extension}'.";
        }

        return null;
    }

    /// <summary>
    /// The type to store and serve. Derived from the bytes, never from the
    /// client-supplied multipart Content-Type, so the value a later sink trusts
    /// cannot be chosen by the uploader.
    /// </summary>
    public static string DetectContentType(IFormFile file)
    {
        using var stream = file.OpenReadStream();
        return DetectContentType(stream, file.FileName);
    }

    /// <summary>
    /// Same decision, taken from a stored file rather than an upload. Rows
    /// written before content inspection existed carry whatever type the
    /// uploader sent, so the serving path re-derives it instead of trusting the
    /// column. The stream is left where it was found.
    /// </summary>
    public static string DetectContentType(Stream stream, string? fileName = null)
    {
        var origin = stream.CanSeek ? stream.Position : 0;

        var header = new byte[HeaderLength];
        var read = ReadFully(stream, header);

        if (stream.CanSeek)
            stream.Position = origin;

        if (read == 0)
            return "application/octet-stream";

        var extension = Path.GetExtension(Path.GetFileName(fileName ?? string.Empty)).ToLowerInvariant();
        var detected = Detect(header.AsSpan(0, read), stream);

        return detected switch
        {
            DetectedKind.Png => "image/png",
            DetectedKind.Jpeg => "image/jpeg",
            DetectedKind.Gif => "image/gif",
            DetectedKind.Webp => "image/webp",
            DetectedKind.Pdf => "application/pdf",
            DetectedKind.Zip => extension is ".xlsx" or ".docx"
                ? CanonicalTypes[extension]
                : "application/zip",
            DetectedKind.Text => extension == ".csv" ? "text/csv" : "text/plain",
            _ => "application/octet-stream"
        };
    }

    private enum DetectedKind
    {
        Unknown,
        Png,
        Jpeg,
        Gif,
        Webp,
        Pdf,
        Zip,
        Text
    }

    private static DetectedKind Detect(ReadOnlySpan<byte> header, Stream full)
    {
        if (header.StartsWith(PngSignature)) return DetectedKind.Png;
        if (header.StartsWith(JpegSignature)) return DetectedKind.Jpeg;
        if (header.StartsWith(Gif87) || header.StartsWith(Gif89)) return DetectedKind.Gif;
        if (header.Length >= 12 && header.StartsWith(Riff) && header.Slice(8, 4).SequenceEqual(Webp)) return DetectedKind.Webp;
        if (header.StartsWith(PdfSignature)) return DetectedKind.Pdf;
        if (header.StartsWith(ZipSignature)) return DetectedKind.Zip;

        return LooksLikeText(header) ? DetectedKind.Text : DetectedKind.Unknown;
    }

    private static bool ContentMatchesExtension(DetectedKind detected, string extension) => detected switch
    {
        DetectedKind.Png => extension == ".png",
        DetectedKind.Jpeg => extension is ".jpg" or ".jpeg",
        DetectedKind.Gif => extension == ".gif",
        DetectedKind.Webp => extension == ".webp",
        DetectedKind.Pdf => extension == ".pdf",
        // An OOXML package is a zip; both accepted extensions carry one.
        DetectedKind.Zip => extension is ".docx" or ".xlsx",
        _ => false
    };

    private static bool IsExecutable(ReadOnlySpan<byte> header) =>
        header.StartsWith(MzSignature)
        || header.StartsWith(ElfSignature)
        || header.StartsWith(MachO64)
        || header.StartsWith(MachO32)
        || header.StartsWith(MachOFat);

    /// <summary>
    /// Text means: no NUL bytes and no control characters other than tab, CR
    /// and LF. HTML and script payloads are text, which is why text is only
    /// accepted for .txt and .csv — where it is served as text/plain and
    /// downloaded by name, not rendered.
    /// </summary>
    private static bool LooksLikeText(ReadOnlySpan<byte> header)
    {
        foreach (var b in header)
        {
            if (b == 0)
                return false;
            if (b < 0x09 || (b > 0x0D && b < 0x20))
                return false;
        }

        return true;
    }

    private static bool ContainsBinary(Stream stream)
    {
        var buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == 0)
                    return true;
            }
        }

        return false;
    }

    private static string Describe(DetectedKind kind) => kind switch
    {
        DetectedKind.Png => "a PNG image",
        DetectedKind.Jpeg => "a JPEG image",
        DetectedKind.Gif => "a GIF image",
        DetectedKind.Webp => "a WebP image",
        DetectedKind.Pdf => "a PDF document",
        DetectedKind.Zip => "an OOXML/zip package",
        DetectedKind.Text => "plain text",
        _ => "unrecognised binary content"
    };

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0)
                break;
            total += read;
        }

        return total;
    }
}
