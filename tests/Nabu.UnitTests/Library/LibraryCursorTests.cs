using Nabu.Infrastructure.Guides;

namespace Nabu.UnitTests.Library;

/// <summary>
/// NFR-03 (ADR 0080): a library list's cursor says where the next page starts. It comes back as it was made, for the
/// order it was made in, and nothing else is taken for one.
/// </summary>
public sealed class LibraryCursorTests
{
    private static readonly Guid Id = Guid.Parse("01a25d3f-e5ba-787b-8dd7-66e521f50be2");
    private static readonly DateTime Updated = new DateTime(2027, 3, 10, 9, 0, 0, 123, DateTimeKind.Utc).AddTicks(4567);
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Theory]
    [InlineData(LibrarySort.Newest)]
    [InlineData(LibrarySort.Oldest)]
    [InlineData(LibrarySort.Name)]
    [InlineData(LibrarySort.NameDescending)]
    [InlineData(LibrarySort.Created)]
    [InlineData(LibrarySort.CreatedOldest)]
    public void NFR03_a_cursor_comes_back_as_it_was_made_for_its_own_order_ADR_0080(LibrarySort sort)
    {
        var cursor = LibraryCursor.After(sort, Id, "Café: «menus»\nand more", Updated, Created)!;
        var text = cursor.Encode();

        text.Should().MatchRegex("^[A-Za-z0-9_-]+$", "it goes in a query string as it is");
        LibraryCursor.TryParse(text, sort, out var back).Should().BeTrue();
        back.Should().Be(cursor);
        var byName = sort is LibrarySort.Name or LibrarySort.NameDescending;
        back!.Title.Should().Be(byName ? "Café: «menus»\nand more" : null);
        back.Time.Should().Be(byName ? null : sort is LibrarySort.Created or LibrarySort.CreatedOldest ? Created : Updated, "to the tick");

        foreach (var other in Enum.GetValues<LibrarySort>().Where(s => s != sort))
        {
            LibraryCursor.TryParse(text, other, out _).Should().BeFalse($"a cursor made for {sort} is not one for {other}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-cursor")]
    [InlineData("!!!")]
    [InlineData("MQowCjAxYTI1ZDNm")]
    public void NFR03_anything_else_is_not_a_cursor_ADR_0080(string? text) =>
        LibraryCursor.TryParse(text, LibrarySort.Newest, out _).Should().BeFalse();

    [Fact]
    public void NFR03_most_viewed_has_no_cursor_and_an_overlong_one_is_refused_ADR_0080()
    {
        LibraryCursor.Supports(LibrarySort.MostViewed).Should().BeFalse();
        LibraryCursor.After(LibrarySort.MostViewed, Id, "Title", Updated, Created).Should().BeNull();
        var overlong = LibraryCursor.After(LibrarySort.Name, Id, new string('x', LibraryCursor.MaxLength), Updated, Created)!.Encode();
        LibraryCursor.TryParse(overlong, LibrarySort.Name, out _).Should().BeFalse();
    }
}
