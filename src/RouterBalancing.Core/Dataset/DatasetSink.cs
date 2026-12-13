using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RouterBalancing.Core.Logging;
using RouterBalancing.Core.Settings;

namespace RouterBalancing.Core.Dataset;

/// <summary>
/// Ống export dataset JSONL (spec §7.6): <see cref="Capture"/> trên thread request chỉ đo size +
/// đẩy tham chiếu vào channel bounded — một writer task nền build dòng qua
/// <see cref="DatasetRecordBuilder"/> và append vào file thường/large/payload theo ngày UTC của FinishedAt:
/// <c>requests(-large|-payload)-YYYY-MM-DD.jsonl</c>, xoay ngày + purge theo retention.
/// Mọi lỗi chỉ log (fail-open, pattern <c>ApiMonitorStore.SafeLog</c>) — không bao giờ ném ra
/// caller, request đang phục vụ chạy bình thường dù đĩa hỏng. Lỗi IO đặt sink vào chế độ tắt:
/// <c>Capture</c> return ngay, không enqueue; lưu Settings (bất kỳ key nào) bật lại writer và
/// reset giới hạn log-một-lần cho từng điều kiện lỗi (spec §7.6).
/// </summary>
public sealed class DatasetSink : IDatasetSink, IAsyncDisposable
{
    /// <summary>Số record tối đa nằm chờ trong channel (bảo vệ RAM, spec §7.6).</summary>
    private const int QueueDepthLimit = 128;

    /// <summary>
    /// Tổng byte tối đa đang chờ trong queue — không có guard này thì 128 record × 1MB body
    /// là ~128MB RAM (spec §7.6). Soft cap: hai thread có thể cùng vượt qua check một nhịp.
    /// </summary>
    private const long QueueByteLimit = 32 * 1024 * 1024L;

    /// <summary>Mỗi điều kiện lỗi IO chỉ log tối đa bấy nhiêu lần — không spam mỗi dòng (spec §7.6).</summary>
    private const int MaxIoErrorLog = 1;

    /// <summary>Chờ writer drain khi dispose — đĩa đơ không được treo app exit.</summary>
    private const int DisposeTimeoutMs = 5000;

    // Tên artifact là ownership boundary của retention: hash chữ thường và extension đúng danh sách
    // do DatasetPayloadTransformer tạo; không suy rộng sang file có tên gần giống của người dùng.
    private static readonly Regex OwnedArtifactFileNameRegex = new(
        @"^(?:image|audio|file)-[0-9]{3}-[0-9a-f]{8}\.(?:png|jpg|gif|webp|bmp|tiff|svg|wav|mp3|m4a|ogg|flac|pdf|zip|txt|bin)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly IAppSettingsService _settings;
    private readonly ILogService _log;
    private Channel<DatasetCapture> _channel;

    /// <summary>Mutex bảo vệ <see cref="_writerTask"/> và linearize recovery, start, handoff, dispose.</summary>
    private readonly object _startGate = new();
    private Task? _writerTask;

    // Counter — Interlocked vì Capture (nhiều thread request) và writer task cập nhật song song.
    private int _recordsWritten;
    private int _skippedTooLarge;
    private int _skippedTruncated;
    private int _skippedEmpty;
    private int _skippedRefusal;
    private int _skippedQueueFull;
    private int _skippedSynthetic;
    private int _largeRecordsWritten;
    private int _payloadRecordsWritten;
    private int _externalizedPayloadCount;
    private long _externalizedPayloadBytes;
    private long _bytesWritten;

    /// <summary>Tổng byte đang nằm chờ trong queue — thêm ở Capture, trừ khi writer đọc.</summary>
    private long _pendingBytes;

    // Trạng thái file — chỉ writer task chạm (DisposeAsync không tự đóng: nó đợi writer thoát).
    private DateOnly _currentDay;
    private StreamWriter? _writer;
    private StreamWriter? _largeWriter;
    private StreamWriter? _payloadWriter;
    private string? _currentFile;
    private string? _currentDirectory;
    private bool _storageReady;
    private int _processing;
    private bool _handoff;

    // Capture đã dequeue nhưng chưa chuẩn bị được storage/mở file phải replay sau Settings recovery.
    private DatasetCapture? _pendingCapture;

    // Chế độ tắt sau lỗi IO — spec §7.6: "tắt cho tới khi Settings được lưu lại". Capture chạy trên
    // thread request nên hai cờ này truy cập qua Volatile. _disabled do writer đặt, do
    // OnSettingsChanged (thread gọi Set) xoá; _disposed do DisposeAsync đặt và không bao giờ xoá.
    private bool _disabled;
    private bool _disposed;

    // Save chỉ recovery failure đã publish trước nó. Generation chặn race save tăng counter nhưng
    // failure publish ngay sau đó rồi save mới vô tình xoá cờ disabled của failure đó.
    private int _settingsGeneration;
    private int _failureGeneration = -1;

    // Mỗi điều kiện lỗi một bộ đếm riêng, cùng cap MaxIoErrorLog (spec §7.6 "mỗi loại lỗi").
    // OnSettingsChanged reset cả ba để điều kiện lỗi còn tồn tại được log lại đúng một lần mới.
    private int _openErrorLogs;
    private int _purgeErrorLogs;
    private int _recordErrorLogs;

    /// <summary>
    /// Tạo sink — writer task khởi tạo lười ở capture đầu tiên thành công, nên export tắt
    /// từ đầu thì không tốn thread, không tạo thư mục (spec §7.6 "tắt thì không tốn gì").
    /// </summary>
    /// <param name="settings">Nguồn gate bật/tắt + đường dẫn đích + retention — đọc tại thời điểm dùng.</param>
    /// <param name="log">Log service — mọi lỗi chỉ về đây, không ra caller (contract fail-open).</param>
    /// <param name="time">Clock tương thích với caller; ngày của record được quyết định bởi FinishedAt.</param>
    public DatasetSink(IAppSettingsService settings, ILogService log, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);

        _settings = settings;
        _log = log;

        // FullMode.Wait (KHÔNG phải DropNewest): channel đầy báo về caller qua TryWrite=false
        // để sink tự đếm SkippedQueueFull — drop im lặng thì không có số nào cho UI.
        _channel = Channel.CreateBounded<DatasetCapture>(new BoundedChannelOptions(QueueDepthLimit)
        {
            FullMode = BoundedChannelFullMode.Wait,
        });

        // Spec §7.6 bắt buộc: lỗi IO chỉ tắt sink "cho tới khi Settings được lưu lại" — mọi lần
        // lưu settings (kể cả key khác) là lệnh chạy lại. Unsubscribe ở DisposeAsync, không rò
        // handler qua AppSettingsService (tuổi thọ bằng app).
        _settings.SettingsChanged += OnSettingsChanged;
    }

