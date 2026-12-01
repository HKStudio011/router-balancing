using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.SocketOwner.Requests;

namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Áp dụng controlled withdrawal trước activation commit với fencing bảo thủ.</summary>
public sealed class HandoffRollbackService(ClientExchangeRegistry registry)
{
    /// <summary>
    /// Chuyển lại một batch Pending chưa từng dispatch. Unknown/stale/dispatched work làm handoff
    /// cần recovery và không request nào trong batch được reassign.
    /// </summary>
    public void Rollback(HandoffSession session, IReadOnlyList<RequestEnvelope> withdrawnRequests)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(withdrawnRequests);
        session.BeginRollback();
        if (!registry.TryReassignPendingBatch(withdrawnRequests,
            session.NewGenerationId, session.OldGenerationId))
        {
            session.RequireRecovery("Withdrawal contains unknown, stale, or dispatched request state.");
            return;
        }

        session.CompleteRollback();
    }
}
