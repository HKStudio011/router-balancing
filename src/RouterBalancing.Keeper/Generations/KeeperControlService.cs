using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;
using KeeperControlGrpc = RouterBalancing.Contracts.Keeper.V1.KeeperControlService;
using RouterBalancing.Core.Engine;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Control plane tối thiểu cho single-generation handshake và observability.</summary>
public sealed class KeeperControlService(IRequestQueue queue, IExecutionList executions)
    : KeeperControlGrpc.KeeperControlServiceBase
{
    /// <summary>Negotiate protocol và execute capability của single generation.</summary>
    public override Task<HandshakeResponse> Handshake(HandshakeRequest request, ServerCallContext context)
    {
        var compatible = request.ProtocolMajor == 1;
        return Task.FromResult(new HandshakeResponse
        {
            Compatible = compatible,
            ProtocolMajor = 1,
            ProtocolMinor = 0,
            Capabilities = { "execute" },
            RejectionReason = compatible ? string.Empty : "Unsupported protocol major.",
        });
    }

    /// <summary>Trả snapshot queue/execution của generation hiện tại.</summary>
    public override Task<GenerationStatus> GetStatus(StatusRequest request, ServerCallContext context) =>
        Task.FromResult(new GenerationStatus
        {
            GenerationId = request.GenerationId,
            State = GenerationStatus.Types.State.Active,
            ReadyForIngress = true,
            DispatchAllowed = true,
            PendingCount = queue.Snapshot().Count,
            InFlightCount = executions.TotalInFlight,
            UnsettledResponseCount = executions.TotalInFlight,
            SchedulerActivityCount = 0,
            StatusRevision = 0,
        });
}
