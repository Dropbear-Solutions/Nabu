using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Nabu.Core.Guides;
using Nabu.Core.Pages;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// NFR-03 (ADR 0080): where the next page of the library starts, for keyset paging: the order, and the last item's
/// place in it (when it was last changed or made, or its title, and its ID). The next page is the items after that
/// place, found by the order's index however deep the list goes, and an item added or removed meanwhile shifts
/// nothing. Callers see it as an opaque string (<see cref="Encode"/>). Every order but "most viewed" has one; GUI-01's
/// "guides on this page first" has none either.
/// </summary>
public sealed record LibraryCursor(LibrarySort Sort, Guid Id, DateTime? Time, string? Title)
{
    /// <summary>The longest cursor taken: a title's worth and more.</summary>
    public const int MaxLength = 2048;

    private const string Format = "1";

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Whether a list in this order can be paged with a cursor.</summary>
    public static bool Supports(LibrarySort sort) => sort is not LibrarySort.MostViewed;

    /// <summary>The cursor after an item with these values, in this order; null for an order without one.</summary>
    public static LibraryCursor? After(LibrarySort sort, Guid id, string title, DateTime updatedUtc, DateTime createdUtc) => sort switch
    {
        LibrarySort.Newest or LibrarySort.Oldest => new(sort, id, updatedUtc, null),
        LibrarySort.Name or LibrarySort.NameDescending => new(sort, id, null, title),
        LibrarySort.Created or LibrarySort.CreatedOldest => new(sort, id, createdUtc, null),
        _ => null,
    };

    /// <summary>The cursor as callers see it: base64url, safe in a query string.</summary>
    public string Encode()
    {
        var key = Time is { } time ? time.Ticks.ToString(CultureInfo.InvariantCulture) : Title ?? string.Empty;
        return Base64Url.EncodeToString(Strict.GetBytes(string.Join('\n', Format, ((int)Sort).ToString(CultureInfo.InvariantCulture), Id.ToString("N"), key)));
    }

    /// <summary>Reads a cursor made by <see cref="Encode"/> for a list in <paramref name="sort"/>; false for anything else.</summary>
    public static bool TryParse(string? value, LibrarySort sort, [NotNullWhen(true)] out LibraryCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || !Supports(sort))
        {
            return false;
        }

        string text;
        try
        {
            text = Strict.GetString(Base64Url.DecodeFromChars(value));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        var parts = text.Split('\n', 4);
        if (parts.Length != 4 || parts[0] != Format
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var order) || order != (int)sort
            || !Guid.TryParseExact(parts[2], "N", out var id))
        {
            return false;
        }

        if (sort is LibrarySort.Name or LibrarySort.NameDescending)
        {
            cursor = new LibraryCursor(sort, id, null, parts[3]);
            return true;
        }

        if (!long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        cursor = new LibraryCursor(sort, id, new DateTime(ticks, DateTimeKind.Utc), null);
        return true;
    }

    /// <summary>The guides after the cursor, in its order (ties by ID, as the list orders them).</summary>
    public IQueryable<Guide> Filter(IQueryable<Guide> guides)
    {
        ArgumentNullException.ThrowIfNull(guides);
        var (id, time, title) = (Id, Time ?? default, Title ?? string.Empty);
        return Sort switch
        {
            LibrarySort.Oldest => guides.Where(g => g.UpdatedUtc > time || (g.UpdatedUtc == time && g.Id.CompareTo(id) > 0)),
            LibrarySort.Name => guides.Where(g => g.Title.CompareTo(title) > 0 || (g.Title == title && g.Id.CompareTo(id) > 0)),
            LibrarySort.NameDescending => guides.Where(g => g.Title.CompareTo(title) < 0 || (g.Title == title && g.Id.CompareTo(id) > 0)),
            LibrarySort.Created => guides.Where(g => g.CreatedUtc < time || (g.CreatedUtc == time && g.Id.CompareTo(id) > 0)),
            LibrarySort.CreatedOldest => guides.Where(g => g.CreatedUtc > time || (g.CreatedUtc == time && g.Id.CompareTo(id) > 0)),
            LibrarySort.Newest => guides.Where(g => g.UpdatedUtc < time || (g.UpdatedUtc == time && g.Id.CompareTo(id) > 0)),
            _ => throw new InvalidOperationException($"A list by {Sort} has no cursor."),
        };
    }

    /// <summary>The pages after the cursor, in its order (ties by ID, as the list orders them).</summary>
    public IQueryable<Page> Filter(IQueryable<Page> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var (id, time, title) = (Id, Time ?? default, Title ?? string.Empty);
        return Sort switch
        {
            LibrarySort.Oldest => pages.Where(p => p.UpdatedUtc > time || (p.UpdatedUtc == time && p.Id.CompareTo(id) > 0)),
            LibrarySort.Name => pages.Where(p => p.Title.CompareTo(title) > 0 || (p.Title == title && p.Id.CompareTo(id) > 0)),
            LibrarySort.NameDescending => pages.Where(p => p.Title.CompareTo(title) < 0 || (p.Title == title && p.Id.CompareTo(id) > 0)),
            LibrarySort.Created => pages.Where(p => p.CreatedUtc < time || (p.CreatedUtc == time && p.Id.CompareTo(id) > 0)),
            LibrarySort.CreatedOldest => pages.Where(p => p.CreatedUtc > time || (p.CreatedUtc == time && p.Id.CompareTo(id) > 0)),
            LibrarySort.Newest => pages.Where(p => p.UpdatedUtc < time || (p.UpdatedUtc == time && p.Id.CompareTo(id) > 0)),
            _ => throw new InvalidOperationException($"A list by {Sort} has no cursor."),
        };
    }
}
