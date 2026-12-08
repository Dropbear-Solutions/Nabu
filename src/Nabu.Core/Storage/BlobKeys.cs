using System.Text.RegularExpressions;

namespace Nabu.Core.Storage;

/// <summary>Builds and validates blob keys so that no key can escape the storage root or be guessed.</summary>
public static partial class BlobKeys
{
    public const int MaxLength = 256;

    [GeneratedRegex("^[a-z0-9][a-z0-9_\\-]*(/[a-z0-9][a-z0-9_\\-.]*)*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    public static bool IsValid(string? key) =>
        !string.IsNullOrEmpty(key)
        && key.Length <= MaxLength
        && !key.Contains("..", StringComparison.Ordinal)
        && KeyPattern().IsMatch(key);

    /// <summary>A folder to list: one or more key segments followed by <c>/</c>, such as <c>guides/</c>.</summary>
    public static bool IsValidFolder(string? folder) =>
        folder is { Length: > 1 } && folder[^1] == '/' && IsValid(folder[..^1]);

    public static void EnsureValid(string key)
    {
        if (!IsValid(key))
        {
            throw new ArgumentException("The blob key is not valid.", nameof(key));
        }
    }

    /// <summary>Creates a new random, unguessable key such as <c>images/1f0c…/4b9e….webp</c>.</summary>
    public static string New(string folder, Guid scope, string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        var key = $"{folder}/{scope:N}/{Guid.NewGuid():N}.{extension.TrimStart('.')}";
        EnsureValid(key);
        return key;
    }

    /// <summary>ADR 0027: the folder of content-addressed blobs.</summary>
    public const string ContentFolder = "sha256";

    /// <summary>The content address of <paramref name="data"/>: <c>sha256/{64 hex digits}.{extension}</c>.</summary>
    public static string ForContent(ReadOnlySpan<byte> data, string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        var key = $"{ContentFolder}/{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data))}.{extension.TrimStart('.')}";
        EnsureValid(key);
        return key;
    }

    /// <summary>Whether <paramref name="key"/> is a content address (it may be shared by many rows).</summary>
    public static bool IsContent(string? key) =>
        key is not null && key.StartsWith(ContentFolder + "/", StringComparison.Ordinal) && IsValid(key);

    public static string GetContentType(string key) => Path.GetExtension(key).ToUpperInvariant() switch
    {
        ".WEBP" => "image/webp",
        ".PNG" => "image/png",
        ".JPG" or ".JPEG" => "image/jpeg",
        ".PDF" => "application/pdf",
        ".ZIP" => "application/zip",
        ".JSON" => "application/json",
        _ => "application/octet-stream",
    };
}
