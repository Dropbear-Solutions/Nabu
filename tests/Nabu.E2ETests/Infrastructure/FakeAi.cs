using Microsoft.Extensions.AI;
using Nabu.Infrastructure.Ai;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>
/// A11Y-01, AI-02: an AI provider that answers every request with new text for step 1, in place of
/// <see cref="IAiClientFactory"/>, the only way Nabu reaches a provider. Nothing leaves the test process, so the AI
/// panel can show a suggestion on a network with no route out (DEP-12).
/// </summary>
public sealed class FakeAi : IAiClientFactory
{
    public const string StepText = """{"steps": [{"number": 1, "text": "Click the **Book a desk** button at the top of the page"}]}""";

    public IChatClient Create(AiConnection connection, string model) => new Client();

    private sealed class Client : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, StepText))
            {
                Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 50 },
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Nabu does not stream AI answers.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
