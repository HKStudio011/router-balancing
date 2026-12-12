using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Owner-controlled package launch và full generational handoff.</summary>
public sealed class GenerationUpdateService(
    GenerationClientRegistry registry,
    GenerationHandoffCoordinator coordinator,
    GenerationProcessRegistry processes,
    Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null,
    int publicPort = 5280)
{
    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private Task _completion = Task.CompletedTask;
    private readonly int _publicPort = publicPort;

    /// <summary>Handoff hiện tại, dùng cho status và acceptance tests.</summary>
    public Task Completion => _completion;

    /// <summary>Revalidate, launch new Keeper rồi bắt đầu handoff; updater không activate trực tiếp.</summary>
    public async Task PrepareAsync(PrepareHandoffRequest request, CancellationToken cancellationToken = default)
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
        GenerationPackageInspector.ValidateTrusted(launchRequest.FinalDirectory, generationsRoot, launchRequest.ReleaseId,
            launchRequest.PackagePath, launchRequest.SignaturePath);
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
            coordinator.CommitFinalizer = () => PersistCommittedLaunchAsync(launchRequest);
        }
        catch
        {
            await processes.RetireAsync(newId);
            throw;
        }
        // Updater chỉ là caller prepare; disconnect/exit của nó không được hủy handoff.
        var handoff = coordinator.Current
            ?? throw new InvalidOperationException("Handoff session was not initialized.");
        _completion = RunHandoffAsync(oldId, newId, handoff, launchRequest, CancellationToken.None);
        _ = _completion.ContinueWith(_ => _prepareGate.Release());
        await Task.CompletedTask;
        }
        catch
        {
            _prepareGate.Release();
            throw;
        }
    }

    private Task PersistCommittedLaunchAsync(PrepareHandoffRequest launchRequest)
    {
        var stateDirectory = ResolveRuntimeStateDirectory();
        Directory.CreateDirectory(stateDirectory);
        var record = new
        {
            ownerExecutablePath = Path.Combine(launchRequest.FinalDirectory, "Owner", "RouterBalancing.SocketOwner.exe"),
            generationDirectory = launchRequest.FinalDirectory,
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
        try
        {
            await coordinator.CutoverAsync();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await coordinator.ActivateAsync();
                    break;
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("quiescence", StringComparison.Ordinal))
                {
                    await Task.Delay(50, cancellationToken);
                }
            }
            if (handoff.State != HandoffLifecycleState.Committed)
                throw new InvalidOperationException("Handoff did not reach a committed state.");
            await processes.RetireAsync(oldId, TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (handoff.ActivationCommittedAt is null)
        {
            Console.Error.WriteLine($"Handoff preparation failed: {ex.Message}");
            List<Exception> rollbackFailures = [];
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
    }
}
