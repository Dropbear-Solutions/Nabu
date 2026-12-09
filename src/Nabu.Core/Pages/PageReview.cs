using Nabu.Core.Guides;

namespace Nabu.Core.Pages;

/// <summary>
/// COL-04 for pages (ADR 0074, as ADR 0058 for guides): a review of one version of a page (<see cref="ItemReview.ItemId"/>
/// is stored as <c>PageId</c>).
/// </summary>
public sealed class PageReview : ItemReview;

/// <summary>COL-04 for pages: a reviewer of a page.</summary>
public sealed class PageReviewer : ItemReviewer;