    /// <inheritdoc />
    public event Action Changed = delegate { };

    /// <inheritdoc />
    public DatasetStats Stats => new(
        Volatile.Read(ref _recordsWritten),
        Volatile.Read(ref _skippedTooLarge),
        Volatile.Read(ref _skippedTruncated),
        Volatile.Read(ref _skippedEmpty),
        Volatile.Read(ref _skippedRefusal),
        Volatile.Read(ref _skippedQueueFull),
        Volatile.Read(ref _skippedSynthetic),
        Interlocked.Read(ref _bytesWritten),
        _currentFile,
        Volatile.Read(ref _largeRecordsWritten),
        Volatile.Read(ref _payloadRecordsWritten),
        Volatile.Read(ref _externalizedPayloadCount),
        Interlocked.Read(ref _externalizedPayloadBytes));

    /// <inheritdoc />
    public bool HasPendingWork => _pendingCapture is not null || Interlocked.Read(ref _pendingBytes) > 0
        || Volatile.Read(ref _processing) != 0;

    /// <inheritdoc />
    public void Capture(DatasetCapture capture)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(capture);

            // Sink đã tắt vì lỗi IO (chờ Settings được lưu lại) hoặc đã dispose: return NGAY —
            // không enqueue và không đếm SkippedQueueFull. Hàng đợi "đầy" khi writer không rút là
            // trạng thái không có thật, đếm vào sẽ cho UI số vô nghĩa (review ruling round 1);
            // sau dispose channel complete, mọi counter phải đứng yên.
            if (Volatile.Read(ref _disabled) || Volatile.Read(ref _disposed) || Volatile.Read(ref _handoff))
            {
                return;
            }

            // Gate đọc ở MỖI request — bật/tắt trong Settings hiệu lực ngay, không cần restart (spec §7.6).
            if (!_settings.DatasetExportEnabled)
            {
                return;
            }

            var rawSize = RawSize(capture);

            // Guard byte: tổng đang chờ vượt 32MB → drop ngay thay vì giữ thêm tham chiếu body trong RAM.
            if (Interlocked.Read(ref _pendingBytes) + rawSize > QueueByteLimit)
            {
                Interlocked.Increment(ref _skippedQueueFull);
                InvokeChanged();
                return;
            }

            Interlocked.Add(ref _pendingBytes, rawSize);

            // TryWrite thủ công (không WriteAsync): channel đầy → drop + đếm thay vì chặn thread request.
            if (!_channel.Writer.TryWrite(capture))
            {
                Interlocked.Add(ref _pendingBytes, -rawSize);
                Interlocked.Increment(ref _skippedQueueFull);
                InvokeChanged();
                return;
            }

