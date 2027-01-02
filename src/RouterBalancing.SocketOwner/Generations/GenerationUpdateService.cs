using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RouterBalancing.Contracts.Generations;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Contracts.Updates;
using RouterBalancing.Core.Update;
using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Owner-controlled package launch và full generational handoff.</summary>
/// <remarks>
/// <c>handoffTimeout</c> là độ dài post-drain countdown của watchdog handoff: đồng hồ CHỈ chạy
/// khi queue + executions của old đã rỗng (residue finalization/submissions giữ seal mở);
/// drain còn visible work chờ vô hạn theo spec 001 — xem <c>RunHandoffAsync</c>.
/// </remarks>
public sealed class GenerationUpdateService(
    GenerationClientRegistry registry,
    GenerationHandoffCoordinator coordinator,
    GenerationProcessRegistry processes,
    Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null,
    int publicPort = 5280,
    string? currentPayloadRoot = null,
    TimeSpan? handoffTimeout = null,
    UpdateProgressReporter? progress = null)
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };
    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private readonly UpdateProgressReporter _progress = progress ??
        (Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY") is { Length: > 0 } runtime
            ? new UpdateProgressReporter(Path.Combine(runtime, "update-progress.jsonl"))
            : new UpdateProgressReporter());
    private Task _completion = Task.CompletedTask;
    private readonly int _publicPort = publicPort;
    private readonly string _currentPayloadRoot = currentPayloadRoot ?? ResolveCurrentPayloadRoot();
    // handoffTimeout = post-drain countdown (ruling 2027-01-02): đồng hồ chỉ chạy khi queue +
    // executions của old đã rỗng; counter đổi/không đổi đều không khởi động đồng hồ — xem RunHandoffAsync.
    private readonly TimeSpan _postDrainCountdown = handoffTimeout ?? TimeSpan.FromMinutes(2);
    private readonly object _handoffSync = new();
    private CancellationTokenSource? _handoffCancellation;

    /// <summary>Handoff hiện tại, dùng cho status và acceptance tests.</summary>
    public Task Completion => _completion;

    /// <summary>Chờ handoff kết thúc và fail closed nếu terminal state không phải Committed.</summary>
    public async Task WaitForCommittedHandoffAsync(CancellationToken cancellationToken = default)
    {
        await Completion.WaitAsync(cancellationToken);
        if (coordinator.Current?.State is not HandoffLifecycleState.Committed)
            throw new InvalidOperationException("Keeper handoff did not reach committed readiness.");
        _progress.Report("Readiness", new { component = "Keeper" });
    }

    /// <summary>Yêu cầu controlled rollback trước activation; committed handoff không bị hủy ngược.</summary>
    public Task<Acknowledgement> CancelHandoffAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_handoffSync)
        {
            var handoff = coordinator.Current;
            if (_handoffCancellation is null || handoff is null || handoff.ActivationCommittedAt is not null
                || handoff.State is HandoffLifecycleState.Committed or HandoffLifecycleState.Aborted
                or HandoffLifecycleState.RollingBack or HandoffLifecycleState.RecoveryRequired
                or HandoffLifecycleState.Faulted)
            {
                return Task.FromResult(new Acknowledgement { Accepted = false });
            }
            _handoffCancellation.Cancel();
            return Task.FromResult(new Acknowledgement { Accepted = true });
        }
    }

    /// <summary>Ghi launch record stable-root chỉ sau khi final bundle khớp ngữ nghĩa với signed candidate.</summary>
    public Task FinalizeCombinedLaunchAsync(PrepareHandoffRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stable = GenerationPackageInspector.ValidateCurrentPayload(_currentPayloadRoot);
        // Bundle stable được recompute từ install disk (root bootstrap thuộc install) nên bytes không
        // bao giờ bằng bundle candidate — thay vào đó so identity release + component payload, giữ
        // guarantee "code chạy thật khớp từng byte với candidate đã ký".
        var candidate = GenerationBundleManifestLoader.LoadAndValidate(
            request.FinalDirectory, stable.ReleaseId, "win-x64");
        if (!SameComponentPayload(stable, candidate))
            throw new InvalidDataException("Stable combined payload does not match the signed candidate bundle.");
        return PersistLaunchAsync(request, _currentPayloadRoot, currentPayload: true);
    }

    private static bool SameComponentPayload(GenerationBundleManifest stable, GenerationBundleManifest candidate)
    {
        foreach (var kind in new[] { ComponentKind.App, ComponentKind.Owner, ComponentKind.Keeper })
        {
            var prefix = ComponentPrefix(kind);
            var stableFiles = stable.Files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var candidateFiles = candidate.Files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (!SameFiles(stableFiles, candidateFiles)) return false;
        }
        return true;
    }

    /// <summary>Validate Keeper-only manifest rồi dùng full Owner-controlled handoff hiện có.</summary>
    public Task PrepareKeeperOnlyAsync(ComponentUpdateManifest manifest, PrepareHandoffRequest request,
        CancellationToken cancellationToken = default) =>
        PrepareKeeperCoreAsync(manifest, request, cancellationToken, combined: false);

    /// <summary>Chạy Keeper đầu trong combined plan; App/Owner changed được để các stage sau xử lý.</summary>
    public Task PrepareCombinedKeeperAsync(ComponentUpdateManifest manifest, PrepareHandoffRequest request,
        CancellationToken cancellationToken = default) =>
        PrepareKeeperCoreAsync(manifest, request, cancellationToken, combined: true);

    private async Task PrepareKeeperCoreAsync(ComponentUpdateManifest manifest, PrepareHandoffRequest request,
        CancellationToken cancellationToken, bool combined)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(request);
        var actions = ComponentUpdatePlanner.Build(manifest).Actions;
        if ((!combined && (actions.Count != 1 || actions[0].Kind != ComponentUpdateActionKind.KeeperHandoff
                || actions[0].Component != ComponentKind.Keeper))
            || (combined && (actions.Count < 2 || actions[0].Kind != ComponentUpdateActionKind.KeeperHandoff
                || actions[0].Component != ComponentKind.Keeper)))
        {
            throw new InvalidDataException(combined
                ? "Only Keeper as the first action of a combined plan is accepted."
                : "Only a Keeper-only plan is accepted.");
        }
        if (request.ReleaseId != manifest.ReleaseId)
            throw new InvalidDataException("Handoff release does not match the component manifest.");
        foreach (var kind in Enum.GetValues<ComponentKind>())
        {
            if (manifest.Components.Count(component => component.Kind == kind) != 1)
                throw new InvalidDataException("Every component must have exactly one manifest entry.");
        }
        ValidateDiskManifest(request.FinalDirectory, manifest);
        var bundle = GenerationBundleManifestLoader.LoadAndValidate(
            request.FinalDirectory, request.ReleaseId, "win-x64");
        var current = GenerationBundleManifestLoader.LoadAndValidate(
            _currentPayloadRoot, ReadReleaseId(_currentPayloadRoot), "win-x64");
        foreach (var component in manifest.Components)
        {
            var prefix = ComponentPrefix(component.Kind);
            var bundleFiles = bundle.Files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (!SameFiles(component.Files, bundleFiles))
                throw new InvalidDataException($"Component files do not match the bundle: {component.Kind}.");
            if (!component.Changed)
            {
                if (component.Files.Count == 0)
                    throw new InvalidDataException($"Unchanged component has no evidence: {component.Kind}.");
                var currentFiles = current.Files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                if (!SameFiles(component.Files, currentFiles))
                    throw new InvalidDataException($"Unchanged component file set differs from current payload: {component.Kind}.");
                foreach (var file in component.Files)
                {
                    var currentPath = GenerationBundleManifestLoader.SafePayloadPath(_currentPayloadRoot, file.Path);
                    if (!File.Exists(currentPath) || !HashFile(currentPath).Equals(file.Sha256,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Unchanged component differs from current payload: {component.Kind}.");
                    }
                }
            }
        }
        _progress.Report("ComponentUpdate", new { component = "Keeper" });
        await PrepareCoreAsync(request, cancellationToken, persistLaunch: !combined);
    }

    /// <summary>Revalidate, launch new Keeper rồi bắt đầu handoff; updater không activate trực tiếp.</summary>
    public Task PrepareAsync(PrepareHandoffRequest request, CancellationToken cancellationToken = default) =>
        PrepareCoreAsync(request, cancellationToken, persistLaunch: true);

    private async Task PrepareCoreAsync(PrepareHandoffRequest request, CancellationToken cancellationToken,
        bool persistLaunch)
    {
        await _prepareGate.WaitAsync(cancellationToken);
        try
        {
            if (coordinator.Current?.State is not (HandoffLifecycleState.Committed
                or HandoffLifecycleState.Aborted or null))
                throw new InvalidOperationException("Another handoff is already in progress.");
            var launchRequest = request.Clone();
        var generationsRoot = Directory.GetParent(Path.GetFullPath(request.FinalDirectory))?.FullName
            ?? throw new InvalidOperationException("Generation directory has no parent.");
        if (File.Exists(Path.Combine(launchRequest.FinalDirectory, "component-manifest.json")))
            GenerationPackageInspector.ValidateTrustedCandidate(launchRequest.FinalDirectory, launchRequest.ReleaseId,
                launchRequest.PackagePath, launchRequest.SignaturePath);
        else
            GenerationPackageInspector.ValidateTrusted(launchRequest.FinalDirectory, generationsRoot,
                launchRequest.ReleaseId, launchRequest.PackagePath, launchRequest.SignaturePath);
        var oldId = registry.Current.Id;
        var newId = Guid.NewGuid();
        var launch = GenerationProcessSupervisor.CreateLaunch(newId, launchRequest.FinalDirectory,
            releaseId: launchRequest.ReleaseId);
        try
        {
            var process = await GenerationProcessSupervisor.StartAsync(launch);
            processes.Register(process);
            await coordinator.PrepareAsync(oldId, newId, launch.PipeName, launch.Capability,
                launch.ReleaseId, launch.ProcessStartedUtcTicks);
            coordinator.CommitFinalizer = persistLaunch
                ? () => PersistCommittedLaunchAsync(launchRequest)
                : () => Task.CompletedTask;
        }
        catch
        {
            await processes.RetireAsync(newId);
            throw;
        }
        // Updater chỉ là caller prepare; disconnect/exit của nó không được hủy handoff.
        var handoff = coordinator.Current
            ?? throw new InvalidOperationException("Handoff session was not initialized.");
        var handoffCancellation = new CancellationTokenSource();
        lock (_handoffSync) _handoffCancellation = handoffCancellation;
        _completion = RunHandoffAsync(oldId, newId, handoff, launchRequest, handoffCancellation.Token);
        _ = _completion.ContinueWith(_ =>
        {
            lock (_handoffSync)
            {
                if (ReferenceEquals(_handoffCancellation, handoffCancellation)) _handoffCancellation = null;
            }
            handoffCancellation.Dispose();
            _prepareGate.Release();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await Task.CompletedTask;
        }
        catch
        {
            _prepareGate.Release();
            throw;
        }
    }

    private static string ResolveCurrentPayloadRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        return directory.Name.Equals("Owner", StringComparison.OrdinalIgnoreCase) && directory.Parent is not null
            ? directory.Parent.FullName
            : directory.FullName;
    }

    private static string ReadReleaseId(string root)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "bundle.json")));
        return (document.RootElement.TryGetProperty("releaseId", out var camel)
                ? camel.GetString()
                : document.RootElement.GetProperty("ReleaseId").GetString())
            ?? throw new InvalidDataException("Current bundle has no release identity.");
    }

    private static string ComponentPrefix(ComponentKind kind) => kind switch
    {
        ComponentKind.App => "App/",
        ComponentKind.Owner => "Owner/",
        ComponentKind.Keeper => "Keeper/",
        _ => throw new InvalidDataException("Unknown component kind."),
    };

    private static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static bool SameFiles(IEnumerable<GenerationBundleFile> expected,
        IEnumerable<GenerationBundleFile> actual)
    {
        var expectedArray = expected.ToArray();
        var actualArray = actual.ToArray();
        if (expectedArray.Length != actualArray.Length
            || expectedArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedArray.Length
            || actualArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actualArray.Length)
            return false;
        var actualByPath = actualArray.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return expectedArray.All(file => actualByPath.TryGetValue(file.Path, out var candidate)
            && candidate.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameFiles(IEnumerable<ComponentFile> expected,
        IEnumerable<GenerationBundleFile> actual)
    {
        var expectedArray = expected.ToArray();
        var actualArray = actual.ToArray();
        if (expectedArray.Length != actualArray.Length
            || expectedArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedArray.Length
            || actualArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actualArray.Length)
            return false;
        var actualByPath = actualArray.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return expectedArray.All(file => actualByPath.TryGetValue(file.Path, out var candidate)
            && candidate.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameFiles(IEnumerable<ComponentFile> expected,
        IEnumerable<ComponentFile> actual)
    {
        var expectedArray = expected.ToArray();
        var actualArray = actual.ToArray();
        if (expectedArray.Length != actualArray.Length
            || expectedArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedArray.Length
            || actualArray.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != actualArray.Length)
            return false;
        var actualByPath = actualArray.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return expectedArray.All(file => actualByPath.TryGetValue(file.Path, out var candidate)
            && candidate.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static void ValidateDiskManifest(string candidateDirectory, ComponentUpdateManifest planned)
    {
        ComponentUpdateManifest? disk;
        try
        {
            disk = JsonSerializer.Deserialize<ComponentUpdateManifest>(File.ReadAllText(
                Path.Combine(candidateDirectory, "component-manifest.json")), ManifestJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Candidate component manifest is invalid.", ex);
        }
        if (disk is null || disk.ReleaseId != planned.ReleaseId
            || disk.ProtocolMajor != planned.ProtocolMajor
            || disk.ProtocolMinorMinimum != planned.ProtocolMinorMinimum
            || disk.ProtocolMinorMaximum != planned.ProtocolMinorMaximum
            || disk.Components.Count != planned.Components.Count)
        {
            throw new InvalidDataException("Candidate component manifest does not match the plan.");
        }
        foreach (var expected in planned.Components)
        {
            var matching = disk.Components.Where(component => component.Kind == expected.Kind).ToArray();
            if (matching.Length != 1) throw new InvalidDataException("Candidate component identities are invalid.");
            var actual = matching[0];
            if (actual.Changed != expected.Changed || actual.Version != expected.Version
                || !SameFiles(expected.Files, actual.Files))
            {
                throw new InvalidDataException("Candidate component manifest does not match the plan.");
            }
        }
    }

    private Task PersistCommittedLaunchAsync(PrepareHandoffRequest launchRequest) =>
        PersistLaunchAsync(launchRequest, launchRequest.FinalDirectory, currentPayload: false);

    private Task PersistLaunchAsync(PrepareHandoffRequest launchRequest, string generationDirectory,
        bool currentPayload)
    {
        var stateDirectory = ResolveRuntimeStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        var record = new
        {
            ownerExecutablePath = Path.Combine(generationDirectory, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory,
            currentPayload,
            packagePath = launchRequest.PackagePath,
            signaturePath = launchRequest.SignaturePath,
            publicKeyBase64 = RouterBalancing.Contracts.Generations.GenerationTrustedReleaseKey.PublicKeyBase64,
            port = _publicPort,
            roleDirectory = Path.Combine(stateDirectory, "runtime"),
        };
        var path = Path.Combine(stateDirectory, "owner-launch.json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(record));
        File.Move(temporary, path, overwrite: true);
        return Task.CompletedTask;
    }

    internal static UpdateProgressReporter CreateRuntimeProgress() =>
        new(Path.Combine(ResolveRuntimeStateDirectory(), "update-progress.jsonl"));

    private static string ResolveRuntimeStateDirectory()
    {
        if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_RUNTIME_DIRECTORY") is { Length: > 0 } runtime)
            return Path.GetFullPath(runtime);
        if (Environment.GetEnvironmentVariable("ROUTER_BALANCING_DATA_DIRECTORY") is { Length: > 0 } data)
            return Path.GetFullPath(data);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "router-balancing");
    }

    /// <summary>Retire registered generations rồi stop Owner host theo explicit operator action.</summary>
    public async Task StopListenerAsync()
    {
        await processes.RetireAllAsync(TimeSpan.FromSeconds(30));
        if (lifetime is not null) _ = Task.Run(lifetime.StopApplication);
    }

    /// <summary>Snapshot Aborted chỉ được đọc sau writer detach và candidate retirement.</summary>
    public async Task WaitForRollbackCleanupIfAbortedAsync(Guid handoffId, Guid generationId,
        CancellationToken cancellationToken = default)
    {
        if (coordinator.Current?.HandoffId == handoffId)
            await coordinator.WaitForAbortedCleanupAsync().WaitAsync(cancellationToken);
        // Prepare handoff mới đã chờ cleanup coordinator cũ; chỉ retire đúng identity từ snapshot.
        await processes.RetireAsync(generationId).WaitAsync(cancellationToken);
    }

    /// <summary>Chờ withdrawn detach khỏi public streams rồi mới dừng đúng candidate process.</summary>
    public async Task RetireAbortedAsync(Guid generationId)
    {
        await coordinator.WaitForAbortedCleanupAsync();
        await processes.RetireAsync(generationId);
    }

    private async Task RunHandoffAsync(Guid oldId, Guid newId, HandoffSession handoff,
        PrepareHandoffRequest launchRequest,
        CancellationToken cancellationToken)
    {
        // Post-drain countdown (ruling 2027-01-02): đồng hồ CHỈ chạy khi queue + executions của
        // old đã rỗng — khi còn visible work, drain chờ vô hạn theo spec 001 (stream dài với
        // counter ổn định không được rollback). Không overall cap: sau CloseIngress work của old
        // là finite; residue post-drain bị bound bởi countdown; launcher chết + drain khỏe vẫn
        // commit an toàn vì supervisor độc lập điều phối các stage sau (FR-021) và HandoffDrain
        // event giữ đồng hồ idle-grace 3 phút của nó.
        using var countdown = new CancellationTokenSource();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, countdown.Token);
        using var watchdogStop = new CancellationTokenSource();
        // handoffStart khai báo trước try để cả catch block đọc được khi ghi diagnostic.
        var handoffStart = DateTimeOffset.UtcNow;
        var watchdog = WatchHandoffProgressAsync(oldId, countdown, watchdogStop.Token, handoffStart);
        try
        {
            _progress.Report("Drain", new { component = "Keeper" });

            await coordinator.CutoverAsync(operation.Token);
            _progress.Report("HandoffDiagnostic", new { step = "CutoverComplete", elapsedMs = (long)(DateTimeOffset.UtcNow - handoffStart).TotalMilliseconds });

            int sealRetryCount = 0;
            while (true)
            {
                operation.Token.ThrowIfCancellationRequested();
                try
                {
                    await coordinator.ActivateAsync(operation.Token);
                    break;
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("quiescence", StringComparison.Ordinal))
                {
                    // Throttle: log lần đầu + mỗi ~10s (200 retry × 50ms) để không làm phình update-progress.jsonl.
                    sealRetryCount++;
                    if (sealRetryCount == 1 || sealRetryCount % 200 == 0)
                    {
                        _progress.Report("HandoffDiagnostic", new
                        {
                            retry = sealRetryCount,
                            detail = ex.Message,
                        });
                    }
                    await Task.Delay(50, operation.Token);
                }
            }
            _progress.Report("HandoffDiagnostic", new { step = "Activated", elapsedMs = (long)(DateTimeOffset.UtcNow - handoffStart).TotalMilliseconds });

            if (handoff.State != HandoffLifecycleState.Committed)
                throw new InvalidOperationException("Handoff did not reach a committed state.");
            await processes.RetireAsync(oldId, TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (handoff.ActivationCommittedAt is null)
        {
            Console.Error.WriteLine($"Handoff preparation failed: {ex.Message}");
            _progress.Report("HandoffDiagnostic", new
            {
                step = "Failed",
                elapsedMs = (long)(DateTimeOffset.UtcNow - handoffStart).TotalMilliseconds,
                error = ex.Message,
            });
            List<Exception> rollbackFailures = [];
            _progress.Report("Rollback", new { component = "Keeper" });
            try { await coordinator.RollbackAsync(); }
            catch (Exception rollbackError)
            {
                rollbackFailures.Add(rollbackError);
                Console.Error.WriteLine($"Handoff rollback failed: {rollbackError.Message}");
                if (coordinator.Current?.State != HandoffLifecycleState.RecoveryRequired)
                    coordinator.RequireRecovery("Controlled rollback failed; recovery is required.");
            }
            try { await RetireAbortedAsync(newId); }
            catch (Exception cleanupError)
            {
                rollbackFailures.Add(cleanupError);
                if (coordinator.Current?.State != HandoffLifecycleState.RecoveryRequired)
                    coordinator.RequireRecovery("Candidate cleanup could not be confirmed; recovery is required.");
            }
            if (rollbackFailures.Count > 0)
                throw new InvalidOperationException("Handoff rollback failed; recovery is required.",
                    new AggregateException(rollbackFailures));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Handoff finalization failed: {ex.Message}");
            coordinator.RequireRecovery("Committed launch metadata could not be finalized.");
        }
        finally
        {
            watchdogStop.Cancel();
            try { await watchdog; }
            catch (Exception ex) { Console.Error.WriteLine($"Handoff progress watchdog failed: {ex.Message}"); }
        }
    }

    // Watchdog sampling: đủ dày để bắt progress sớm, đủ thưa để không dồn RPC tới Keeper.
    private static readonly TimeSpan HandoffProgressSampleInterval = TimeSpan.FromMilliseconds(300);
    // Sample RPC kẹt (Keeper treo) không được làm đứng watchdog — bounded + reuse call đang treo.
    private static readonly TimeSpan HandoffStatusSampleTimeout = TimeSpan.FromSeconds(2);
    // Throttle event: feed supervisor idle-grace 3 phút mà không làm phình update-progress.jsonl.
    private static readonly TimeSpan HandoffDrainEventInterval = TimeSpan.FromSeconds(10);
    // HandoffStalled: ≥10 sample lỗi liên tiếp. Ở cadence 300ms, lỗi nhanh (connection refused)
    // ≈3s; sample treo (timeout 2s/lần) ≈20-25s. Cả hai đều xa dưới idle-grace 3 phút của
    // supervisor; 10 liên tiếp loại bỏ blip đơn lẻ (Keeper restart, GC pause). Mục tiêu là quan
    // sát được — phân biệt Keeper kẹt vs drain chậm — không phải hủy nhanh: unbounded-wait giữ
    // theo ruling user + spec 001 §5, event này chỉ làm stall hiện diện thay vì im lặng.
    private const int HandoffStalledFailureThreshold = 10;
    private static readonly TimeSpan HandoffStalledEventInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Watchdog post-drain countdown: sample counters old; chỉ bắt đầu đồng hồ khi queue +
    /// executions rỗng và dừng đồng hồ nếu visible work quay lại. RPC lỗi/treo = unknown —
    /// không start/reset đồng hồ (lỗi thật surface qua main loop); lỗi liên tiếp ≥ threshold thì
    /// phát HandoffStalled diagnostic (quan sát được, KHÔNG đổi hành vi cancel/rollback/countdown).
    /// </summary>
    private async Task WatchHandoffProgressAsync(Guid oldId, CancellationTokenSource countdown,
        CancellationToken stop, DateTimeOffset startedUtc)
    {
        DateTimeOffset? countdownDeadline = null;
        Task<GenerationStatus>? pendingSample = null;
        var nextDrainEventAt = DateTimeOffset.MinValue;
        // HandoffStalled state: success reset toàn bộ; chỉ failure liên tiếp ≥ threshold mới fire.
        var consecutiveSampleFailures = 0;
        DateTimeOffset? firstFailureAt = null;
        (int Queue, int InFlight, int Unsettled, int Scheduler)? lastSuccessfulSample = null;
        var nextStalledEventAt = DateTimeOffset.MinValue;
        while (!stop.IsCancellationRequested && !countdown.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HandoffProgressSampleInterval, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (countdownDeadline is { } deadline && DateTimeOffset.UtcNow >= deadline)
            {
                // Countdown hết hạn: cancel linked CTS để existing catch/rollback path chạy như cũ.
                countdown.Cancel();
                return;
            }
            try
            {
                if (!registry.Contains(oldId)) return; // old đã retire — handoff xong, hết thứ để quan sát
                // Reuse call đang treo thay vì dồn sample mới mỗi 300ms khi Keeper kẹt.
                pendingSample ??= registry.Get(oldId).Control.GetStatusAsync(
                    new StatusRequest { GenerationId = oldId.ToString() }, cancellationToken: stop)
                    .ResponseAsync;
                try
                {
                    var status = await pendingSample.WaitAsync(HandoffStatusSampleTimeout);
                    pendingSample = null;
                    // Sample thành công → Keeper phản hồi: reset stalled state (không còn stalled).
                    consecutiveSampleFailures = 0;
                    firstFailureAt = null;
                    nextStalledEventAt = DateTimeOffset.MinValue;
                    lastSuccessfulSample = (status.PendingCount, status.InFlightCount,
                        status.UnsettledResponseCount, status.SchedulerActivityCount);
                    if (status.PendingCount == 0 && status.InFlightCount == 0)
                    {
                        // Visible work rỗng: bắt đầu/resume post-drain countdown; work quay lại
                        // ở sample sau sẽ xoá đồng hồ (sustained emptiness).
                        countdownDeadline ??= DateTimeOffset.UtcNow.Add(_postDrainCountdown);
                    }
                    else
                    {
                        // Còn queue/executions: KHÔNG có đồng hồ — drain hợp lệ chờ vô hạn theo spec 001.
                        countdownDeadline = null;
                    }
                    if (DateTimeOffset.UtcNow >= nextDrainEventAt)
                    {
                        // HandoffDrain feed đồng hồ idle-grace 3 phút của supervisor
                        // (WaitForIncludedExitAsync đọc cùng update-progress.jsonl) — drain khỏe
                        // có thể kéo dài hơn 3 phút nên event phải tiếp tục chảy. Throttle ≥10s.
                        nextDrainEventAt = DateTimeOffset.UtcNow.Add(HandoffDrainEventInterval);
                        _progress.Report("HandoffDrain", new
                        {
                            oldPending = status.PendingCount,
                            oldInFlight = status.InFlightCount,
                            oldUnsettled = status.UnsettledResponseCount,
                            oldScheduler = status.SchedulerActivityCount,
                            phase = countdownDeadline is null ? "draining" : "postDrainCountdown",
                            elapsedMs = (long)(DateTimeOffset.UtcNow - startedUtc).TotalMilliseconds,
                        });
                    }
                }
                finally
                {
                    // Sample đã kết thúc với lỗi mà chưa tiêu thụ: bỏ tham chiếu để lần sau
                    // sample mới; còn treo thì giữ để không dồn RPC.
                    if (pendingSample?.IsCompleted == true) pendingSample = null;
                }
            }
            catch (Exception)
            {
                // RPC lỗi/treo = unknown: không start/reset countdown; lỗi thật surface qua main loop.
                // Đếm lỗi liên tiếp; Keeper mất phản hồi ≥ threshold → HandoffStalled diagnostic.
                consecutiveSampleFailures++;
                firstFailureAt ??= DateTimeOffset.UtcNow;
                if (consecutiveSampleFailures >= HandoffStalledFailureThreshold
                    && DateTimeOffset.UtcNow >= nextStalledEventAt)
                {
                    // Event đầu fire ngay tại ngưỡng crossing (nextStalledEventAt=MinValue), sau đó
                    // throttle ≥15s khi lỗi còn tiếp. NO behavior change: không cancel/rollback/reset
                    // countdown — chỉ làm stall hiện diện (feed supervisor idle-grace + App UI).
                    nextStalledEventAt = DateTimeOffset.UtcNow.Add(HandoffStalledEventInterval);
                    object? lastSamplePayload = lastSuccessfulSample is { } last
                        ? new
                        {
                            queue = last.Queue,
                            inFlight = last.InFlight,
                            unsettled = last.Unsettled,
                            scheduler = last.Scheduler,
                        }
                        : null;
                    _progress.Report("HandoffStalled", new
                    {
                        consecutiveFailures = consecutiveSampleFailures,
                        lastSuccessfulSample = lastSamplePayload,
                        // firstFailureAt đã được ??= gán ở trên nên chắc chắn có giá trị tại đây.
                        elapsedSinceFirstFailureMs =
                            (long)(DateTimeOffset.UtcNow - firstFailureAt.Value).TotalMilliseconds,
                        phase = countdownDeadline is not null ? "postDrainCountdown"
                            : lastSuccessfulSample is { } s && (s.Queue > 0 || s.InFlight > 0)
                                ? "draining"
                                : "unknown",
                    });
                }
            }
        }
    }
}
