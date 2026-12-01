namespace RouterBalancing.SocketOwner.Handoff;

/// <summary>Bằng chứng generation cũ đã quiescent cho đúng handoff/epoch.</summary>
/// <param name="HandoffId">Handoff được cấp certificate.</param>
/// <param name="HandoffEpoch">Epoch fence message cũ.</param>
/// <param name="GenerationId">Generation đã seal.</param>
/// <param name="SealedEpoch">Epoch tại quiescent point.</param>
/// <param name="CertificateRevision">Revision tăng đơn điệu của certificate.</param>
public sealed record DrainCertificate(Guid HandoffId, ulong HandoffEpoch, Guid GenerationId,
    ulong SealedEpoch, ulong CertificateRevision);
