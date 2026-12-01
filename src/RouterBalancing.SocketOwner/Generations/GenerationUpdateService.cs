using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Owner-controlled package launch và full generational handoff.</summary>
public sealed class GenerationUpdateService(
    GenerationClientRegistry registry,
    GenerationHandoffCoordinator coordinator,
    GenerationProcessRegistry processes,
    Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null)
{
    private Task _completion = Task.CompletedTask;

    /// <summary>Handoff hiện tại, dùng cho status và acceptance tests.</summary>
    public Task Completion => _completion;

    /// <summary>Revalidate, launch new Keeper rồi bắt đầu handoff; updater không activate trực tiếp.</summary>
    public async Task PrepareAsync(PrepareHandoffRequest request, CancellationToken cancellationToken = default)
    {
        var generationsRoot = Directory.GetParent(Path.GetFullPath(request.FinalDirectory))?.FullName
            ?? throw new InvalidOperationException("Generation directory has no parent.");
        GenerationPackageInspector.ValidateTrusted(request.FinalDirectory, generationsRoot, request.ReleaseId,
            request.PackagePath, request.SignaturePath);
        var oldId = registry.Current.Id;
        var newId = Guid.NewGuid();
        var launch = GenerationProcessSupervisor.CreateLaunch(newId, request.FinalDirectory,
            releaseId: request.ReleaseId);
        try
        {
            var process = await GenerationProcessSupervisor.StartAsync(launch);
            processes.Register(process);
            await coordinator.PrepareAsync(oldId, newId, launch.PipeName, launch.Capability,
                launch.ReleaseId, launch.ProcessStartedUtcTicks);
        }
        catch
        {
            await processes.RetireAsync(newId);
            throw;
        }
        // Updater chỉ là caller prepare; disconnect/exit của nó không được hủy handoff.
        _completion = RunHandoffAsync(oldId, newId, CancellationToken.None);
        await Task.CompletedTask;
    }

    /// <summary>Retire registered generations rồi stop Owner host theo explicit operator action.</summary>
    public async Task StopListenerAsync()
    {
        await processes.RetireAllAsync();
        if (lifetime is not null) _ = Task.Run(lifetime.StopApplication);
    }

    private async Task RunHandoffAsync(Guid oldId, Guid newId, CancellationToken cancellationToken)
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
            await processes.RetireAsync(oldId);
        }
        catch (Exception ex) when (coordinator.Current?.ActivationCommittedAt is null)
        {
            Console.Error.WriteLine($"Handoff preparation failed: {ex.Message}");
            try { await coordinator.RollbackAsync(); }
            catch (Exception rollbackError)
            {
                Console.Error.WriteLine($"Handoff rollback failed: {rollbackError.Message}");
            }
            await processes.RetireAsync(newId);
        }
    }
}
