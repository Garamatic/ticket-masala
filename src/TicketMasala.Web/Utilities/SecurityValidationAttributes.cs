using System.ComponentModel.DataAnnotations;

namespace TicketMasala.Web.Utilities;

/// <summary>
/// Validate file upload size and extension against an explicit allowlist (T-40 / VULN-48).
/// </summary>
public class SafeFileUploadAttribute : ValidationAttribute
{
    public const long DefaultMaxFileSizeInMB = 10;

    public static readonly string[] DefaultAllowedExtensions =
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".pdf", ".txt", ".csv", ".docx", ".xlsx"
    };

    private readonly long _maxFileSize;
    private readonly string[] _allowedExtensions;

    public SafeFileUploadAttribute(long maxFileSizeInMB, params string[] allowedExtensions)
    {
        _maxFileSize = maxFileSizeInMB * 1024 * 1024; // Convert MB to bytes
        _allowedExtensions = allowedExtensions.Select(e => e.ToLowerInvariant()).ToArray();
    }

    public static string? ValidateFile(
        IFormFile file,
        long maxFileSizeInMB = DefaultMaxFileSizeInMB,
        string[]? allowedExtensions = null)
    {
        var maxBytes = maxFileSizeInMB * 1024 * 1024;
        var allowed = allowedExtensions ?? DefaultAllowedExtensions;

        if (file.Length > maxBytes)
        {
            return $"File size exceeds maximum allowed size of {maxFileSizeInMB} MB";
        }

        var safeName = Path.GetFileName(file.FileName ?? string.Empty);
        var extension = Path.GetExtension(safeName).ToLowerInvariant();
        if (string.IsNullOrEmpty(extension) || !allowed.Contains(extension))
        {
            return $"File type '{extension}' is not allowed. Allowed types: {string.Join(", ", allowed)}";
        }

        return null;
    }

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is not IFormFile file)
            return ValidationResult.Success;

        var error = ValidateFile(file, _maxFileSize / 1024 / 1024, _allowedExtensions);
        return error == null ? ValidationResult.Success : new ValidationResult(error);
    }
}
