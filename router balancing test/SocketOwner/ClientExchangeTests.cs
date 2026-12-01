using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Requests;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra vòng đời ownership và first-dispatch của ClientExchange.</summary>
public sealed class ClientExchangeTests
{
    [Fact]
    public void Reassign_OnlyNeverDispatchedPendingRequest_PreservesIdentityAndAdvancesRevision()
    {
        var target = Guid.NewGuid();
        var exchange = CreateExchange();

        exchange.Accept(isStream: false);
        exchange.BeginReassign(target);
        exchange.StartInternalAttempt();

        Assert.Equal("req-1", exchange.RequestId);
        Assert.Equal(target, exchange.GenerationId);
        Assert.Equal(1UL, exchange.OwnershipRevision);
        Assert.Equal(1U, exchange.InternalAttempt);
        Assert.Equal(ClientExchangeState.Submitting, exchange.State);
        Assert.Equal(42UL, exchange.AdmissionOrder);
        Assert.False(exchange.EverDispatched);
    }

    [Fact]
    public void Reassign_ParkedRequestThatAlreadyDispatched_IsRejected()
    {
        var exchange = CreateExchange();
        exchange.Accept(isStream: true);
        exchange.MarkDispatched();
        exchange.MarkParked();

        Assert.True(exchange.EverDispatched);
        Assert.Equal(ClientExchangeState.Pending, exchange.State);
        Assert.Throws<InvalidOperationException>(() => exchange.BeginReassign(Guid.NewGuid()));
    }

    [Fact]
    public void ResponseStarted_IsTrackedIndependentlyOfRequestState()
    {
        var exchange = CreateExchange();
        exchange.Accept(isStream: true);

        exchange.MarkResponseStarted();

        Assert.True(exchange.PublicResponseStarted);
        Assert.True(exchange.IsStream);
        Assert.Equal(ClientExchangeState.Pending, exchange.State);
    }

    private static ClientExchange CreateExchange() => new(
        requestId: "req-1",
        generationId: Guid.NewGuid(),
        endpoint: ProxyEndpoint.Chat,
        body: [1, 2, 3],
        priority: RequestPriority.High,
        admissionOrder: 42,
        createdAt: DateTimeOffset.UtcNow);
}
