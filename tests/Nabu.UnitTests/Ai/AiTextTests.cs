using System.Net;
using Nabu.Core.Ai;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Ai;

namespace Nabu.UnitTests.Ai;

/// <summary>
/// AI-02 to AI-08 (ADR 0062): what Nabu does with the AI's answers and its own prompts, without a provider: answers are
/// read and checked, their text can never become markup, prompts are versioned files with placeholders, and a
/// workspace's own endpoint reaches only public addresses unless the operator allows a host.
/// </summary>
public sealed class AiTextTests
{
    [Fact]
    public void The_AI_s_text_becomes_encoded_HTML_with_only_bold_paragraphs_and_lists()
    {
        AiMarkup.ToHtml("Click **Save** <script>alert(1)</script>").Should().Be("<p>Click <strong>Save</strong> &lt;script&gt;alert(1)&lt;/script&gt;</p>");
        AiMarkup.ToHtml("First line\nsecond line\n\n- one\n- **two**").Should().Be("<p>First line<br>second line</p><ul><li>one</li><li><strong>two</strong></li></ul>");
        AiMarkup.ToHtml("Intro\n- a\n- b").Should().Be("<p>Intro</p><ul><li>a</li><li>b</li></ul>");
        AiMarkup.ToHtml("[link](javascript:alert(1)) <a href=x>").Should().NotContain("<a");
        AiMarkup.ToHtml(null).Should().BeEmpty();
    }

    [Fact]
    public void A_title_is_plain_text_on_one_line()
    {
        AiMarkup.ToPlain("Submit a **claim**\n in  Expenses ").Should().Be("Submit a claim in Expenses");
    }

    [Theory]
    [InlineData("de-DE", "German (Germany)")]
    [InlineData("fr", "French")]
    [InlineData("en", "English")]
    [InlineData("xx-not-a-culture", "English")]
    [InlineData(null, "English")]
    public void The_prompt_names_the_guide_s_language(string? code, string name)
    {
        AiMarkup.LanguageName(code).Should().Be(name);
    }

    [Fact]
    public void An_answer_is_read_from_plain_JSON_a_code_fence_or_surrounding_words()
    {
        AiGateway.Read<StepTextAnswer>("""{"steps":[{"number":1,"text":"Click"}]}""", out _)!.Steps.Should().ContainSingle();
        AiGateway.Read<StepTextAnswer>("```json\n{\"steps\": []}\n```", out var fenced)!.Steps.Should().BeEmpty();
        fenced.Should().BeNull();
        AiGateway.Read<StepTextAnswer>("Sure! {\"steps\": [{\"number\": 2, \"text\": \"Type\"}]} Hope that helps.", out _)!.Steps![0].Number.Should().Be(2);

        AiGateway.Read<StepTextAnswer>("I cannot help with that.", out var none).Should().BeNull();
        none.Should().Be("it was not a JSON object.");
        AiGateway.Read<StepTextAnswer>("{\"steps\": [}", out var broken).Should().BeNull();
        broken.Should().StartWith("it was not valid JSON");
    }

    [Fact]
    public void Answers_are_checked_against_the_guide()
    {
        var numbers = new HashSet<int> { 1, 2, 3 };
        new StepTextAnswer([new StepTextItem(1, "Click")]).Check(numbers).Should().BeNull();
        new StepTextAnswer(null).Check(numbers).Should().Be("\"steps\" is missing.");
        new StepTextAnswer([new StepTextItem(9, "Click")]).Check(numbers).Should().Be("there is no step 9.");
        new StepTextAnswer([new StepTextItem(1, "a"), new StepTextItem(1, "b")]).Check(numbers).Should().Be("step 1 is there twice.");
        new StepTextAnswer([new StepTextItem(2, " ")]).Check(numbers).Should().Contain("empty");
        new StepTextAnswer([new StepTextItem(2, new string('x', StepTextAnswer.MaxTextLength + 1))]).Check(numbers).Should().Contain("longer");

        new GuideOverviewAnswer("Title", null, null).Check().Should().BeNull();
        new GuideOverviewAnswer("", "d", "s").Check().Should().Contain("title");
        new GuideOverviewAnswer(new string('t', Guide.TitleMaxLength + 1), null, null).Check().Should().Contain("title");

        new TipsAnswer(["Access"], [new StepNote(3, "Tip")], []).Check(3).Should().BeNull();
        new TipsAnswer(null, null, [new StepNote(4, "Careful")]).Check(3).Should().Be("there is no step 4 (the guide has 3).");
        new TipsAnswer([""], null, null).Check(3).Should().Contain("empty");

        new ControlLabelAnswer(null, null).Check().Should().BeNull("not knowing is an answer");
        new ControlLabelAnswer("Save", "Click **Save**").Check().Should().BeNull();
        new ControlLabelAnswer("Save", null).Check().Should().Contain("text");
    }

    [Fact]
    public void Every_prompt_is_a_versioned_template_with_a_system_and_a_user_part_in_the_guide_s_language()
    {
        AiPrompts.Names.Should().BeEquivalentTo(["step-text", "guide-overview", "tips", "control-label", "document"]);
        foreach (var name in AiPrompts.Names)
        {
            var prompt = AiPrompts.Default(name);
            prompt.Version.Should().BeGreaterThan(0, name);
            prompt.Source.Should().Be(AiPromptSource.Nabu);
            prompt.Label.Should().Be(name + "@" + prompt.Version);
            prompt.System.Should().Contain("{{language}}", "L10N-03: " + name).And.Contain("JSON");
            prompt.User.Should().NotBeEmpty();
            (prompt.System + prompt.User).Should().NotContain("[system]").And.NotContain("[user]");
        }
    }

