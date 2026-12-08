using System.Net;
using System.Net.Http.Json;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>An application whose recording API allows only three calls per user per minute.</summary>
public sealed class LowRecordingLimitFixture(SqlServerFixture sql) : AppFixture(sql)
{
    public override ValueTask InitializeAsync()
    {
        Factory.Settings["RateLimiting:RecordingPermitLimit"] = "3";
        Factory.CaptureEmail = true;
        return base.InitializeAsync();
    }
}

/// <summary>SEC-11: recording uploads are limited per signed-in user, not per client address.</summary>
public sealed class RecordingRateLimitTests(LowRecordingLimitFixture app) : IClassFixture<LowRecordingLimitFixture>
{
    [Fact]
    public async Task Each_user_has_their_own_limit_even_from_the_same_address()
    {
        using var owner = new TestBrowser(app.Factory);
        await owner.SetupOwnerAsync(app.Factory);
        using var editor = await owner.AddMemberAsync(app.Factory, "editor@example.com", WorkspaceRole.Editor);
        var ownerToken = await owner.AntiforgeryTokenAsync();
        var editorToken = await editor.AntiforgeryTokenAsync();

        for (var i = 0; i < 3; i++)
        {
            (await Recorder.SendStartAsync(owner.Client, antiforgery: ownerToken)).StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var limited = await Recorder.SendStartAsync(owner.Client, antiforgery: ownerToken);
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();

        // Every test client shares one address: before the limiter ran after authentication, this was refused too.
        var start = await Recorder.SendStartAsync(editor.Client, antiforgery: editorToken);
        start.StatusCode.Should().Be(HttpStatusCode.Created);

        // Recording API v1.1 (ADR 0045) uploads with PUT, which counts too; reading the recording does not.
        var id = (await start.Content.ReadFromJsonAsync<RecordingDto>(TestContext.Current.CancellationToken))!.Id;
        var step = Recorder.V2(Recorder.Click(1, "Save", "#save"), order: 1);
        (await Recorder.PutStepAsync(editor.Client, id, Guid.NewGuid(), step, antiforgery: editorToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Recorder.PutStepAsync(editor.Client, id, Guid.NewGuid(), Recorder.V2(Recorder.Click(2, "Save", "#save2"), order: 2), antiforgery: editorToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Recorder.PutStepAsync(editor.Client, id, Guid.NewGuid(), Recorder.V2(Recorder.Click(3, "Save", "#save3"), order: 3), antiforgery: editorToken)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await editor.Client.GetAsync(new Uri($"/api/v1/recordings/{id}", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
