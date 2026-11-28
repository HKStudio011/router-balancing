using Grpc.Core;
using RouterBalancing.Contracts.Keeper.V1;
using KeeperControlGrpc = RouterBalancing.Contracts.Keeper.V1.KeeperControlService;
using ContractsRequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;
using CoreRequestPriority = RouterBalancing.Core.Engine.RequestPriority;
using Microsoft.Extensions.Hosting;
using RouterBalancing.Core.Engine;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Control plane tối thiểu cho single-generation handshake và observability.</summary>
public sealed class KeeperControlService(IRequestQueue queue, IExecutionList executions,
    IHostApplicationLifetime lifetime)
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

    /// <summary>Danh sách request còn trong priority queue cho UI relay.</summary>
    public override Task<QueuedList> ListQueued(StatusRequest request, ServerCallContext context)
    {
        var result = new QueuedList();
        result.Requests.AddRange(queue.Snapshot().Select(r => new QueuedReply
        {
            Id = r.Id,
            Model = r.Model,
            Priority = r.Priority switch
            {
                CoreRequestPriority.Highest => ContractsRequestPriority.Highest,
                CoreRequestPriority.High => ContractsRequestPriority.High,
                _ => ContractsRequestPriority.Normal,
            },
            Found = true,
        }));
        return Task.FromResult(result);
    }

    /// <summary>Đọc một request còn trong queue theo id.</summary>
    public override Task<QueuedReply> GetQueued(QueuedLookup request, ServerCallContext context)
    {
        var found = queue.Snapshot().FirstOrDefault(r => r.Id == request.RequestId);
        return Task.FromResult(found is null
            ? new QueuedReply { Found = false }
            : new QueuedReply
            {
                Id = found.Id,
                Model = found.Model,
                Priority = found.Priority switch
                {
                    CoreRequestPriority.Highest => ContractsRequestPriority.Highest,
                    CoreRequestPriority.High => ContractsRequestPriority.High,
                    _ => ContractsRequestPriority.Normal,
                },
                Found = true,
            });
    }

    /// <summary>Dừng process sau khi generation đã được phép retire.</summary>
    public override Task<Acknowledgement> Shutdown(HandoffCommand request, ServerCallContext context)
    {
        _ = Task.Run(lifetime.StopApplication);
        return Task.FromResult(new Acknowledgement { Accepted = true });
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
