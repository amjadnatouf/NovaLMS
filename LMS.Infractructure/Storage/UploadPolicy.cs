using Domain.Models.Exceptions;
using Microsoft.AspNetCore.Http;

namespace LMS.Infrastructure.Storage;

/// <summary>
/// Server-side rules for uploaded files. The browser's file name and content type are not trusted:
/// only listed extensions are accepted, and the stored content type comes from the extension.
/// Formats that can carry script when opened in a browser (SVG, HTML, XML, JS) are not accepted.
/// </summary>
public static class UploadPolicy
{
    /// <summary>Largest accepted file: 10 MB, the same limit the Blazor client applies.</summary>
    public const long MaxFileBytes = 10 * 1024 * 1024;

    private static readonly Dictionary<string, string> ContentTypesByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".zip"] = "application/zip",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp"
    };

    /// <summary>
    /// Validates the file and returns the content type to store for it.
    /// </summary>
    /// <exception cref="BadRequestException">The file is empty, too large or of a type that is not allowed.</exception>
    public static string Validate(IFormFile file)
    {
        ArgumentNullException.ThrowIfNull(file);

        if (file.Length <= 0)
            throw new BadRequestException("The file is empty.");

        if (file.Length > MaxFileBytes)
            throw new BadRequestException($"The file is larger than {MaxFileBytes / (1024 * 1024)} MB.");

        var extension = Path.GetExtension(file.FileName);
        if (string.IsNullOrEmpty(extension) || !ContentTypesByExtension.TryGetValue(extension, out var contentType))
            throw new BadRequestException($"Files of type '{extension}' are not allowed. Allowed types: {string.Join(", ", ContentTypesByExtension.Keys)}.");

        return contentType;
    }
}
