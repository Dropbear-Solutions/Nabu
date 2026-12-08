using Microsoft.Playwright;
using Nabu.E2ETests.Infrastructure;

namespace Nabu.E2ETests;

/// <summary>
/// Not a test: makes the screenshots in <c>docs/images</c> for the README (OSS-02), from a real recording with the
/// extension of a small, made-up leave-request app. Run it on its own when the pages change:
/// <code>dotnet test tests/Nabu.E2ETests -c Release --filter "FullyQualifiedName~DocumentationScreenshots" -- xUnit.Explicit=only</code>
/// </summary>
public sealed class DocumentationScreenshots(ExtensionServerFixture fixture) : IClassFixture<ExtensionServerFixture>, IAsyncLifetime
{
    private const string Origin = "https://hr.example.com";

    private Browser _browser = null!;

    public async ValueTask InitializeAsync()
    {
        _browser = await Browser.LaunchAsync(withExtension: true);
        await _browser.Context.RouteAsync($"{Origin}/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = LeaveApp }));
    }

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact(Explicit = true)]
    public async Task Take_the_screenshots_for_the_readme()
    {
        var folder = Path.Combine(Paths.RepositoryRoot(), "docs", "images");
        Directory.CreateDirectory(folder);
        var server = fixture.Server;
        await ExtensionFlows.ConnectAsync(_browser, server, TestAccount.Owner);

        // Record: open the form, fill it in, send it.
        var app = await _browser.Context.NewPageAsync();
        await app.GotoAsync($"{Origin}/leave");
        var popup = await ExtensionFlows.StartRecordingAsync(_browser, app);
        await PauseAsync();
        await app.GetByRole(AriaRole.Button, new() { Name = "New request" }).ClickAsync();
        await PauseAsync();
        await app.GetByLabel("Type of leave").SelectOptionAsync("Annual leave");
        await PauseAsync();
        await app.GetByLabel("First day").FillAsync("12 January 2027");
        await app.Keyboard.PressAsync("Tab");
        await PauseAsync();
        await app.GetByLabel("Last day").FillAsync("16 January 2027");
        await app.Keyboard.PressAsync("Tab");
        await PauseAsync();
        await app.GetByLabel("Note for your manager").FillAsync("Family holiday, booked last year.");
        await app.Keyboard.PressAsync("Tab");
        await PauseAsync();
        await app.GetByRole(AriaRole.Button, new() { Name = "Send request" }).ClickAsync();
        await app.WaitForURLAsync($"{Origin}/leave/sent", new() { WaitUntil = WaitUntilState.Commit });
        await Assertions.Expect(app.GetByRole(AriaRole.Heading, new() { Name = "Request sent" })).ToBeVisibleAsync();
        await PauseAsync();

        var editorOpened = _browser.Context.WaitForPageAsync(new() { Predicate = p => p.Url.EndsWith("/edit", StringComparison.Ordinal), Timeout = 60_000 });
        await popup.Locator("#stop").ClickAsync();
        var editor = await editorOpened;
        await editor.SetViewportSizeAsync(1280, 900);
        await Assertions.Expect(editor.Locator(".step-card").First).ToBeVisibleAsync();
        await editor.Locator("#guide-title").FillAsync("Requesting annual leave");
        await editor.WaitForTimeoutAsync(1500);
        await Assertions.Expect(editor.GetByText("All changes saved")).ToBeVisibleAsync(new() { Timeout = 15_000 });

        // The image editor, blurring the employee number on the form.
        await editor.Locator(".step-card").Nth(2).Locator("button.btn[data-action='edit-image']").ClickAsync();
        await editor.GetByRole(AriaRole.Button, new() { Name = "Add blur" }).ClickAsync();
        await editor.WaitForTimeoutAsync(500);

        // The new blur box sits in the middle of the image: drag it over the employee number.
        var canvas = (await editor.Locator("#image-editor canvas.upper-canvas").BoundingBoxAsync())!;
        await editor.Mouse.MoveAsync(canvas.X + (canvas.Width / 2), canvas.Y + (canvas.Height / 2));
        await editor.Mouse.DownAsync();
        await editor.Mouse.MoveAsync(canvas.X + (canvas.Width * 0.33f), canvas.Y + (canvas.Height * 0.27f), new() { Steps = 10 });
        await editor.Mouse.UpAsync();
        await editor.WaitForTimeoutAsync(300);
        await editor.ScreenshotAsync(new() { Path = Path.Combine(folder, "editor.png") });
        await editor.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
        await editor.WaitForTimeoutAsync(1500);
        await Assertions.Expect(editor.GetByText("All changes saved")).ToBeVisibleAsync(new() { Timeout = 15_000 });

        // The guide as readers see it.
        var guideUrl = editor.Url[..^"/edit".Length];
        var viewer = await _browser.Context.NewPageAsync();
        await viewer.SetViewportSizeAsync(1280, 900);
        await viewer.GotoAsync(guideUrl);
        await viewer.Locator("img.step-image").First.WaitForAsync();
        await viewer.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await viewer.ScreenshotAsync(new() { Path = Path.Combine(folder, "viewer.png") });

        // Exports.
        await viewer.GetByRole(AriaRole.Button, new() { Name = "Export" }).ClickAsync();
        await viewer.ScreenshotAsync(new() { Path = Path.Combine(folder, "export.png"), Clip = new() { X = 0, Y = 0, Width = 1280, Height = 560 } });
        await viewer.Keyboard.PressAsync("Escape");

        // Search.
        var library = await _browser.Context.NewPageAsync();
        await library.SetViewportSizeAsync(1280, 700);
        // SQL Server updates its full-text index a few seconds after a change: search until the guide shows up.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await library.GotoAsync($"{server.BaseUrl}/?q=annual");
            if (await library.Locator(".guide-card").CountAsync() > 0)
            {
                break;
            }

            await library.WaitForTimeoutAsync(1000);
        }

