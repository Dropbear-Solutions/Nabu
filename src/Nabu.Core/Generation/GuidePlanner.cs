using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Core.Common;
using Nabu.Core.Guides;

namespace Nabu.Core.Generation;

/// <summary>A stored screenshot taken for an event.</summary>
public sealed record EventImage(string BlobKey, int Width, int Height);

/// <summary>An uploaded event and its screenshot, if it had one.</summary>
public sealed record PlannerEvent(RecordedEvent Event, EventImage? Image);

/// <summary>One step of a generated guide.</summary>
public sealed record PlannedStep(
    StepActionType ActionType,
    StepText Text,
    EventImage? Image,
    ImageRect? Highlight,
    string? TargetJson,
    string? PageUrl,
    string? PageTitle,
    string? TypedValue)
{
    /// <summary>DSK-01 (desktop recordings): the process the step happened in, in lower case; GEN-06 groups steps by it.</summary>
    public string? AppKey { get; init; }

    /// <summary>DSK-01 (desktop recordings): the app's display name, which names its section (GEN-06).</summary>
    public string? AppName { get; init; }
}

/// <summary>
/// GEN-06: a section heading, placed just before <c>Steps[FirstStep]</c>; its title is a page title or a site name, or for
/// a desktop recording an app's name (DSK-01).
/// </summary>
public sealed record PlannedSection(int FirstStep, string Title);

/// <summary>A generated guide before it is stored.</summary>
public sealed record GuidePlan(string Title, string? SourceDomain, IReadOnlyList<PlannedStep> Steps)
{
    /// <summary>GEN-06: the section headings, in order; none when the recording stayed on one page.</summary>
    public IReadOnlyList<PlannedSection> Sections { get; init; } = [];

    /// <summary>LIB-05, DSK-01: a desktop recording's first app (the one its title names); null for a browser recording.</summary>
    public string? SourceApp { get; init; }
}

/// <summary>
/// GEN-01 to GEN-04 and GEN-06: turns a recording's events into steps. Noise is merged first (GEN-03): a double-click
/// is one step; a click into a text field followed by typing is one Type step; a click followed by its select or
/// checkbox change is one step; a navigation caused by a click or a key press is part of it; clicks on the page
/// background or on elements with no size are dropped. Key presses (CAP-26), tab switches (CAP-11) and screenshots taken
/// on request (CAP-12) have rules of their own (see <see cref="MergeNoise"/>). Then each step gets template text
/// (GEN-02), the guide a title (GEN-04), and a recording that moved between pages or sites section headings (GEN-06,
/// see <see cref="Sections"/>).
/// <para>
/// DSK-01 to DSK-07 (ADR 0068): a desktop recording follows the same rules, with the clicked control (UI Automation) in
/// place of the page's element, window switches in place of tab switches, an excluded app as one "Used <b>app</b>" step
/// without a screenshot, highlights from physical pixels of the screenshot, and sections by app.
/// </para>
/// <para>
/// L10N-03: the title is written in the current UI culture, like the steps' text (see <see cref="ITextTemplates"/>).
/// </para>
/// </summary>
public sealed class GuidePlanner(IStepTextGenerator text, ITextTemplates l)
{
    public static readonly TimeSpan DoubleClickWindow = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan NavigationMergeWindow = TimeSpan.FromSeconds(10);

    /// <summary>CAP-26: the same key pressed again within this time is one step ("Press Tab 3 times").</summary>
    public static readonly TimeSpan KeyRepeatWindow = TimeSpan.FromSeconds(3);

    /// <summary>CAP-26: Enter on a button is followed by the click it causes within this time; the click is the step.</summary>
    public static readonly TimeSpan KeyActivationWindow = TimeSpan.FromSeconds(1);

    /// <summary>GEN-06: the fewest steps a page needs to get a section of its own; smaller groups join a neighbour.</summary>
    public const int MinSectionSteps = 2;

    /// <summary>DSK-04: the side of the highlight around a desktop click with no control to frame, in pixels at 100 %.</summary>
    public const int PointHighlightSize = 32;

    /// <summary>
    /// DSK-04: a control covering more than this share of the screenshot (an editor's whole text area, say) is not framed;
    /// the click point is.
    /// </summary>
    public const double MaxControlHighlightShare = 0.25;

