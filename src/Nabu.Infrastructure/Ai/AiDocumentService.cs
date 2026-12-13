using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Ai;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Ai;

/// <summary>AI-06: what to make a document from.</summary>
/// <param name="GuideIds">The guides, in the order the document should follow.</param>
/// <param name="Template">A built-in page template's key, or the ID of one of the workspace's own (PAG-05), for the
/// document's outline.</param>
/// <param name="Instruction">What the person asks for, in their own words.</param>
/// <param name="FolderId">Where the page goes; the person's own space when null.</param>
public sealed record AiDocumentRequest(IReadOnlyList<Guid> GuideIds, string? Template, string? Instruction, Guid? FolderId);

/// <summary>AI-06: the draft page made, or why there is none.</summary>
public sealed record AiDocumentResult(Guid? PageId, string? Error, AiStatus? Status)
{
    public bool Succeeded => PageId is not null;
}

/// <summary>
/// AI-06 (ADR 0062): makes a draft page (PAG-01) from guides the person can read, following a page template's outline
/// (a built-in one, or one of the workspace's own, PAG-05 and ADR 0074) and their instruction. The AI writes headings and text from the guides as the person reads them (COL-04), masked
/// (AI-08: no screenshot is sent), in the person's language (L10N-03). The page starts as a draft in the person's own
/// space or the folder they chose, and ends with a "Sources" section holding each guide as a live block (PAG-03), so it
/// links back to them and shows them as they change. Nothing is published: the person reads and edits the draft first.
/// </summary>
public sealed partial class AiDocumentService(
    NabuDbContext db,
    AiGateway gateway,
    AiInputs inputs,
    IPermissionService permissions,
    GuideReaders readers,
    PageService pages,
    RichTextSanitizer sanitizer,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<AiDocumentService> logger)
{
    /// <summary>The most guides one document is made from.</summary>
    public const int MaxGuides = 10;

    /// <summary>The longest instruction a person may give.</summary>
    public const int MaxInstructionLength = 1000;

    /// <summary>The most steps sent of one guide.</summary>
    public const int MaxStepsPerGuide = 100;

    /// <summary>The longest text sent for one step or description.</summary>
    private const int MaxSentText = 1000;

    private static readonly JsonSerializerOptions PromptJson = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    /// <summary>Asks the AI for the document and saves it as a draft page owned by <paramref name="userId"/>.</summary>
    public async Task<AiDocumentResult> CreateAsync(Guid workspaceId, Guid userId, WorkspaceRole role, AiDocumentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!WorkspacePermissions.CanRecord(role))
        {
            return new AiDocumentResult(null, l["Viewers cannot create pages."], null);
        }

        var ids = request.GuideIds?.Distinct().ToList() ?? [];
        if (ids.Count == 0)
        {
            return new AiDocumentResult(null, l["Choose at least one guide."], null);
        }

        if (ids.Count > MaxGuides)
        {
            return new AiDocumentResult(null, l["Choose at most {0} guides.", MaxGuides], null);
        }

        var instruction = request.Instruction?.Trim() ?? string.Empty;
        if (instruction.Length > MaxInstructionLength)
        {
            return new AiDocumentResult(null, l["Write at most {0} characters.", MaxInstructionLength], null);
        }

        var template = PageTemplates.Find(request.Template, l) ?? await WorkspaceTemplateAsync(workspaceId, request.Template, cancellationToken);
        if (template is null)
        {
            return new AiDocumentResult(null, l["Choose one of the page templates."], null);
        }

        // COL-04, SEC-15: each guide as this person reads it, and only guides of this workspace they can read. A guide
        // they cannot read answers as one that does not exist.
        List<(Guid Id, ReadableGuide Guide)> sources = [];
        foreach (var id in ids)
        {
            if (await permissions.FindGuideAsync(id, userId, cancellationToken) is not { } access || access.Guide.WorkspaceId != workspaceId
                || await readers.ReadAsync(access.Guide, access.CanEdit, cancellationToken) is not { } readable)
            {
                return new AiDocumentResult(null, l["One of the guides was not found."], null);
            }

            sources.Add((id, readable));
        }

        // L10N-03: written in the person's language, as the page is (PageService.CreateAsync).
        var culture = await db.Users.Where(u => u.Id == userId).Select(u => u.Culture).SingleOrDefaultAsync(cancellationToken);
        var language = GuideLanguages.For(culture);
        var masker = await inputs.MaskerAsync(workspaceId, cancellationToken);
        var answer = await gateway.AskAsync<DocumentAnswer>(
            new AiAsk(workspaceId, userId, AiFeature.Document, AiPrompts.Document, new Dictionary<string, AiText>
            {
                ["language"] = masker.Text(AiMarkup.LanguageName(language)),
                ["template"] = masker.Text(template.Name),
                ["outline"] = masker.Text(Outline(template)),
                ["instruction"] = masker.Text(instruction.Length > 0 ? instruction : l["A document that brings these guides together."].Value),
                ["guides"] = GuidesJson(sources, masker),
            }, []),
            a => a.Check(),
            cancellationToken);
        if (answer.Value is not { } document)
        {
            return new AiDocumentResult(null, answer.Error, answer.Status);
        }

        var created = await pages.CreateAsync(workspaceId, userId, role, AiMarkup.ToPlain(document.Title), request.FolderId, PageTemplates.Blank, cancellationToken);
        if (!created.Succeeded)
        {
            return new AiDocumentResult(null, created.Error, answer.Status);
        }

        var page = created.Value!;
        var now = time.GetUtcNow().UtcDateTime;
        var order = 0;
        foreach (var block in document.Blocks!)
        {
            db.PageBlocks.Add(block.Type == "heading"
                ? Block(page.Id, order++, PageBlockKind.Heading, string.Empty, AiMarkup.ToPlain(block.Text), block.Level, null, now)
                : TextBlock(page.Id, order++, AiMarkup.ToHtml(block.Text), now));
        }

        // The page links back to its guides: each is a live block (PAG-03) under "Sources".
        db.PageBlocks.Add(Block(page.Id, order++, PageBlockKind.Heading, string.Empty, l["Sources"], 2, null, now));
        foreach (var (id, _) in sources)
        {
            db.PageBlocks.Add(Block(page.Id, order++, PageBlockKind.Guide, string.Empty, string.Empty, null, id, now));
        }

        await db.SaveChangesAsync(cancellationToken);
        LogDocumentCreated(page.Id, sources.Count, workspaceId, userId);
        return new AiDocumentResult(page.Id, null, answer.Status);
    }

    /// <summary>The most characters of a workspace template's text sent as the hint under a heading.</summary>
    private const int MaxHintLength = 300;

    /// <summary>
    /// PAG-05 (ADR 0074): a template of the workspace's own, by its ID, as an outline: its headings, and the text under
    /// them as hints. Its other blocks (guides, files, videos) are not outline, so they are left out.
    /// </summary>
    private async Task<PageTemplate?> WorkspaceTemplateAsync(Guid workspaceId, string? key, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(key, out var id)
            || await db.WorkspacePageTemplates.AsNoTracking().Where(t => t.Id == id && t.WorkspaceId == workspaceId)
                .Select(t => new { t.Name, t.Description, t.Content }).SingleOrDefaultAsync(cancellationToken) is not { } own)
        {
            return null;
        }

        var blocks = (PageSnapshot.FromJson(own.Content)?.Blocks ?? [])
            .Where(b => b.Kind == PageBlockKind.Heading || ((b.Kind is PageBlockKind.Text or PageBlockKind.Callout) && !string.IsNullOrWhiteSpace(b.Text)))
            .Select(b => b.Kind == PageBlockKind.Heading
                ? new TemplateBlock(PageBlockKind.Heading, b.Text, b.Level)
                : new TemplateBlock(PageBlockKind.Text, b.Text.Length > MaxHintLength ? b.Text[..MaxHintLength] : b.Text));
        return new PageTemplate(id.ToString(), own.Name, own.Description, [.. blocks]);
    }

    private PageBlock TextBlock(Guid pageId, int order, string html, DateTime now)
    {
        var text = sanitizer.Sanitize(html);
        return Block(pageId, order, PageBlockKind.Text, text.Html, text.Text, null, null, now);
    }

    private static PageBlock Block(Guid pageId, int order, PageBlockKind kind, string html, string text, int? level, Guid? guideId, DateTime now) => new()
    {
        PageId = pageId,
        SortOrder = order,
        Kind = kind,
        Html = html,
        Text = text,
        Level = level,
        GuideId = guideId,
        CreatedUtc = now,
        UpdatedUtc = now,
    };

    /// <summary>The template's headings and the hints under them, one per line, as the prompt's outline.</summary>
    private static string Outline(PageTemplate template)
    {
        if (template.Blocks.Count == 0)
        {
            return "(none: choose headings that suit the guides)";
        }

        var outline = new StringBuilder();
        foreach (var block in template.Blocks)
        {
            outline.AppendLine(block.Kind == PageBlockKind.Heading
                ? $"{new string('#', block.Level ?? 2)} {block.Text}"
                : $"  ({block.Text})");
        }

        return outline.ToString().TrimEnd();
    }

    /// <summary>The guides as the prompt takes them: title, description and rows, every value masked.</summary>
    private static AiText GuidesJson(IEnumerable<(Guid Id, ReadableGuide Guide)> sources, AiMasker masker)
    {
        var items = sources.Select(source =>
        {
            var rows = source.Guide.Rows.Where(s => s.DeletedUtc is null).ToList();
            var numbers = StepNumbers.Of(rows.Select(s => s.Kind));
            return new
            {
                title = masker.Text(source.Guide.Title).Value,
                description = masker.Text(Shorten(source.Guide.DescriptionText)).Value,
                rows = rows.Select((s, i) => new
                {
                    number = numbers[i],
                    kind = s.Kind.ToString(),
                    page = masker.Text(s.PageTitle).Value,
                    text = masker.Text(Shorten(s.InstructionText)).Value,
                }).Take(MaxStepsPerGuide),
            };
        });
        return masker.Text(JsonSerializer.Serialize(items, PromptJson));

        static string Shorten(string? text) => text is null ? string.Empty : text.Length > MaxSentText ? text[..MaxSentText] : text;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "AI-06: draft page {PageId} made from {Guides} guides in workspace {WorkspaceId} by {UserId}.")]
    private partial void LogDocumentCreated(Guid pageId, int guides, Guid workspaceId, Guid userId);
}
