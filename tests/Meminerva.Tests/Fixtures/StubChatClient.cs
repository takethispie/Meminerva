using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Meminerva.Tests.Fixtures;

/// <summary>A deterministic, offline IChatClient: verifies the LLM path without a network.</summary>
public sealed class StubChatClient : IChatClient
{
    public const string ResponseText =
        "Charges the customer then notifies them via the notifier. " +
        "[M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)] " +
        "[M:Shop.Orders.OrderService.Charge(System.Decimal)]\nConcept: Ordering";

    private readonly string _response;

    public StubChatClient() : this(ResponseText)
    {
    }

    /// <summary>Scripted variant, for exercising response shapes the default reply does not have.</summary>
    public StubChatClient(string response) => _response = response;

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = new();

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
    {
        Requests.Add(messages.ToList());
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _response)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        yield break;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