    private static readonly JsonSerializerOptions TargetJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly HashSet<string> NonTextInputs = new(StringComparer.OrdinalIgnoreCase)
    {
        "checkbox", "radio", "button", "submit", "reset", "image", "file", "range", "color", "hidden",
    };

    private static readonly HashSet<string> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "add", "apply", "approve", "archive", "assign", "book", "buy", "cancel", "change", "check", "choose", "clone",
        "complete", "configure", "connect", "copy", "create", "delete", "disable", "download", "duplicate", "edit",
        "enable", "export", "file", "find", "generate", "import", "install", "invite", "join", "launch", "manage",
        "merge", "move", "open", "order", "pay", "post", "print", "publish", "register", "reject", "remove", "rename",
        "renew", "request", "reset", "restore", "review", "run", "save", "schedule", "send", "set", "share", "start",
        "stop", "submit", "subscribe", "sync", "transfer", "update", "upgrade", "upload", "verify", "view", "withdraw",
    };

    private static readonly HashSet<string> GenericLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "ok", "okay", "cancel", "close", "yes", "no", "next", "back", "previous", "continue", "done", "finish", "submit",
        "save", "apply", "confirm", "x", "menu", "more", "search", "go", "sign in", "log in", "login", "sign out",
        "log out", "logout", "home", "open", "edit", "view",
    };

    private static readonly HashSet<string> TwoLevelSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "gov.uk", "ac.uk", "com.au", "net.au", "org.au", "co.nz", "co.jp", "com.br", "co.za",
        "com.cn", "co.in", "com.mx", "com.sg",
    };

    /// <summary>English titles, for tests and hosts without resources.</summary>
    public GuidePlanner(IStepTextGenerator text)
        : this(text, EnglishTextTemplates.Instance)
    {
    }

    private enum PurposeKind
    {
        /// <summary>The label starts with a verb: "Submit expense".</summary>
        Verb,

        /// <summary>"New invoice".</summary>
        Create,

        /// <summary>A link, tab or menu item named after what it opens: "Holiday calendar".</summary>
        Open,
    }

    /// <summary>
    /// The guide <paramref name="events"/> make, recorded at <paramref name="recordedUtc"/> by a person in
    /// <paramref name="timeZone"/> (an IANA id; UTC when null), in the current culture (theirs, L10N-03).
    /// </summary>
    public GuidePlan Plan(IReadOnlyList<PlannerEvent> events, DateTime recordedUtc, string? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var drafts = MergeNoise(events.OrderBy(e => e.Event.Sequence));
        var steps = drafts.Take(Guide.MaxSteps).Select(ToStep).ToList();
        var domain = events.OrderBy(e => e.Event.Sequence).Select(e => HttpHost(e.Event.Url)).FirstOrDefault(h => h is not null);

        // DSK-01: a desktop recording has no site; its title names the first app instead ("How to … in Notepad").
        var app = domain is null ? steps.FirstOrDefault(s => s.ActionType != StepActionType.UsedApp && s.AppName is not null)?.AppName : null;
        return new GuidePlan(Title(steps, drafts, domain, app, recordedUtc, timeZone), domain, steps) { Sections = Sections(steps), SourceApp = app };
    }

    /// <summary>
    /// GEN-06 (ADR 0033): where a guide's section headings go and what they say.
    /// <list type="number">
    /// <item>Consecutive steps on the same page (same address up to the path: the query, the fragment and a final
    /// slash do not count) form a group; a step with no address stays in the group before it. DSK-01: in a desktop
    /// recording, consecutive steps in the same app (process) form a group.</item>
    /// <item>A group is named after the first page title among its steps, else after its site
    /// (<see cref="SiteName"/>); a desktop group after its app. Names are data from the recording, not generated text,
    /// so they need no translation.</item>
    /// <item>Neighbouring groups with the same name (ignoring case) become one: a single-page app often keeps its
    /// title while its address changes.</item>
    /// <item>A group of fewer than <see cref="MinSectionSteps"/> steps, or without a name, joins the group after it
    /// (the last one joins the group before it): a lone step is usually the click that leads to the next page.
    /// Neighbours with the same name are joined again.</item>
    /// <item>Headings are made only when at least two groups are left, so a recording of one page has none, and only
    /// when steps and headings together fit in <see cref="Guide.MaxSteps"/> rows.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<PlannedSection> Sections(IReadOnlyList<PlannedStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var groups = new List<PageGroup>();
        string? page = null;
        for (var i = 0; i < steps.Count; i++)
        {
            var key = PageKey(steps[i].PageUrl) ?? (steps[i].AppKey is { } app ? "app:" + app : null);
            if (groups.Count == 0 || (key is not null && !string.Equals(key, page, StringComparison.Ordinal)))
            {
                groups.Add(new PageGroup(i, 0, null));
                page = key;
            }

            var group = groups[^1];
            var name = steps[i].AppKey is not null ? CleanTitle(steps[i].AppName) : CleanTitle(steps[i].PageTitle);
            groups[^1] = group with { Count = group.Count + 1, Name = group.Name ?? name };
        }

        for (var g = 0; g < groups.Count; g++)
        {
            groups[g] = groups[g] with { Name = groups[g].Name ?? CleanTitle(SiteName(HttpHost(steps[groups[g].Start].PageUrl))) };
        }

        JoinSameNames(groups);
        var index = 0;
        while (index < groups.Count && groups.Count > 1)
        {
            var group = groups[index];
            if (group.Count >= MinSectionSteps && group.Name is not null)
            {
                index++;
            }
            else if (index + 1 < groups.Count)
            {
                groups[index + 1] = groups[index + 1] with { Start = group.Start, Count = groups[index + 1].Count + group.Count };
                groups.RemoveAt(index);
            }
            else
            {
                groups[index - 1] = groups[index - 1] with { Count = groups[index - 1].Count + group.Count };
                groups.RemoveAt(index);
            }
        }

        JoinSameNames(groups);
        return groups.Count < 2 || steps.Count + groups.Count > Guide.MaxSteps
            ? []
            : [.. groups.Select(g => new PlannedSection(g.Start, g.Name!))];
    }

    /// <summary>The highlight in image pixels for a box in CSS pixels on a screenshot of the viewport.</summary>
    public static ImageRect? Highlight(CssRect? box, RecordedEvent source, EventImage image)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(image);
        if (box is null || box.Width <= 0 || box.Height <= 0)
        {
            return null;
        }

        // The screenshot covers the viewport, so its width says how many image pixels make one CSS pixel; the
        // device pixel ratio is the fallback when the viewport size is unknown.
        var scale = source.Viewport is { Width: > 0 } viewport ? image.Width / viewport.Width : source.DevicePixelRatio;
        var rect = new ImageRect(
            (int)Math.Round(box.X * scale),
            (int)Math.Round(box.Y * scale),
            (int)Math.Round(box.Width * scale),
            (int)Math.Round(box.Height * scale));
        return rect.ClampTo(image.Width, image.Height);
    }

    /// <summary>
    /// DSK-04 (ADR 0068): the highlight of a desktop step, whose coordinates are physical pixels of the screenshot as it
    /// was uploaded (<see cref="RecordedEvent.Viewport"/> gives that size when the server has resized it since). It frames
    /// the clicked control, unless the control is unknown or covers much of the screenshot: then a square of
    /// <see cref="PointHighlightSize"/> pixels at the monitor's scale, centred on the click.
    /// </summary>
    public static ImageRect? DesktopHighlight(RecordedEvent source, EventImage image)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(image);
        var factor = source.Viewport is { Width: > 0 } viewport ? image.Width / viewport.Width : 1;
        var box = source.Control?.BoundingBox is { Width: > 0, Height: > 0 } control ? control : null;
        if (box is not null && source.Point is not null && box.Width * box.Height * factor * factor > MaxControlHighlightShare * image.Width * image.Height)
        {
            box = null;
        }

        if (box is null)
        {
            if (source.Point is not { } point)
            {
                return null;
            }

            var half = PointHighlightSize / 2.0 * (source.Capture?.Scale ?? 1);
            box = new CssRect(point.X - half, point.Y - half, 2 * half, 2 * half);
        }

        var rect = new ImageRect(
            (int)Math.Round(box.X * factor),
            (int)Math.Round(box.Y * factor),
            (int)Math.Round(box.Width * factor),
            (int)Math.Round(box.Height * factor));
        return rect.ClampTo(image.Width, image.Height);
    }

    /// <summary>GEN-04: a readable site name from a host, e.g. <c>expenses.example.com</c> gives "Example".</summary>
    public static string? SiteName(string? host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return null;
        }

        if (IPAddress.TryParse(host.Trim('[', ']'), out _) || !host.Contains('.', StringComparison.Ordinal))
        {
            return host;
        }

        var labels = host.Split('.');
        var lastTwo = string.Join('.', labels[^2..]);
        var name = labels.Length >= 3 && TwoLevelSuffixes.Contains(lastTwo) ? labels[^3] : labels[^2];
        return name.Length == 0 ? host : char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// GEN-03: merges what is one action into one step. Besides the rules in the class summary:
    /// <list type="bullet">
    /// <item>CAP-26: a key press without a combination (pressed in a password field, PRV-01) is no step; neither are
    /// Enter, Escape and Tab in a text field (Enter there commits the typing, which is its own step), unless Enter
    /// submitted the field's form: then it is a step after the typing ("Press Enter to submit"). The same key pressed
    /// again soon is one step with a count. Enter on a button is followed by the click it causes: the click is the
    /// step.</item>
    /// <item>CAP-11: switching through tabs without doing anything in them leaves only the last switch, and a switch
    /// back to the page the previous step was on is no step. A tab a click opened is not a switch: its page load is a
    /// navigation, which is part of the click.</item>
    /// <item>CAP-12: a screenshot taken on request is always a step.</item>
    /// <item>DSK-01: window switches follow the rules of tab switches (only where the person stopped counts; a switch
    /// back to the window of the previous step is no step).</item>
    /// <item>DSK-07: an excluded app is one "Used" step without a screenshot for as long as the person stays in it, and
    /// a window switch into it is part of that step.</item>
    /// </list>
    /// </summary>
    private static List<Draft> MergeNoise(IEnumerable<PlannerEvent> events)
    {
        var drafts = new List<Draft>();
        foreach (var (e, image) in events)
        {
            var last = drafts.Count > 0 ? drafts[^1] : null;
            switch (e.Type)
            {
                case RecordedEventType.Click or RecordedEventType.DoubleClick:
                    if (IsBlank(TargetOf(e)))
                    {
                        continue;
                    }

                    // CAP-26: Enter on a focused button or link, and the click it causes, are one click.
                    if (last is { Action: StepActionType.KeyPress, Keys: { Key: "Enter", HasCommandModifier: false } } && SameTarget(last.Source, e)
                        && e.Timestamp - last.Time <= KeyActivationWindow)
                    {
                        drafts.RemoveAt(drafts.Count - 1);
                        last = drafts.Count > 0 ? drafts[^1] : null;
                    }

                    if (last is { Action: StepActionType.Click, Checked: null } && SameTarget(last.Source, e)
                        && (e.Type == RecordedEventType.DoubleClick || e.Timestamp - last.Time <= DoubleClickWindow))
                    {
                        last.DoubleClick = true;
                        last.Time = e.Timestamp;
                        last.UseImage(image, e, preferNew: false);
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.Click, e, e.Timestamp) { DoubleClick = e.Type == RecordedEventType.DoubleClick }.WithImage(image, e));
                    break;

                case RecordedEventType.Input:
                    if (last is not null && SameTarget(last.Source, e)
                        && (last.Action == StepActionType.Type || (last is { Action: StepActionType.Click, DoubleClick: false, Checked: null } && IsTextField(TargetOf(last.Source)))))
                    {
                        last.BecomeType(e);
                        last.UseImage(image, e, preferNew: true);
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.Type, e, e.Timestamp).WithImage(image, e).BecomeType(e));
                    break;

                case RecordedEventType.Select or RecordedEventType.Check:
                    var action = e.Type == RecordedEventType.Select ? StepActionType.Select : StepActionType.Click;
                    if (last is not null && SameTarget(last.Source, e)
                        && (last is { Action: StepActionType.Click, DoubleClick: false } || last.Action == action))
                    {
                        last.BecomeChoice(e, action);
                        last.UseImage(image, e, preferNew: true);
                        continue;
                    }

                    drafts.Add(new Draft(action, e, e.Timestamp).WithImage(image, e).BecomeChoice(e, action));
                    break;

                case RecordedEventType.Navigate:
                    if (HttpHost(e.Url) is null && string.IsNullOrEmpty(e.Url))
                    {
                        continue;
                    }

                    // Caused by the click or key press just before it, or the page the previous step was already on.
                    if (last is not null
                        && ((last.Action is StepActionType.Click or StepActionType.KeyPress && e.Timestamp - last.Time <= NavigationMergeWindow)
                            || SameUrl(last.Source.Url, e.Url)))
                    {
                        last.LandedUrl = e.Url;
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.Navigate, e, e.Timestamp).WithImage(image, e));
                    break;

                case RecordedEventType.KeyPress:
                    // PRV-01: the server keeps no combination pressed in a password field. Enter, Escape and Tab in a
                    // text field belong to the typing, except Enter that submitted the field's form (CAP-26).
                    if (e.Keys is not { } keys || (!keys.HasCommandModifier && IsTextField(TargetOf(e)) && !e.Submits))
                    {
                        continue;
                    }

                    if (!e.Submits && last is { Action: StepActionType.KeyPress, Submits: false } && last.Keys == keys && SameTargetOrNone(last.Source, e)
                        && e.Timestamp - last.Time <= KeyRepeatWindow)
                    {
                        last.Presses++;
                        last.Time = e.Timestamp;
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.KeyPress, e, e.Timestamp) { Keys = keys, Submits = e.Submits }.WithImage(image, e));
                    break;

                case RecordedEventType.SwitchTab:
                    // Moving through tabs without doing anything in them: only where the person stopped counts.
                    if (last is { Action: StepActionType.SwitchTab })
                    {
                        drafts.RemoveAt(drafts.Count - 1);
                        last = drafts.Count > 0 ? drafts[^1] : null;
                    }

                    // Back to the page the previous step was on, or to the page its click opened (in a new tab, say).
                    if (last is not null && (SameUrl(last.Source.Url, e.Url) || SameUrl(last.LandedUrl, e.Url)))
                    {
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.SwitchTab, e, e.Timestamp).WithImage(image, e));
                    break;

                case RecordedEventType.Screenshot:
                    drafts.Add(new Draft(StepActionType.Screenshot, e, e.Timestamp).WithImage(image, e));
                    break;

                case RecordedEventType.SwitchWindow:
                    // DSK-01: as for tabs, only the window where the person stopped counts.
                    if (last is { Action: StepActionType.SwitchTab })
                    {
                        drafts.RemoveAt(drafts.Count - 1);
                        last = drafts.Count > 0 ? drafts[^1] : null;
                    }

                    if (last is not null && SameWindow(last.Source, e))
                    {
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.SwitchTab, e, e.Timestamp).WithImage(image, e));
                    break;

                case RecordedEventType.ExcludedApp:
                    // DSK-07: never a screenshot (the server drops any sent), one step while the person stays in the app.
                    if (last is { Action: StepActionType.SwitchTab } && SameApp(last.Source, e))
                    {
                        drafts.RemoveAt(drafts.Count - 1);
                        last = drafts.Count > 0 ? drafts[^1] : null;
                    }

                    if (last is { Action: StepActionType.UsedApp } && SameApp(last.Source, e))
                    {
                        last.Time = e.Timestamp;
                        continue;
                    }

                    drafts.Add(new Draft(StepActionType.UsedApp, e, e.Timestamp));
                    break;
            }
        }

        return drafts;
    }

    private PlannedStep ToStep(Draft draft)
    {
        var desktop = draft.Source.App;
        var description = new StepDescription
        {
            ActionType = draft.Action,
            IsDoubleClick = draft.DoubleClick,
            Target = TargetOf(draft.Source),
            Value = draft.Value,
            Masked = draft.Masked,
            IsOneTimeCode = draft.OneTimeCode,
            Option = draft.Option,
            Checked = draft.Checked,
            Url = draft.Source.Url,
            PageTitle = draft.Source.Title,
            Keys = draft.Keys,
            Platform = draft.Source.Platform,
            Presses = draft.Presses,
            App = desktop?.DisplayName,
            Submits = draft.Submits,
        };

        // A page (a navigation, a tab switch, a screenshot on request) has no element to point at; a key press points at
        // the element that had focus, if there was one.
        var highlight = draft.Action is StepActionType.Navigate or StepActionType.SwitchTab or StepActionType.Screenshot or StepActionType.UsedApp
            || draft.Image is null
            || (draft.Action == StepActionType.KeyPress && (TargetOf(draft.Source) is null || IsBlank(TargetOf(draft.Source))))
            ? null
            : desktop is not null
                ? DesktopHighlight(draft.ImageSource.Control is null && draft.ImageSource.Point is null ? draft.Source : draft.ImageSource, draft.Image)
                : Highlight(draft.ImageSource.Target?.BoundingBox ?? draft.Source.Target?.BoundingBox, draft.ImageSource, draft.Image);
        var target = desktop is not null ? DesktopTargetJson(draft.Source) : draft.Source.Target is null ? null : JsonSerializer.Serialize(
            new
            {
                draft.Source.Target.Tag,
                draft.Source.Target.Role,
                draft.Source.Target.Label,
                draft.Source.Target.Text,
                draft.Source.Target.Selector,
                draft.Source.Target.InputType,
                draft.Source.Target.BoundingBox,
                draft.Source.DevicePixelRatio,
                FrameNotReached = draft.Source.FrameNotReached ? true : (bool?)null,
            },
            TargetJson);

        // CAP-14 (ADR 0076): what was done inside a frame the extension could not reach is not known: the editor asks
        // for the step to be checked, and says why (StepTarget.FrameNotReached).
        var generated = text.Generate(description);
        return new PlannedStep(
            draft.Action,
            draft.Source.FrameNotReached ? generated with { NeedsReview = true } : generated,
            draft.Image,
            highlight,
            target,
            draft.Source.Url,
            draft.Source.Title,
            draft.Action == StepActionType.Type && !draft.Masked ? draft.Value : null)
        {
            AppKey = desktop?.ProcessName?.ToLowerInvariant() ?? desktop?.DisplayName?.ToLowerInvariant(),
            AppName = desktop?.DisplayName,
        };
    }

    /// <summary>
    /// DSK-02 (ADR 0068): what a desktop step stores in its target JSON: the app (process and display name), the control
    /// UI Automation described, how the screenshot was taken and where the click was. The window's title is the step's
    /// page title, which is masked like any (PRV-06); an excluded app has only its names.
    /// </summary>
    private static string DesktopTargetJson(RecordedEvent source) => JsonSerializer.Serialize(
        new
        {
            App = new { source.App!.ProcessName, source.App.Name },
            Control = source.Control is { } control
                ? new { control.Name, control.ControlType, control.AutomationId, control.ClassName, control.IsPassword, control.BoundingBox }
                : null,
            source.Capture,
            source.Point,
            source.Viewport,
        },
        TargetJson);

    /// <summary>
    /// GEN-04: "How to submit expense in Example", from the last click that says what the guide does; else "Guide for
    /// example.com — 6 Dec 2026". L10N-03: each form is one template; the words from the page stay as recorded.
    /// L10N-06 (ADR 0080): the date is the day the recorder's clock showed, written in their culture.
    /// </summary>
    private string Title(List<PlannedStep> steps, List<Draft> drafts, string? domain, string? app, DateTime recordedUtc, string? timeZone)
    {
        var site = SiteName(domain) ?? CleanTitle(app);
        for (var i = Math.Min(steps.Count, drafts.Count) - 1; i >= 0; i--)
        {
            if (PurposeOf(drafts[i]) is { } purpose)
            {
                var template = (purpose.Kind, site) switch
                {
                    (PurposeKind.Verb, null) => l["How to {0}"],
                    (PurposeKind.Verb, _) => l["How to {0} in {1}"],
                    (PurposeKind.Create, null) => l["How to create a new {0}"],
                    (PurposeKind.Create, _) => l["How to create a new {0} in {1}"],
                    (PurposeKind.Open, null) => l["How to open {0}"],
                    _ => l["How to open {0} in {1}"],
                };
                return Fit(template.Format(purpose.Words, site));
            }
        }

        var date = LocalDates.Medium(recordedUtc, timeZone);
        return Fit(domain is null ? l["Guide — {0}"].Format(date) : l["Guide for {0} — {1}"].Format(domain, date));
    }

    private static string Fit(string title) => title.Length <= Guide.TitleMaxLength ? title : title[..Guide.TitleMaxLength];

    /// <summary>
    /// What a click on a button, link, tab or menu item does: "Submit expense" gives "submit expense", "New invoice"
    /// gives "invoice" to create, a link to "Holiday calendar" gives it to open.
    /// </summary>
    private static (PurposeKind Kind, string Words)? PurposeOf(Draft draft)
    {
        if (draft.Action != StepActionType.Click || draft.Checked is not null || TemplateStepTextGenerator.Label(TargetOf(draft.Source)) is not { } label)
        {
            return null;
        }

        var words = label.Split(' ');
        if (words.Length > 6 || GenericLabels.Contains(label))
        {
            return null;
        }

        if (Verbs.Contains(words[0]))
        {
            return (PurposeKind.Verb, string.Join(' ', words.Select(Lower)));
        }

        if (words.Length > 1 && words[0].Equals("new", StringComparison.OrdinalIgnoreCase))
        {
            return (PurposeKind.Create, string.Join(' ', words.Skip(1).Select(Lower)));
        }

        return TemplateStepTextGenerator.Role(TargetOf(draft.Source)) is "link" or "tab" or "menuitem" ? (PurposeKind.Open, label) : null;
    }

    /// <summary>Lower-cases ordinary capitalised words but keeps acronyms such as PDF.</summary>
    private static string Lower(string word) =>
        word.Length > 1 && word.Skip(1).Any(char.IsUpper) ? word : word.ToLowerInvariant();

    private static bool IsBlank(EventTarget? target) =>
        target is not null
        && (target.Tag is "body" or "html" || target.BoundingBox is { } box && (box.Width <= 0 || box.Height <= 0));

    private static bool IsTextField(EventTarget? target) =>
        target is not null
        && (target.Tag == "textarea"
            || (target.Tag == "input" && (target.InputType is null || !NonTextInputs.Contains(target.InputType)))
            || target.Role is "textbox" or "searchbox");

    private static bool SameTarget(RecordedEvent a, RecordedEvent b)
    {
        if (TargetOf(a) is not { } left || TargetOf(b) is not { } right)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(left.Selector) || !string.IsNullOrEmpty(right.Selector))
        {
            return string.Equals(left.Selector, right.Selector, StringComparison.Ordinal);
        }

        return left.Tag == right.Tag && left.Label == right.Label && left.BoundingBox == right.BoundingBox;
    }

    /// <summary>The same element, or no element at all (a key pressed on the page itself).</summary>
    private static bool SameTargetOrNone(RecordedEvent a, RecordedEvent b) =>
        (TargetOf(a) is null || IsBlank(TargetOf(a))) && (TargetOf(b) is null || IsBlank(TargetOf(b))) || SameTarget(a, b);

    /// <summary>
    /// The element an event happened on: the page's element, or for a desktop event (DSK-02) its control described as
    /// one, with a role from its UI Automation control type and an identity made of its app, type and automation id (or
    /// name). The description is only for writing and merging steps; it is never stored.
    /// </summary>
    private static EventTarget? TargetOf(RecordedEvent e)
    {
        if (e.Control is not { } control)
        {
            return e.Target;
        }

        var identity = string.IsNullOrEmpty(control.AutomationId) ? "name:" + control.Name : "id:" + control.AutomationId;
        return new EventTarget
        {
            Role = DesktopRole(control.ControlType),
            Label = control.Name,
            Selector = $"uia:{e.App?.ProcessName}/{control.ControlType}/{identity}",
            InputType = control.IsPassword ? "password" : null,
            BoundingBox = control.BoundingBox,
        };
    }

    /// <summary>DSK-02: the role the templates know for a UI Automation control type; null for the others ("Click <b>x</b>").</summary>
    public static string? DesktopRole(string? controlType) => controlType?.ToLowerInvariant() switch
    {
        "button" or "splitbutton" => "button",
        "hyperlink" => "link",
        "tabitem" => "tab",
        "edit" or "document" => "textbox",
        "combobox" => "combobox",
        "checkbox" => "checkbox",
        "radiobutton" => "radio",
        "menuitem" => "menuitem",
        "listitem" => "option",
        "treeitem" => "treeitem",
        _ => null,
    };

    /// <summary>DSK-01: both events name the same app (by its process, else its name).</summary>
    private static bool SameApp(RecordedEvent a, RecordedEvent b) =>
        a.App is { } left && b.App is { } right
        && string.Equals(left.ProcessName ?? left.Name, right.ProcessName ?? right.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>DSK-01: both events happened in the same window of the same app.</summary>
    private static bool SameWindow(RecordedEvent a, RecordedEvent b) =>
        SameApp(a, b) && string.Equals(a.App!.WindowTitle, b.App!.WindowTitle, StringComparison.Ordinal);

    private static bool SameUrl(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    private static string? HttpHost(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.IdnHost.ToLowerInvariant() : null;

    /// <summary>GEN-06: what makes two addresses the same page: everything up to the path, without a final slash.</summary>
    private static string? PageKey(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') : null;

    /// <summary>A page title or site name as a section title: whitespace collapsed, at most <see cref="Step.SectionTitleMaxLength"/> characters.</summary>
    private static string? CleanTitle(string? title)
    {
        var clean = string.Join(' ', (title ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? null : clean.Length <= Step.SectionTitleMaxLength ? clean : clean[..Step.SectionTitleMaxLength].TrimEnd();
    }

    private static void JoinSameNames(List<PageGroup> groups)
    {
        for (var g = groups.Count - 1; g > 0; g--)
        {
            if (groups[g].Name is { } name && string.Equals(name, groups[g - 1].Name, StringComparison.OrdinalIgnoreCase))
            {
                groups[g - 1] = groups[g - 1] with { Count = groups[g - 1].Count + groups[g].Count };
                groups.RemoveAt(g);
            }
        }
    }

    /// <summary>GEN-06: steps <see cref="Start"/> to <see cref="Start"/> + <see cref="Count"/> − 1, on one page.</summary>
    private sealed record PageGroup(int Start, int Count, string? Name);

    /// <summary>A step being assembled from one or more events.</summary>
    private sealed class Draft(StepActionType action, RecordedEvent source, DateTimeOffset time)
    {
        public StepActionType Action { get; set; } = action;

        /// <summary>The event that describes the step (target, page).</summary>
        public RecordedEvent Source { get; set; } = source;

        public DateTimeOffset Time { get; set; } = time;

        public bool DoubleClick { get; set; }

        public string? Value { get; private set; }

        public bool Masked { get; private set; }

        public bool OneTimeCode { get; private set; }

        public string? Option { get; private set; }

        public bool? Checked { get; private set; }

        /// <summary>CAP-26: the key combination of a key press.</summary>
        public KeyCombination? Keys { get; init; }

        /// <summary>CAP-26: how many times the key was pressed in a row.</summary>
        public int Presses { get; set; } = 1;

        /// <summary>CAP-26: Enter in a text field that submitted its form.</summary>
        public bool Submits { get; init; }

        /// <summary>The page a navigation that is part of this step led to (a click on a link, perhaps in a new tab).</summary>
        public string? LandedUrl { get; set; }

        public EventImage? Image { get; private set; }

        /// <summary>The event the screenshot belongs to (its bounding box matches the image).</summary>
        public RecordedEvent ImageSource { get; private set; } = source;

        public Draft WithImage(EventImage? image, RecordedEvent from)
        {
            UseImage(image, from, preferNew: true);
            return this;
        }

        public void UseImage(EventImage? image, RecordedEvent from, bool preferNew)
        {
            if (image is not null && (preferNew || Image is null))
            {
                Image = image;
                ImageSource = from;
            }
        }

        public Draft BecomeType(RecordedEvent input)
        {
            Action = StepActionType.Type;
            Source = input;
            Time = input.Timestamp;
            Value = input.Masked ? null : input.Value;
            Masked = input.Masked;
            OneTimeCode = input.IsOneTimeCode;
            return this;
        }

        public Draft BecomeChoice(RecordedEvent change, StepActionType action)
        {
            Action = action;
            Source = change;
            Time = change.Timestamp;
            Option = change.Option;
            Checked = change.Type == RecordedEventType.Check ? change.Checked ?? true : null;
            return this;
        }
    }
}
