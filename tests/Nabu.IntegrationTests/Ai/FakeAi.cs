using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Nabu.Infrastructure.Ai;

namespace Nabu.IntegrationTests.Ai;

/// <summary>
/// AI-08 (ADR 0062): an AI provider that records every request it gets and answers with the texts a test queued. It
/// replaces <see cref="IAiClientFactory"/>, the only way Nabu reaches a provider, so a test sees exactly what would
/// have left the server.
/// </summary>
public sealed class FakeAi : IAiClientFactory
{
    private readonly ConcurrentQueue<string> _answers = new();

    public ConcurrentQueue<FakeAiRequest> Requests { get; } = new();

    /// <summary>How many chat clients Nabu made: none at all while AI is off.</summary>
    public int ClientsMade => _clientsMade;

    private int _clientsMade;

    public long InputTokens { get; set; } = 100;

    public long OutputTokens { get; set; } = 50;

    /// <summary>Queues the next answers, one per call.</summary>
    public void Answer(params string[] texts)
    {
        foreach (var text in texts)
        {
            _answers.Enqueue(text);
        }
    }

    public void Reset()
    {
        _answers.Clear();
        Requests.Clear();
    }

    public IChatClient Create(AiConnection connection, string model)
    {
        Interlocked.Increment(ref _clientsMade);
        return new Client(this, connection, model);
    }

    private sealed class Client(FakeAi ai, AiConnection connection, string model) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            ai.Requests.Enqueue(new FakeAiRequest(connection, model, [.. messages], options));
            if (!ai._answers.TryDequeue(out var text))
            {
                throw new InvalidOperationException("The test queued no answer for this call.");
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
            {
                Usage = new UsageDetails { InputTokenCount = ai.InputTokens, OutputTokenCount = ai.OutputTokens },
            });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Nabu does not stream AI answers.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

/// <summary>One request as the provider would have received it.</summary>
public sealed record FakeAiRequest(AiConnection Connection, string Model, IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)
{
    /// <summary>Every piece of text in the request: the system prompt, the question and anything else.</summary>
    public string AllText => string.Join("\n", Messages.SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text));

    public IReadOnlyList<DataContent> Images => [.. Messages.SelectMany(m => m.Contents).OfType<DataContent>()];

    /// <summary>Anything that is neither text nor a picture (there should be none).</summary>
    public IReadOnlyList<AIContent> Other => [.. Messages.SelectMany(m => m.Contents).Where(c => c is not TextContent and not DataContent)];
}
