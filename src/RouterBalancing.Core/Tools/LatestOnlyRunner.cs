namespace RouterBalancing.Core.Tools;

/// <summary>Kết quả của một run: chỉ <see langword="true"/> khi caller được commit giá trị.</summary>
/// <typeparam name="T">Loại giá trị do run tạo ra.</typeparam>
/// <param name="IsLatest">Run vẫn là mới nhất và owner chưa bị dispose.</param>
/// <param name="Value">Giá trị do run tạo ra; có thể null theo nghĩa của caller.</param>
public readonly record struct LatestOnlyResult<T>(bool IsLatest, T? Value);

/// <summary>
/// Chạy các tác vụ thay thế nhau: run mới hủy run cũ và chỉ run mới nhất được commit.
/// Mỗi CTS được dispose bởi chính run sở hữu nó, nên cancellation không đua với disposal.
/// </summary>
public sealed class LatestOnlyRunner : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _current;
    private long _generation;
    private bool _disposed;

    /// <summary>
    /// Chạy <paramref name="operation"/>. Cancellation hoặc lỗi của run đã cũ trả
    /// <see cref="LatestOnlyResult{T}.IsLatest"/> = <see langword="false"/>; lỗi của run mới nhất
    /// vẫn được ném để caller xử lý. Sau dispose, operation mới không được gọi.
    /// </summary>
    public async Task<LatestOnlyResult<T>> RunAsync<T>(
        Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        CancellationTokenSource linked;
        long generation;
        lock (_gate)
        {
            if (_disposed) return new LatestOnlyResult<T>(false, default);
            _current?.Cancel();
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _current = linked;
            generation = ++_generation;
        }

        try
        {
            var value = await operation(linked.Token);
            lock (_gate)
            {
                return new LatestOnlyResult<T>(!_disposed && generation == _generation, value);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return new LatestOnlyResult<T>(false, default);
        }
        catch
        {
            lock (_gate)
            {
                if (_disposed || generation != _generation)
                    return new LatestOnlyResult<T>(false, default);
            }
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_current, linked)) _current = null;
            }
            linked.Dispose();
        }
    }

    /// <summary>Hủy run đang chờ và chặn run mới; idempotent.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _current?.Cancel();
        }
    }
}
