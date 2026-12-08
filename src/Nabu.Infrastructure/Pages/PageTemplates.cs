using Microsoft.Extensions.Localization;
using Nabu.Core.Pages;

namespace Nabu.Infrastructure.Pages;

/// <summary>PAG-05: a block a template starts a page with.</summary>
public sealed record TemplateBlock(PageBlockKind Kind, string Text, int? Level = null);

/// <summary>PAG-05: a page template, in the language of the person using it.</summary>
public sealed record PageTemplate(string Key, string Name, string Description, IReadOnlyList<TemplateBlock> Blocks);

/// <summary>
/// PAG-05 (ADR 0059): the page templates: a standard operating procedure, an onboarding checklist, a training manual,
/// a runbook and an IT ticket response. Each starts a page with headings and text to replace; guides, videos and files
/// are added where they belong. Written in the language of the person who makes the page.
/// </summary>
public static class PageTemplates
{
    public const string Blank = "blank";
    public const string Sop = "sop";
    public const string Onboarding = "onboarding";
    public const string Training = "training";
    public const string Runbook = "runbook";
    public const string TicketResponse = "ticket-response";

    public static IReadOnlyList<PageTemplate> All(IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        static TemplateBlock H(string text, int level = 2) => new(PageBlockKind.Heading, text, level);
        static TemplateBlock T(string text) => new(PageBlockKind.Text, text);
        return
        [
            new(Blank, l["Blank page"], l["Start from nothing."], []),
            new(Sop, l["Standard operating procedure"], l["Purpose, scope, roles and the procedure, step by step."],
            [
                H(l["Purpose"]),
                T(l["Why this procedure exists and what it achieves."]),
                H(l["Scope"]),
                T(l["Who and what this procedure applies to, and what it does not cover."]),
                H(l["Roles and responsibilities"]),
                T(l["Who does what, and who to ask."]),
                H(l["Procedure"]),
                T(l["Add the guides for each part of the procedure below, in order."]),
                H(l["Records and review"]),
                T(l["What to keep, and when this procedure is reviewed next."]),
            ]),
            new(Onboarding, l["Onboarding checklist"], l["What a new colleague does in their first days, with the guides they need."],
            [
                H(l["Welcome"]),
                T(l["A few words for the new colleague, and who to ask for help."]),
                H(l["Day one"]),
                T(l["Accounts, equipment and the first things to set up. Add the guides for each."]),
                H(l["First week"]),
                T(l["The tools and tasks to learn this week."]),
                H(l["First month"]),
                T(l["What they should be able to do on their own by the end of the month."]),
            ]),
            new(Training, l["Training manual"], l["Lessons with their guides, and a summary to check what was learnt."],
            [
                H(l["Introduction"]),
                T(l["What this training covers, and what the reader can do afterwards."]),
                H(l["Lesson 1"]),
                T(l["Explain the lesson, then add the guides that show it."]),
                H(l["Lesson 2"]),
                T(l["Explain the lesson, then add the guides that show it."]),
                H(l["Summary"]),
                T(l["The key points, and where to learn more."]),
            ]),
            new(Runbook, l["Runbook"], l["What to do when something goes wrong: checks, fixes and escalation."],
            [
                H(l["When to use this runbook"]),
                T(l["The alert or symptom that leads here."]),
                H(l["First checks"]),
                T(l["What to look at first, with the guides for each check."]),
                H(l["Fixes"]),
                T(l["The known fixes, from the safest to the most disruptive."]),
                H(l["Escalation"]),
                T(l["Who to call when the fixes do not work, and what to tell them."]),
            ]),
            new(TicketResponse, l["IT ticket response"], l["A reply to a common request, with the guide that solves it."],
            [
                H(l["The request"]),
                T(l["What the person asked for, in their words."]),
                H(l["What to do"]),
                T(l["Add the guide that solves it."]),
                H(l["If this does not help"]),
                T(l["What else to try, and how to reply to this ticket."]),
            ]),
        ];
    }

    public static PageTemplate? Find(string? key, IStringLocalizer l) =>
        All(l).FirstOrDefault(t => string.Equals(t.Key, key ?? Blank, StringComparison.Ordinal));
}