    [Fact]
    public void A_workspace_s_own_prompt_is_read_and_filled_and_one_without_its_parts_is_refused()
    {
        var own = AiPrompts.Parse("tips", "version: 3\n[system]\nBe brief in {{language}}.\n[user]\n{{steps}} {{unknown}}", AiPromptSource.Workspace, 1)!;
        own.Version.Should().Be(3);
        own.Label.Should().Be("tips@workspace");
        var masker = new AiMasker(Nabu.Core.Privacy.DetectionOptions.Default);
        AiPrompts.Fill(own.System, new Dictionary<string, AiText> { ["language"] = masker.Text("French") }).Should().Be("Be brief in French.");
        AiPrompts.Fill(own.User, new Dictionary<string, AiText> { ["steps"] = masker.Text("mail bob@example.com") }).Should().Be("mail •••••• ", "values are masked, unknown placeholders empty");

        AiPrompts.Parse("tips", "Just do it", AiPromptSource.Workspace, 1).Should().BeNull();
        AiPrompts.Parse("tips", "[system]\nA", AiPromptSource.Workspace, 1).Should().BeNull();
        AiPrompts.Parse("tips", "[system]\nA\n[user]\nB", AiPromptSource.Workspace, 2)!.Version.Should().Be(2, "no version line takes Nabu's");
    }

    [Theory]
    [InlineData(AiProvider.None, null, null, null, null)]
    [InlineData(AiProvider.OpenAiCompatible, null, "gpt", "sk", null)]
    [InlineData(AiProvider.OpenAiCompatible, "http://ollama:11434/v1", "llama", null, null)]
    [InlineData(AiProvider.OpenAiCompatible, null, "gpt", null, "OpenAI itself needs an API key; for a local server such as Ollama, set the endpoint.")]
    [InlineData(AiProvider.OpenAiCompatible, "ftp://x", "gpt", "sk", "the endpoint must be an http:// or https:// address without a user name or password.")]
    [InlineData(AiProvider.OpenAiCompatible, "https://user:pw@x", "gpt", "sk", "the endpoint must be an http:// or https:// address without a user name or password.")]
    [InlineData(AiProvider.AzureOpenAi, null, "deployment", "key", "Azure OpenAI needs the resource's endpoint.")]
    [InlineData(AiProvider.Anthropic, null, "model", null, "this provider needs an API key.")]
    [InlineData(AiProvider.Anthropic, null, " ", "key", "a model is required.")]
    public void A_provider_s_settings_are_checked(AiProvider provider, string? endpoint, string? model, string? key, string? problem)
    {
        AiConnection.Check(provider, endpoint, model, key).Should().Be(problem);
    }

    [Fact]
    public void Endpoints_are_normalised_for_each_service()
    {
        AiClientFactory.OpenAiEndpoint(null).Should().Be(new Uri("https://api.openai.com/v1/"));
        AiClientFactory.OpenAiEndpoint("http://ollama:11434/v1").Should().Be(new Uri("http://ollama:11434/v1/"));
        AiClientFactory.AzureEndpoint("https://contoso.openai.azure.com").Should().Be(new Uri("https://contoso.openai.azure.com/openai/v1/"));
        AiClientFactory.AzureEndpoint("https://contoso.openai.azure.com/openai/v1").Should().Be(new Uri("https://contoso.openai.azure.com/openai/v1/"));
    }

    [Fact]
    public void A_workspace_s_endpoint_reaches_only_public_addresses_unless_the_operator_allows_its_host()
    {
        var options = new AiOptions();
        AiClientFactory.Allows(options, "api.example.com", IPAddress.Parse("93.184.216.34")).Should().BeTrue();
        AiClientFactory.Allows(options, "ollama", IPAddress.Parse("10.0.0.5")).Should().BeFalse();
        AiClientFactory.Allows(options, "metadata", IPAddress.Parse("169.254.169.254")).Should().BeFalse();
        AiClientFactory.Allows(options, "localhost", IPAddress.Loopback).Should().BeFalse();

        options.AllowedPrivateHosts.Add("Ollama.");
        AiClientFactory.Allows(options, "ollama", IPAddress.Parse("10.0.0.5")).Should().BeTrue();
        AiClientFactory.Allows(options, "other", IPAddress.Parse("10.0.0.6")).Should().BeFalse();
    }

    [Fact]
    public void The_picture_for_a_vision_model_is_the_highlight_with_room_around_it()
    {
        AiInputs.Around(new ImageRect(250, 200, 80, 30), 1, 400, 300).Should().Be(new SkiaSharp.SKRectI(50, 0, 400, 300));
        AiInputs.Around(new ImageRect(1000, 1000, 400, 100), 0.5, 2000, 2000).Should().Be(new SkiaSharp.SKRectI(300, 300, 900, 750));
        AiInputs.Around(null, 1, 400, 300).Should().Be(new SkiaSharp.SKRectI(0, 0, 400, 300));
    }

    [Fact]
    public void AI_is_off_unless_the_server_turns_it_on_and_a_server_provider_must_be_complete()
    {
        var off = new AiOptions();
        off.Enabled.Should().BeFalse();
        off.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(off)).Should().BeEmpty();

        var incomplete = new AiOptions { Enabled = true, Default = new AiProviderOptions { Provider = AiProvider.Anthropic, Model = "m" } };
        incomplete.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(incomplete)).Single().ErrorMessage.Should().Be("AI:Default: this provider needs an API key.");
    }
}
