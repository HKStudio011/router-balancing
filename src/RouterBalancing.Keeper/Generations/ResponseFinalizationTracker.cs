namespace RouterBalancing.Keeper.Generations;

/// <summary>Đếm response/final outcome còn phụ thuộc Keeper, tách khỏi execution slot count.</summary>
public sealed class ResponseFinalizationTracker
{
    private int _count;

    /// <summary>Số response chưa finalize.</summary>
    public int UnsettledCount => _count;

    /// <summary>Đánh dấu một response bắt đầu phụ thuộc Keeper.</summary>
    public void Increment() => System.Threading.Interlocked.Increment(ref _count);

    /// <summary>Đánh dấu một response đã finalize; không cho count âm.</summary>
    public void Decrement()
    {
        var current = System.Threading.Interlocked.Decrement(ref _count);
        if (current < 0)
        {
            System.Threading.Interlocked.Increment(ref _count);
            throw new InvalidOperationException("Response finalization count cannot be negative.");
        }
    }
}
