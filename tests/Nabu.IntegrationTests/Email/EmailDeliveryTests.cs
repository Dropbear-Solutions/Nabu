using System.Net;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Jobs;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Email;

/// <summary>Mailpit, a local SMTP catcher with an HTTP API (acceptance criterion 2, SMTP provider).</summary>
public sealed class MailpitFixture : IAsyncLifetime
{
    private IContainer? _container;

    public string Host => _container!.Hostname;

    public int SmtpPort => _container!.GetMappedPublicPort(1025);

    public Uri ApiBase => new($"http://{_container!.Hostname}:{_container.GetMappedPublicPort(8025)}/api/v1/");

    public async ValueTask InitializeAsync()
    {
        _container = new ContainerBuilder("axllent/mailpit:latest")
            .WithPortBinding(1025, true)
            .WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/api/v1/messages")))
            .Build();
        await _container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

/// <summary>ADM-10: email is queued by the web app and delivered by the job queue through SMTP or Microsoft Graph.</summary>
public sealed class EmailDeliveryTests(SqlServerFixture sql, MailpitFixture mailpit) : IClassFixture<MailpitFixture>
{
    [Fact]
    public async Task Smtp_provider_delivers_queued_email()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Email:Provider"] = "Smtp";
        factory.Settings["Email:Smtp:Host"] = mailpit.Host;
        factory.Settings["Email:Smtp:Port"] = mailpit.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        factory.Settings["Email:Smtp:Security"] = "None";
        var recipient = $"smtp-{Guid.NewGuid():N}@example.com";

        await QueueAsync(factory, EmailTemplates.TestEmail(factory.Services.GetRequiredService<IStringLocalizer>(), recipient, "Smtp"));
        (await ProcessAsync(factory)).Should().BeTrue();

        using var http = new HttpClient { BaseAddress = mailpit.ApiBase };
        var json = await http.GetStringAsync(new Uri($"search?query=to:{recipient}", UriKind.Relative), TestContext.Current.CancellationToken);
        using var result = JsonDocument.Parse(json);
        var message = result.RootElement.GetProperty("messages").EnumerateArray().Should().ContainSingle().Subject;
        message.GetProperty("Subject").GetString().Should().Be("Nabu test email");
        message.GetProperty("From").GetProperty("Address").GetString().Should().Be("nabu@nabu.test");

        // ADR 0089: the logos arrive as inline parts the HTML shows by Content-ID, not as attachments.
        var full = await http.GetStringAsync(new Uri($"message/{message.GetProperty("ID").GetString()}", UriKind.Relative), TestContext.Current.CancellationToken);
        using var parts = JsonDocument.Parse(full);
        parts.RootElement.GetProperty("Inline").EnumerateArray().Select(p => p.GetProperty("ContentID").GetString()!.Trim('<', '>'))
            .Should().BeEquivalentTo("nabu-logo@nabu", "dropbear-solutions-logo@nabu");
        parts.RootElement.GetProperty("Attachments").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Graph_provider_posts_sendMail_through_the_job_queue()
    {
        var graph = new FakeGraph(HttpStatusCode.Accepted);
        await using var factory = GraphFactory(graph);

        var jobId = await QueueAsync(factory, EmailTemplates.TestEmail(factory.Services.GetRequiredService<IStringLocalizer>(), "graph@example.com", "Graph"));
        (await ProcessAsync(factory)).Should().BeTrue();

        graph.Requests.Should().ContainSingle();
        var (uri, body) = graph.Requests.Single();
        Uri.UnescapeDataString(uri.AbsolutePath).Should().Be("/v1.0/users/sender@nabu.test/sendMail");
        body.Should().Contain("graph@example.com").And.Contain("nabu-logo@nabu").And.Contain("dropbear-solutions-logo@nabu");

        var job = await GetJobAsync(factory, jobId);
        job.Status.Should().Be(JobStatus.Succeeded);
        job.PayloadJson.Should().Be("{}", "email payloads are erased once sent");
    }

    [Fact]
    public async Task Failures_are_retried_and_logged_without_the_message_body_or_secrets()
    {
        var graph = new FakeGraph(HttpStatusCode.InternalServerError);
        await using var factory = GraphFactory(graph);
        var message = new EmailMessage("graph@example.com", "Subject", "<p>BODY-SENTINEL-4711</p>", "BODY-SENTINEL-4711");

        var jobId = await QueueAsync(factory, message);
        (await ProcessAsync(factory)).Should().BeTrue();

        var job = await GetJobAsync(factory, jobId);
        job.Status.Should().Be(JobStatus.Pending);
        job.Attempts.Should().Be(1);
        job.LastError.Should().NotBeNullOrEmpty().And.NotContain("BODY-SENTINEL-4711");
        job.PayloadJson.Should().NotContain("BODY-SENTINEL-4711", "the queued payload is encrypted");
        factory.Logs.AllText.Should().Contain(jobId.ToString())
            .And.NotContain("BODY-SENTINEL-4711")
            .And.NotContain("client-secret-sentinel");
    }

    private NabuAppFactory GraphFactory(FakeGraph graph)
    {
        var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        graph.Use(factory);
        return factory;
    }

    private static async Task<Guid> QueueAsync(NabuAppFactory factory, EmailMessage message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var jobId = scope.ServiceProvider.GetRequiredService<IEmailQueue>().Queue(message);
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().SaveChangesAsync(TestContext.Current.CancellationToken);
        return jobId;
    }

    private static Task<bool> ProcessAsync(NabuAppFactory factory) =>
        factory.Services.GetRequiredService<JobProcessor>().ProcessNextAsync("test", TestContext.Current.CancellationToken);

    private static async Task<Job> GetJobAsync(NabuAppFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Jobs.AsNoTracking()
            .SingleAsync(j => j.Id == id, TestContext.Current.CancellationToken);
    }
}
