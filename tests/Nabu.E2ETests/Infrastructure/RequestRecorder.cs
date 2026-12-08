using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>
/// Keeps a copy of every request body the server receives, so a test can search the network payloads. It can also play
/// a network that goes away: <see cref="Drop"/> cuts the connections of the requests it picks before the server sees them.
/// </summary>
public sealed class RequestRecorder : IStartupFilter
{
    private readonly ConcurrentQueue<(string Path, byte[] Body)> _requests = new();
    private int _dropped;

    public IReadOnlyCollection<(string Path, byte[] Body)> Requests => _requests;

    /// <summary>When it returns true for a request, its connection is cut at once, as when the network goes away.</summary>
    public Func<HttpContext, bool>? Drop { get; set; }

    /// <summary>How many requests <see cref="Drop"/> has cut.</summary>
    public int Dropped => Volatile.Read(ref _dropped);

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (Drop is { } drop && drop(context))
            {
                Interlocked.Increment(ref _dropped);
                context.Abort();
                return;
            }

            if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            {
                context.Request.EnableBuffering();
                using var copy = new MemoryStream();
                await context.Request.Body.CopyToAsync(copy, context.RequestAborted);
                context.Request.Body.Position = 0;
                _requests.Enqueue((context.Request.Path.Value ?? string.Empty, copy.ToArray()));
            }

            await nextMiddleware(context);
        });
        next(app);
    };
}