            EnsureStarted();
        }
        catch (Exception ex)
        {
            // Fail-open: bất kỳ lỗi nào ở entry point cũng không được nổ đường request.
            SafeLog(nameof(Capture), ex);
        }
    }

    /// <summary>Hoàn tất queue, chờ writer ghi nốt + đóng file rồi thoát.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            Task? writerTask;
            lock (_startGate)
            {
                // Linearize với handoff ở WriterLoopAsync.finally: dispose trước thì không có task
                // mới; handoff trước thì dispose capture đúng task mới để chờ bên dưới.
                Volatile.Write(ref _disposed, true);
                _settings.SettingsChanged -= OnSettingsChanged;
                _channel.Writer.TryComplete();
                writerTask = _writerTask;
                var hasRetainedWork = _pendingCapture is not null || Interlocked.Read(ref _pendingBytes) > 0;
                if ((writerTask is null || writerTask.IsCompleted) && hasRetainedWork)
                {
                    if (Volatile.Read(ref _disabled))
                    {
                        SafeLog("dispose", new InvalidOperationException(
                            "DatasetSink has retained records but its writer is disabled."));
                    }
                    else
                    {
                        // Capture có thể đã enqueue ngay trước EnsureStarted. Channel đã complete nên
                        // final writer chỉ drain rồi thoát, không mở lifetime mới sau dispose.
                        _writerTask = Task.Run(WriterLoopAsync);
                        writerTask = _writerTask;
                    }
                }
            }

            if (writerTask is not null)
            {
                // Chờ writer drain hết record còn lại + tự đóng file ở finally của loop; timeout để
                // đĩa đơ không treo app exit (task bị bỏ rơi — OS thu handle khi process kết thúc).
                var finished = await Task.WhenAny(writerTask, Task.Delay(DisposeTimeoutMs)).ConfigureAwait(false);
                if (finished != writerTask)
                {
                    SafeLog("dispose", new TimeoutException($"DatasetSink writer chưa thoát sau {DisposeTimeoutMs}ms."));
                }
            }
            if (HasPendingWork)
            {
                SafeLog("dispose pending records", new InvalidOperationException(
                    "DatasetSink dispose completed with pending records."));
            }
        }
        catch (Exception ex)
        {
            SafeLog(nameof(DisposeAsync), ex);
        }
    }

    /// <summary>Dừng nhận capture mới, drain rồi đóng file mà không dispose vĩnh viễn sink.</summary>
    public async ValueTask<bool> DrainForHandoffAsync()
    {
        Task? writerTask;
        lock (_startGate)
        {
            if (Volatile.Read(ref _disposed)) return false;
            Volatile.Write(ref _handoff, true);
            _channel.Writer.TryComplete();
            writerTask = _writerTask;
            if (writerTask is null && HasPendingWork && !Volatile.Read(ref _disabled))
            {
                _writerTask = Task.Run(WriterLoopAsync);
                writerTask = _writerTask;
            }
        }

        if (writerTask is not null)
            _ = await Task.WhenAny(writerTask, Task.Delay(DisposeTimeoutMs));

        lock (_startGate)
        {
            if (writerTask is not null && !writerTask.IsCompleted) return false;
            CloseFiles();
            return !HasPendingWork;
        }
    }

    /// <summary>Cho old generation tiếp tục capture sau rollback mà không bỏ pending work.</summary>
    public async ValueTask<bool> ResumeAfterHandoffAsync()
    {
        Task? oldWriter;
        lock (_startGate)
        {
            if (Volatile.Read(ref _disposed)) return false;
            if (!Volatile.Read(ref _handoff)) return true;
            oldWriter = _writerTask;
        }
        if (oldWriter is not null)
        {
            var finished = await Task.WhenAny(oldWriter, Task.Delay(DisposeTimeoutMs));
            if (finished != oldWriter) return false;
        }

        lock (_startGate)
        {
            if (Volatile.Read(ref _disposed)) return false;
            var remaining = new List<DatasetCapture>();
            while (_channel.Reader.TryRead(out var capture)) remaining.Add(capture);
            _channel = Channel.CreateBounded<DatasetCapture>(new BoundedChannelOptions(QueueDepthLimit)
            {
                FullMode = BoundedChannelFullMode.Wait,
            });
            foreach (var capture in remaining) _channel.Writer.TryWrite(capture);
            Volatile.Write(ref _handoff, false);
            _storageReady = false;
            _writerTask = null;
            if (HasPendingWork) EnsureStarted();
            return true;
        }
    }

    /// <summary>
    /// Khởi tạo writer task lười — thread-safe qua lock. Cho phép KHỞI ĐỘNG LẠI khi task trước đã
    /// completed (fail IO + Settings được lưu lại): reset field dưới lock rồi tạo task mới. Nếu chỉ
    /// early-return vì field khác null thì sink chết vĩnh viễn sau lỗi IO đầu tiên (review ruling).
    /// </summary>
    private void EnsureStarted()
    {
        lock (_startGate)
        {
            // Capture có thể đã qua gate trước khi failure/dispose publish; kiểm tra lại dưới lock
            // để request lỡ enqueue trong khoảng hở không tự tạo writer ngoài recovery/dispose.
            if (Volatile.Read(ref _disposed) || Volatile.Read(ref _disabled) || Volatile.Read(ref _handoff))
            {
                return;
            }

            if (_writerTask is { IsCompleted: true })
            {
                _writerTask = null;
            }

            if (_writerTask is not null)
            {
                return;
            }

            _writerTask = Task.Run(WriterLoopAsync);
        }
    }

    /// <summary>
    /// Settings được lưu lại (bất kể key nào) = lệnh "chạy lại" của spec §7.6: xoá cờ tắt và reset
    /// giới hạn log-one-per-condition để điều kiện lỗi (nếu đĩa vẫn hỏng) được log lại đúng MỘT lần
    /// mới. Writer khởi động lại qua Capture kế tiếp hoặc handoff của writer đang thoát — save
    /// không tự làm IO trên thread gọi Set.
    /// </summary>
    private void OnSettingsChanged()
    {
        var generation = Interlocked.Increment(ref _settingsGeneration);
        Volatile.Write(ref _openErrorLogs, 0);
        Volatile.Write(ref _purgeErrorLogs, 0);
        Volatile.Write(ref _recordErrorLogs, 0);

        lock (_startGate)
        {
            // Chỉ generation mới hơn failure đã publish mới recovery. Đọc/ghi dưới cùng gate với
            // PublishFailure làm transition nguyên tử: callback save cũ resume muộn không thể xoá
            // failure mới, và failure không thể chen giữa check và clear của một save hợp lệ.
            // Path hoặc recovery state được resolve lại trên writer thread, không đóng file trên
            // Settings caller. Nếu writer đã thoát, pending work phải tự đăng ký writer mới.
            _storageReady = false;
            if (generation > Volatile.Read(ref _failureGeneration))
            {
                Volatile.Write(ref _disabled, false);
                if (_pendingCapture is not null || Interlocked.Read(ref _pendingBytes) > 0)
                    EnsureStarted();
            }
        }
    }

    /// <summary>
    /// Vòng writer: kiểm tra thư mục đích TRƯỚC khi đọc để lỗi quyền/đường dẫn không nuốt mất
    /// record đang chờ. Ngày file và writer được chọn sau khi đọc, từ FinishedAt của từng record.
    /// </summary>
    private async Task WriterLoopAsync()
    {
        try
        {
            while (true)
            {
                if (Volatile.Read(ref _handoff) && !HasPendingWork) break;
                if (!EnsureDestinationDirectory())
                {
                    // _disabled đã được đặt TRƯỚC khi log — Capture mới return ngay cho tới khi
                    // Settings được lưu lại; record đang chờ vẫn nằm trong channel.
                    break;
                }

                DatasetCapture capture;
                if (_pendingCapture is { } pendingCapture)
                {
                    // Replay capture bị lỗi storage/open TRƯỚC mọi record trong channel để giữ thứ tự.
                    capture = pendingCapture;
                    _pendingCapture = null;
                }
                else if (!_channel.Reader.TryRead(out var dequeuedCapture))
                {
                    // Chưa có record: đợi tới khi có; false = channel đã complete → thoát vòng.
                    if (!await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    continue;
                }
                else
                {
                    capture = dequeuedCapture;
                }

                Process(capture);

                // Write failure LẶP lại đặt _disabled trong Process (đĩa hỏng dai dẳng) — dừng vòng
                // ở đây; hàng đợi giữ nguyên record chưa xử lý cho nỗ lực sau khi Settings lưu.
                if (Volatile.Read(ref _disabled))
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            // Writer task không được chết im lặng: log rồi thoát an toàn — request path không liên quan.
            SafeLog("writer loop", ex);
        }
        finally
        {
            CloseFiles();
            lock (_startGate)
            {
                // Task hiện tại chưa IsCompleted tới khi finally kết thúc; EnsureStarted của một
                // Capture trong cửa sổ này không thể tự restart. Trao quyền dưới cùng lock với
                // Dispose/EnsureStarted để queue không bị bỏ lại và không start sau dispose.
                _writerTask = null;
                if (!Volatile.Read(ref _disposed)
                    && !Volatile.Read(ref _handoff)
                    && !_channel.Reader.Completion.IsCompleted
                    && !Volatile.Read(ref _disabled))
                {
                    EnsureStarted();
                }
            }
        }
    }

    /// <summary>
    /// Xử lý một record trên thread writer: build dòng JSONL (parse/SHA-256 — việc nặng, không chạy
    /// trên thread request) rồi append vào file thường hoặc large theo phân loại của builder.
    /// Mọi exception đều log + drop record.
    /// </summary>
    private void Process(DatasetCapture capture)
    {
        Interlocked.Increment(ref _processing);
        try
        {
            // Record đã rời queue — trừ byte đang chờ (cùng công thức với Capture để counter về 0).
            // Nằm TRONG try: RawSize deref các field của capture, mà DatasetCapture là positional
            // record không validate ctor (caller có thể đưa null! / refactor tuột) — mọi lỗi input
            // bệnh hoạn phải đi đúng nhánh catch bên dưới, không được nổ lên writer loop
            // (review Important #1: một NRE ngoài try giết writer và cả record đang chờ trong queue).
            Interlocked.Add(ref _pendingBytes, -RawSize(capture));

            var recordDay = DateOnly.FromDateTime(capture.FinishedAt.UtcDateTime);
            if (!EnsureStorageForDay(recordDay, capture))
            {
                InvokeChanged();
                return;
            }

            var result = DatasetRecordBuilder.Build(capture);
            if (result.Skip is DatasetSkipReason reason)
            {
                CountSkip(reason);
                InvokeChanged();
                return;
            }

            var exportId = Guid.NewGuid().ToString("N");
            var transformed = DatasetPayloadTransformer.Transform(capture, exportId);
            if (transformed is not null)
            {
                var path = Path.Combine(_currentDirectory!, DatasetPaths.PayloadFileName(recordDay));
                StreamWriter writer;
                try
                {
                    // Manifest phải mở được TRƯỚC mọi artifact IO; nếu không, giữ capture để replay
                    // với exportId mới thay vì để lại artifact orphan rồi drop record ở catch chung.
                    writer = _payloadWriter ??= OpenWriter(path);
                }
                catch (Exception ex)
                {
                    RetainCaptureForReplay(capture);
                    PublishFailure();
                    LogOnce(ref _openErrorLogs, "open daily file", ex);
                    InvokeChanged();
                    return;
                }

                // V2 thay hoàn toàn đường v1: không fallback hay ghi trùng sang large khi có base64 large.
                WritePayload(capture, transformed, exportId, recordDay, writer);
            }
            else
            {
                var fileName = result.IsLargeRecord
                    ? DatasetPaths.LargeFileName(recordDay)
                    : DatasetPaths.FileName(recordDay);
                var path = Path.Combine(_currentDirectory!, fileName);
                StreamWriter writer;
                try
                {
                    if (result.IsLargeRecord)
                    {
                        writer = _largeWriter ??= OpenWriter(path);
                    }
                    else
                    {
                        writer = _writer ??= OpenWriter(path);
                    }
                }
                catch (Exception ex)
                {
                    // Open khác write: capture chưa có nơi ghi nên phải giữ nguyên để replay, không drop.
                    RetainCaptureForReplay(capture);
                    PublishFailure();
                    LogOnce(ref _openErrorLogs, "open daily file", ex);
                    InvokeChanged();
                    return;
                }

                // LF cố định — chuẩn JSONL, không phụ thuộc Environment.NewLine (\r\n trên Windows).
                writer.Write(result.JsonLine!);
                writer.Write('\n');
                _currentFile = path;
                Interlocked.Add(ref _bytesWritten, Encoding.UTF8.GetByteCount(result.JsonLine!) + 1L); // +1: newline vừa ghi
                if (result.IsLargeRecord)
                {
                    Interlocked.Increment(ref _largeRecordsWritten);
                }

                // Publish RecordsWritten cuối cùng: test/UI thấy counter mới thì cùng lượt đã có path + stats.
                Interlocked.Increment(ref _recordsWritten);
            }
        }
        catch (Exception ex)
        {
            // Build có thể ném với input JSON bệnh hoạn ngoài phạm vi catch của nó (finding Task 3),
            // Write ném khi đĩa lỗi (đầy/khoá). Lỗi ĐẦU TIÊN: log một lần + drop record, writer
            // chạy tiếp. Cùng điều kiện LẶP lại (đã chạm cap log) = hỏng hóc dai dẳng: đặt _disabled
            // — chờ Settings được lưu lại để chạy lại (review ruling round 1, spec §7.6).
            // Volatile.Read: OnSettingsChanged (thread khác) có thể vừa reset bộ đếm về 0.
            if (Volatile.Read(ref _recordErrorLogs) >= MaxIoErrorLog)
            {
                PublishFailure();
            }

            LogOnce(ref _recordErrorLogs, "write record", ex);
        }
        finally
        {
            Interlocked.Decrement(ref _processing);
        }

        InvokeChanged();
    }

    /// <summary>
    /// Ghi source documents và binary bằng sibling temp + rename, rồi mới append manifest. Nếu bất kỳ
    /// artifact nào lỗi, exception đi qua <see cref="Process"/> và record đó chưa chạm tới payload JSONL.
    /// </summary>
    private void WritePayload(
        DatasetCapture capture,
        DatasetPayloadTransformResult transformed,
        string exportId,
        DateOnly recordDay,
        StreamWriter writer)
    {
        WritePayloadArtifact(
            DatasetPaths.PayloadRelativePath(recordDay, exportId, "request.json"),
            JsonSerializer.SerializeToUtf8Bytes(transformed.RequestDocument));
        WritePayloadArtifact(
            DatasetPaths.PayloadRelativePath(recordDay, exportId, "completion.json"),
            JsonSerializer.SerializeToUtf8Bytes(transformed.CompletionDocument));
        foreach (var file in transformed.Files)
        {
            WritePayloadArtifact(file.RelativePath, file.Content);
        }

        var manifest = DatasetPayloadManifestFactory.Build(capture, transformed, exportId);
        writer.Write(manifest);
        writer.Write('\n');
        _currentFile = Path.Combine(_currentDirectory!, DatasetPaths.PayloadFileName(recordDay));
        Interlocked.Add(ref _bytesWritten, Encoding.UTF8.GetByteCount(manifest) + 1L);
        Interlocked.Increment(ref _payloadRecordsWritten);
        Interlocked.Add(ref _externalizedPayloadCount, transformed.Files.Count);
        Interlocked.Add(ref _externalizedPayloadBytes, transformed.Files.Sum(file => file.Content.LongLength));
        Interlocked.Increment(ref _recordsWritten);
    }

    private void WritePayloadArtifact(string relativePath, byte[] content)
    {
        // Manifest chỉ chứa '/' theo format; đổi separator duy nhất tại filesystem boundary của sink.
        var path = Path.Combine(_currentDirectory!, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(
                       temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            // Temp nằm cùng thư mục nên rename là atomic; overwrite=false bảo vệ artifact đã tồn tại.
            File.Move(temporaryPath, path, overwrite: false);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception ex)
            {
                // Cleanup best-effort: giữ exception artifact gốc để state machine record-error xử lý.
                SafeLog("delete temporary payload artifact", ex);
            }

            throw;
        }
    }

    /// <summary>Kiểm tra đích trước khi dequeue; file JSONL chỉ mở sau khi biết loại record.</summary>
    private bool EnsureDestinationDirectory()
    {
        if (_storageReady)
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(DatasetPaths.Resolve(_settings.DatasetExportPath));
            return true;
        }
        catch (Exception ex)
        {
            PublishFailure();
            LogOnce(ref _openErrorLogs, "open daily file", ex);
            return false;
        }
    }

    private void PublishFailure()
    {
        lock (_startGate)
        {
            // Dùng chung gate với OnSettingsChanged để failure generation và disabled publish như
            // một transition; save cũ hoặc check-then-clear không thể chen giữa hai store này.
            Volatile.Write(ref _failureGeneration, Volatile.Read(ref _settingsGeneration));
            Volatile.Write(ref _disabled, true);
        }
    }

    private void RetainCaptureForReplay(DatasetCapture capture)
    {
        // Capture vẫn chiếm RAM dù đã rời channel: khôi phục cả tham chiếu và byte guard trước khi
        // publish disabled/log, để recovery replay đúng record đầu tiên và accounting không thất thoát.
        _pendingCapture = capture;
        Interlocked.Add(ref _pendingBytes, RawSize(capture));
        _storageReady = false; // lần retry phải resolve lại path người dùng có thể vừa sửa
    }

    /// <summary>
    /// Chuẩn bị thư mục và retention cho ngày FinishedAt. Đổi ngày đóng cả ba writer; từng loại file
    /// được mở lười ở lần ghi đầu tiên để một record không tạo file rỗng ở hai làn còn lại.
    /// </summary>
    private bool EnsureStorageForDay(DateOnly day, DatasetCapture capture)
    {
        if (day == _currentDay && _storageReady)
        {
            return true;
        }

        CloseFiles();
        _currentDay = day;
        _storageReady = false;

        try
        {
            var directory = DatasetPaths.Resolve(_settings.DatasetExportPath);
            Directory.CreateDirectory(directory);
            _currentDirectory = directory;
            PurgeOldFiles(directory, day);
            _storageReady = true;
            return true;
        }
        catch (Exception ex)
        {
            // Capture đã dequeue nhưng chưa có storage: giữ lại trước khi publish trạng thái lỗi.
            // Đặt _disabled TRƯỚC khi log để người quan sát log không race với trạng thái recovery.
            RetainCaptureForReplay(capture);
            PublishFailure();
            LogOnce(ref _openErrorLogs, "open daily file", ex);
            return false;
        }
    }

    private static StreamWriter OpenWriter(string path)
    {
        // Hai sink độc lập có thể mở cùng file trong lúc old writer chưa dispose. Chỉ retry
        // IOException có giới hạn trên writer thread: old writer được cơ hội nhả file, còn
        // lỗi dai dẳng vẫn đi nhánh retain/disable thay vì treo hoặc drop record.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // FileShare.Read cho phép reader đồng thời; reader trên Windows phải cho phép Write của
                // handle này (FileShare.ReadWrite). Append giữ dữ liệu các phiên chạy trước.
                var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                // UTF8Encoding(false) = không BOM; AutoFlush giữ invariant counter tăng sau khi ghi stream.
                return new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (IOException) when (attempt < 99)
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Xoá đúng ba file JSONL và payload day directories cũ hơn retention: giữ đúng <c>retention</c>
    /// ngày gần nhất kể cả ngày record; 0 = giữ mãi. Tên không khớp pattern và dữ liệu không thuộc
    /// dataset không bao giờ bị xoá. Mọi writer đã đóng trước purge nên CurrentFile chỉ là thống kê.
    /// </summary>
    private void PurgeOldFiles(string directory, DateOnly today)
    {
        var retention = _settings.DatasetRetentionDays;
        if (retention <= 0)
        {
            return; // 0 = giữ mãi — không purge (spec §7.6).
        }

        // Chỉ những ngày có manifest xoá thất bại mới bị chặn artifact purge. Manifest vắng mặt
        // (kể cả đã xoá ở lượt trước) cho phép retry các export directory còn sót.
        var payloadManifestDeletionFailures = new HashSet<DateOnly>();
        foreach (var path in Directory.GetFiles(directory, $"{DatasetPaths.FileNamePrefix}*{DatasetPaths.FileNameExtension}"))
        {
            var fileName = Path.GetFileName(path);
            var isPayloadManifest = fileName.StartsWith(DatasetPaths.PayloadFileNamePrefix, StringComparison.Ordinal);
            var fileDay = default(DateOnly);
            var expired = false;
            try
            {
                if (!TryParseDay(fileName, out fileDay))
                {
                    continue; // tên không khớp pattern ngày — không xoá.
                }

                // DayNumber = số ngày kể từ 0001-01-01 — hiệu hai DayNumber là tuổi file (ngày).
                expired = today.DayNumber - fileDay.DayNumber >= retention;
                if (expired)
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                if (isPayloadManifest && expired)
                {
                    payloadManifestDeletionFailures.Add(fileDay);
                }

                // Purge best-effort: một file xoá không được (khoá/quyền) không cản file khác,
                // và không giết cả sink — ghi tiếp vẫn là ưu tiên.
                LogOnce(ref _purgeErrorLogs, "purge old files", ex);
            }
        }

        var payloadRoot = Path.Combine(directory, DatasetPaths.PayloadRootDirectoryName);
        if (!Directory.Exists(payloadRoot))
        {
            return;
        }

        foreach (var path in Directory.GetDirectories(payloadRoot))
        {
            try
            {
                if (!DateOnly.TryParseExact(Path.GetFileName(path), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var payloadDay))
                {
                    continue;
                }

                if (today.DayNumber - payloadDay.DayNumber < retention
                    || payloadManifestDeletionFailures.Contains(payloadDay))
                {
                    continue;
                }

                PurgePayloadDay(path);
            }
            catch (Exception ex)
            {
                LogOnce(ref _purgeErrorLogs, "purge old payload directories", ex);
            }
        }
    }

    /// <summary>
    /// Chỉ xoá export có layout hoàn toàn do sink tạo. Phạm vi là một sink, không có writer ngoài
    /// trong lúc purge; entry lạ từ trước làm cả export và day directory không rỗng được giữ lại.
    /// </summary>
    private static void PurgePayloadDay(string dayDirectory)
    {
        foreach (var exportDirectory in Directory.GetDirectories(dayDirectory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(exportDirectory), "N", out _)
                || !HasOnlyOwnedArtifactEntries(exportDirectory))
            {
                continue;
            }

            Directory.Delete(exportDirectory, recursive: true);
        }

        if (!Directory.EnumerateFileSystemEntries(dayDirectory).Any())
        {
            Directory.Delete(dayDirectory, recursive: false);
        }
    }

    private static bool HasOnlyOwnedArtifactEntries(string exportDirectory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(exportDirectory))
        {
            // Không xoá một phần khi có subdirectory/entry lạ: toàn bộ export không còn là layout
            // mà sink có thể chứng minh quyền sở hữu.
            if (Directory.Exists(entry) || !IsOwnedArtifactFileName(Path.GetFileName(entry)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOwnedArtifactFileName(string fileName) =>
        fileName is "request.json" or "completion.json" || OwnedArtifactFileNameRegex.IsMatch(fileName);

    /// <summary>Parse ngày từ đúng ba pattern JSONL dataset; false với mọi tên file khác.</summary>
    private static bool TryParseDay(string fileName, out DateOnly day)
    {
        string prefix;
        if (fileName.StartsWith(DatasetPaths.PayloadFileNamePrefix, StringComparison.Ordinal))
        {
            prefix = DatasetPaths.PayloadFileNamePrefix;
        }
        else if (fileName.StartsWith(DatasetPaths.LargeFileNamePrefix, StringComparison.Ordinal))
        {
            prefix = DatasetPaths.LargeFileNamePrefix;
        }
        else if (fileName.StartsWith(DatasetPaths.FileNamePrefix, StringComparison.Ordinal))
        {
            prefix = DatasetPaths.FileNamePrefix;
        }
        else
        {
            day = default;
            return false;
        }

        if (!fileName.EndsWith(DatasetPaths.FileNameExtension, StringComparison.Ordinal))
        {
            day = default;
            return false;
        }

        var datePart = fileName[prefix.Length..^DatasetPaths.FileNameExtension.Length];
        return DateOnly.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    /// <summary>Đóng cả ba writer — chỉ writer task gọi (xuất vòng hoặc xoay ngày).</summary>
    private void CloseFiles()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex)
        {
            // Vẫn phải đóng writer large kể cả khi writer thường lỗi lúc dispose.
            SafeLog("close file", ex);
        }
        finally
        {
            _writer = null;
        }

        try
        {
            _largeWriter?.Dispose();
        }
        catch (Exception ex)
        {
            SafeLog("close large file", ex);
        }
        finally
        {
            _largeWriter = null;
        }

        try
        {
            _payloadWriter?.Dispose();
        }
        catch (Exception ex)
        {
            SafeLog("close payload file", ex);
        }
        finally
        {
            _payloadWriter = null;
        }

        // CurrentFile là file ghi gần nhất, không phải handle đang mở — giữ sau dispose/rotation.
    }

    /// <summary>
    /// Đếm record bị bỏ theo lý do: builder quyết định (spec §7.6), hoặc host quyết định
    /// (<see cref="DatasetSkipReason.Synthetic"/> — response synthesized không đi qua
    /// <see cref="Capture"/> nên <c>ProxyRequestHandler</c> gọi thẳng, spec v2 §7.2).
    /// </summary>
    internal void CountSkip(DatasetSkipReason reason)
    {
        switch (reason)
        {
            case DatasetSkipReason.TooLarge: Interlocked.Increment(ref _skippedTooLarge); break;
            case DatasetSkipReason.Truncated: Interlocked.Increment(ref _skippedTruncated); break;
            case DatasetSkipReason.Empty: Interlocked.Increment(ref _skippedEmpty); break;
            case DatasetSkipReason.Refusal: Interlocked.Increment(ref _skippedRefusal); break;
            case DatasetSkipReason.Synthetic: Interlocked.Increment(ref _skippedSynthetic); break;
        }
    }

    /// <summary>
    /// Kích thước thô của record trong queue — Capture (thêm) và writer (trừ) phải dùng CÙNG công
    /// thức để counter pending về 0. char ≈ byte với JSON ASCII nên xấp xỉ là đủ cho guard RAM.
    /// Null-guard cho ClientBody: positional record, ctor không kiểm tra — kích thước chỉ là con số
    /// bảo vệ RAM nên coi record thiếu field như 0 byte (record hỏng sẽ bị skip/throw ở bước sau).
    /// </summary>
    private static long RawSize(DatasetCapture capture) =>
        (capture.ClientBody?.LongLength ?? 0L) + (capture.CompletionJson?.Length ?? 0);

    /// <summary>
    /// Log tối đa <see cref="MaxIoErrorLog"/> lần cho MỖI điều kiện lỗi — không spam mỗi dòng.
    /// Check bằng Volatile.Read: OnSettingsChanged (thread gọi Set) reset bộ đếm về 0, và target
    /// ARM (Android/iOS) là weak memory model — read thường có thể thấy giá trị cũ trước reset.
    /// </summary>
    private void LogOnce(ref int counter, string operation, Exception ex)
    {
        if (Volatile.Read(ref counter) < MaxIoErrorLog)
        {
            counter++;
            SafeLog(operation, ex);
        }
    }

    /// <summary>
    /// Fire <see cref="Changed"/> với try/catch: subscriber (UI render) nổ không được lan ra
    /// caller — multicast delegate dừng ở subscriber nổ nên phải bọc cả chuỗi (pattern ApiMonitorStore).
    /// </summary>
    private void InvokeChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            SafeLog(nameof(Changed), ex);
        }
    }

    /// <summary>Ghi lỗi ra log — chính log nổ cũng không được phá contract fail-open.</summary>
    private void SafeLog(string operation, Exception ex)
    {
        try
        {
            _log.Error($"DatasetSink: {operation} failed", ex);
        }
        catch
        {
            // intentional swallow — không còn chỗ report nào an toàn hơn (mirror ApiMonitorStore.SafeLog)
        }
    }
}
