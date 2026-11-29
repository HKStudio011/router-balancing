using Grpc.Core;
using Microsoft.Extensions.Hosting;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Core.Engine;
using RouterBalancing.Keeper.Requests;
using KeeperControlGrpc = RouterBalancing.Contracts.Keeper.V1.KeeperControlService;
using ContractsRequestPriority = RouterBalancing.Contracts.Keeper.V1.RequestPriority;
using CoreRequestPriority = RouterBalancing.Core.Engine.RequestPriority;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Control plane cho handshake, queue observability và generation lifecycle.</summary>
public sealed class KeeperControlService : KeeperControlGrpc.KeeperControlServiceBase
{
    private readonly IRequestQueue _queue;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly KeeperLifecycle _lifecycle;
    private readonly KeeperPendingRequestRegistry _pendingRequests;

    /// <summary>Tạo control service dùng chung lifecycle/tracker của generation.</summary>
    public KeeperControlService(IRequestQueue queue, IExecutionList executions,
        ResponseFinalizationTracker responseTracker, DrainGate drainGate,
        KeeperPendingRequestRegistry pendingRequests, IHostApplicationLifetime lifetime)
    {
        _queue = queue;
        _lifetime = lifetime;
        _pendingRequests = pendingRequests;
        _lifecycle = new KeeperLifecycle(queue, executions, responseTracker,
            new KeeperDispatchGate(drainGate));
        _lifecycle.Activate();
    }

    /// <summary>Negotiate protocol và execute capability của single generation.</summary>
    public override Task<HandshakeResponse> Handshake(HandshakeRequest request, ServerCallContext context)
    {
        var compatible = request.ProtocolMajor == 1;
        return Task.FromResult(new HandshakeResponse
        {
            Compatible = compatible,
            ProtocolMajor = 1,
            ProtocolMinor = 0,
            Capabilities = { "execute", "hold", "seal", "activate", "withdraw" },
            RejectionReason = compatible ? string.Empty : "Unsupported protocol major.",
        });
    }

    /// <summary>Đưa new generation vào Holding, nhận request nhưng chưa dispatch.</summary>
    public override Task<GenerationStatus> OpenIngress(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.OpenIngress(request);

    /// <summary>Đóng ingress old nhưng tiếp tục drain queue.</summary>
    public override Task<GenerationStatus> CloseIngress(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.CloseIngress(request);

    /// <summary>Seal old tại quiescent point.</summary>
    public override Task<SealResponse> TrySeal(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.TrySeal(request);

    /// <summary>Mở dispatch cho new generation sau drain certificate.</summary>
    public override Task<GenerationStatus> Activate(ActivateRequest request, ServerCallContext context)
    {
        _lifecycle.Activate();
        return Task.FromResult(_lifecycle.GetStatus(request.Command.GenerationId));
    }

    /// <summary>Rút Pending chưa dispatch sau khi đã fence new Holding.</summary>
    public override Task<WithdrawPendingResponse> WithdrawPending(HandoffCommand request,
        ServerCallContext context) => _lifecycle.WithdrawPending(request, _pendingRequests);

    /// <summary>Reactivate old khi rollback trước commit.</summary>
    public override Task<GenerationStatus> Reactivate(HandoffCommand request, ServerCallContext context) =>
        _lifecycle.Reactivate(request);

    /// <summary>Danh sách request còn trong priority queue cho UI relay.</summary>
    public override Task<QueuedList> ListQueued(StatusRequest request, ServerCallContext context)
    {
        var result = new QueuedList();
        result.Requests.AddRange(_queue.Snapshot().Select(r => new QueuedReply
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
        var found = _queue.Snapshot().FirstOrDefault(r => r.Id == request.RequestId);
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
        _ = Task.Run(_lifetime.StopApplication);
        return Task.FromResult(new Acknowledgement { Accepted = true });
    }

    /// <summary>Trả snapshot queue/execution của generation hiện tại.</summary>
    public override Task<GenerationStatus> GetStatus(StatusRequest request, ServerCallContext context) =>
        Task.FromResult(_lifecycle.GetStatus(request.GenerationId));
}
