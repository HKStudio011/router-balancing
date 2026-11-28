using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Lease của một public admission, gồm generation và Holding capacity đã reserve.</summary>
public sealed class GenerationAdmission : IDisposable
{
    private readonly HoldingCapacityLimiter? _holdingCapacity;
    private readonly long _bodyBytes;
    private int _released;

    internal GenerationAdmission(GenerationClient generation, ulong admissionOrder,
        HoldingCapacityLimiter? holdingCapacity, long bodyBytes)
    {
        Generation = generation;
        AdmissionOrder = admissionOrder;
        _holdingCapacity = holdingCapacity;
        _bodyBytes = bodyBytes;
    }

    /// <summary>Generation được gán nguyên tử tại thờii điểm admission.</summary>
    public GenerationClient Generation { get; }

    /// <summary>Admission order toàn cục, giữ nguyên nếu controlled rollback reassign request.</summary>
    public ulong AdmissionOrder { get; }

    /// <summary>Trả Holding capacity đúng một lần sau terminal/cancel.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _holdingCapacity?.Release(_bodyBytes);
    }
}