        await Assertions.Expect(library.GetByRole(AriaRole.Link, new() { Name = "Requesting annual leave" })).ToBeVisibleAsync();
        await library.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await library.ScreenshotAsync(new() { Path = Path.Combine(folder, "search.png") });
    }

    private static Task PauseAsync() => Task.Delay(700, TestContext.Current.CancellationToken);

    /// <summary>A made-up HR app: a list of leave requests, a form for a new one, and a confirmation.</summary>
    private const string LeaveApp =
        """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <title>Leave - Example HR</title>
          <style>
            body { margin: 0; font: 15px/1.5 "Segoe UI", "Helvetica Neue", Arial, "Liberation Sans", sans-serif; color: #1f2933; background: #f4f6f8; }
            header { background: #0f766e; color: #fff; padding: 14px 32px; display: flex; gap: 32px; align-items: center; }
            header strong { font-size: 18px; }
            header span { opacity: .85; }
            main { max-width: 760px; margin: 32px auto; background: #fff; border-radius: 10px; padding: 28px 36px; box-shadow: 0 1px 3px rgba(0,0,0,.12); }
            h1 { font-size: 24px; margin: 0 0 18px; }
            table { width: 100%; border-collapse: collapse; margin-bottom: 22px; }
            th, td { text-align: left; padding: 10px 8px; border-bottom: 1px solid #e4e7eb; }
            th { font-size: 13px; color: #616e7c; font-weight: 600; }
            .ok { color: #0f766e; font-weight: 600; }
            label { display: block; font-weight: 600; margin: 14px 0 4px; }
            input, select, textarea { width: 100%; box-sizing: border-box; font: inherit; padding: 8px 10px; border: 1px solid #cbd2d9; border-radius: 6px; }
            .row { display: flex; gap: 16px; } .row > div { flex: 1; }
            button { font: inherit; font-weight: 600; background: #0f766e; color: #fff; border: 0; border-radius: 6px; padding: 10px 18px; margin-top: 20px; cursor: pointer; }
            .muted { color: #616e7c; }
          </style>
        </head>
        <body>
          <header><strong>Example HR</strong><span>Leave</span><span>Payslips</span><span>Profile</span></header>
          <main>
            <section id="list" hidden>
              <h1>Your leave</h1>
              <table>
                <tr><th>Dates</th><th>Type</th><th>Status</th></tr>
                <tr><td>3–4 Nov 2026</td><td>Sick leave</td><td class="ok">Approved</td></tr>
                <tr><td>18–29 Aug 2026</td><td>Annual leave</td><td class="ok">Approved</td></tr>
              </table>
              <p class="muted">You have 14 days of annual leave left this year.</p>
              <button type="button" id="new">New request</button>
            </section>
            <form id="form" hidden>
              <h1>New leave request</h1>
              <label for="employee">Employee number</label>
              <input id="employee" value="EMP-20481" readonly>
              <label for="type">Type of leave</label>
              <select id="type"><option>Choose…</option><option>Annual leave</option><option>Sick leave</option><option>Parental leave</option></select>
              <div class="row">
                <div><label for="from">First day</label><input id="from"></div>
                <div><label for="to">Last day</label><input id="to"></div>
              </div>
              <label for="note">Note for your manager</label>
              <textarea id="note" rows="3"></textarea>
              <button type="submit">Send request</button>
            </form>
            <section id="sent" hidden>
              <h1>Request sent</h1>
              <p>Your manager has been asked to approve your leave. You will get an email when they do.</p>
            </section>
          </main>
          <script>
            const show = (id) => { for (const s of ['list', 'form', 'sent']) document.getElementById(s).hidden = s !== id; };
            show(location.pathname === '/leave/sent' ? 'sent' : location.pathname === '/leave/new' ? 'form' : 'list');
            document.getElementById('new').addEventListener('click', () => { history.pushState({}, '', '/leave/new'); show('form'); });
            document.getElementById('form').addEventListener('submit', (e) => { e.preventDefault(); location.href = '/leave/sent'; });
          </script>
        </body>
        </html>
        """;
}
