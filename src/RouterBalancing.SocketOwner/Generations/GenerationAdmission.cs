using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Lease của một public admission, gồm generation và Holding capacity đã reserve.</summary>
public sealed class GenerationAdmission : IDisposable
{
    private readonly HoldingCapacityLimiter? _holdingCapacity;
    private readonly long _bodyBytes;
    private readonly Action<GenerationAdmission> _releaseSubmission;
    private readonly Action<GenerationAdmission> _releaseWriter;
    private int _released;
    private int _submissionCompleted;

    internal GenerationAdmission(GenerationClient generation, ulong admissionOrder,
        HoldingCapacityLimiter? holdingCapacity, long bodyBytes,
        Action<GenerationAdmission> releaseSubmission, Action<GenerationAdmission> releaseWriter)
    {
        Generation = generation;
        AdmissionOrder = admissionOrder;
        _holdingCapacity = holdingCapacity;
        _bodyBytes = bodyBytes;
        _releaseSubmission = releaseSubmission;
        _releaseWriter = releaseWriter;
    }

    internal long BodyBytes => _bodyBytes;

    /// <summary>Generation được gán nguyên tử tại thờii điểm admission.</summary>
    public GenerationClient Generation { get; }

    /// <summary>Admission order toàn cục, giữ nguyên nếu controlled rollback reassign request.</summary>
    public ulong AdmissionOrder { get; }

    /// <summary>Đánh dấu validation/submission đã xong; public writer vẫn được giữ tới terminal.</summary>
    public void MarkSubmissionCompleted()
    {
        if (Interlocked.Exchange(ref _submissionCompleted, 1) == 0)
            _releaseSubmission(this);
    }

    /// <summary>Trả Holding capacity và public-writer lease đúng một lần sau terminal/cancel.</summary>
    public void Dispose()
    {
        MarkSubmissionCompleted();
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _holdingCapacity?.Release(_bodyBytes);
            _releaseWriter(this);
        }
    }
}
