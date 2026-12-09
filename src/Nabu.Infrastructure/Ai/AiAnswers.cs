namespace Nabu.Infrastructure.Ai;

// AI-02 to AI-05 (ADR 0062): the shapes of the AI's answers. AiGateway asks for exactly these as a JSON schema, and each
// Check says, in English for the AI, what makes an answer unusable (AiGateway then asks once more).

/// <summary>AI-02: the step-text prompt's answer.</summary>
public sealed record StepTextAnswer(IReadOnlyList<StepTextItem>? Steps)
{
    /// <summary>The longest instruction the AI may write.</summary>
    public const int MaxTextLength = 1000;

    public string? Check(IReadOnlySet<int> numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        if (Steps is null)
        {
            return "\"steps\" is missing.";
        }

        if (Steps.FirstOrDefault(s => !numbers.Contains(s.Number)) is { } unknown)
        {
            return $"there is no step {unknown.Number}.";
        }

        if (Steps.GroupBy(s => s.Number).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            return $"step {twice.Key} is there twice.";
        }

        return Steps.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Text) || s.Text.Length > MaxTextLength) is { } bad
            ? $"the text of step {bad.Number} is empty or longer than {MaxTextLength} characters."
            : null;
    }
}

public sealed record StepTextItem(int Number, string? Text);

/// <summary>AI-03: the guide-overview prompt's answer.</summary>
public sealed record GuideOverviewAnswer(string? Title, string? Description, string? Summary)
{
    public const int MaxDescriptionLength = 2000;

    public string? Check()
    {
        if (string.IsNullOrWhiteSpace(Title) || AiMarkup.ToPlain(Title).Length > Core.Guides.Guide.TitleMaxLength)
        {
            return $"the title is empty or longer than {Core.Guides.Guide.TitleMaxLength} characters.";
        }

        if (Description is { Length: > MaxDescriptionLength } || Summary is { Length: > MaxDescriptionLength })
        {
            return $"the description or summary is longer than {MaxDescriptionLength} characters.";
        }

        return null;
    }
}

/// <summary>AI-05: the tips prompt's answer.</summary>
public sealed record TipsAnswer(IReadOnlyList<string>? Prerequisites, IReadOnlyList<StepNote>? Tips, IReadOnlyList<StepNote>? Warnings)
{
    /// <summary>The most notes of each kind kept from one answer.</summary>
    public const int MaxEach = 3;

    public const int MaxTextLength = 500;

    public string? Check(int stepCount)
    {
        var notes = (Tips ?? []).Concat(Warnings ?? []).ToList();
        if (notes.FirstOrDefault(n => n.AfterStep < 1 || n.AfterStep > stepCount) is { } misplaced)
        {
            return $"there is no step {misplaced.AfterStep} (the guide has {stepCount}).";
        }

        var texts = notes.Select(n => n.Text).Concat(Prerequisites ?? []);
        return texts.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > MaxTextLength)
            ? $"a note is empty or longer than {MaxTextLength} characters."
            : null;
    }
}

public sealed record StepNote(int AfterStep, string? Text);

/// <summary>AI-04: the control-label prompt's answer; no label when the AI could not tell.</summary>
public sealed record ControlLabelAnswer(string? Label, string? Text)
{
    public const int MaxLabelLength = 100;

    public string? Check()
    {
        if (string.IsNullOrWhiteSpace(Label))
        {
            return null;
        }

        if (Label.Length > MaxLabelLength)
        {
            return $"the label is longer than {MaxLabelLength} characters.";
        }

        return string.IsNullOrWhiteSpace(Text) || Text.Length > StepTextAnswer.MaxTextLength
            ? $"the text is empty or longer than {StepTextAnswer.MaxTextLength} characters."
            : null;
    }
}
