using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.SocketOwner.Handoff;

namespace RouterBalancing.SocketOwner.Generations;

/// <summary>Owner-controlled package launch và full generational handoff.</summary>
public sealed class GenerationUpdateService(
    GenerationClientRegistry registry,
    GenerationHandoffCoordinator coordinator,
    GenerationProcessRegistry processes)
{
    private Task _completion = Task.CompletedTask;

    /// <summary>Handoff hiện tại, dùng cho status và acceptance tests.</summary>
    public Task Completion => _completion;

    /// <summary>Revalidate, launch new Keeper rồi bắt đầu handoff; updater không activate trực tiếp.</summary>
    public async Task PrepareAsync(PrepareHandoffRequest request, CancellationToken cancellationToken = default)
    {
        var generationsRoot = Directory.GetParent(Path.GetFullPath(request.FinalDirectory))?.FullName
            ?? throw new InvalidOperationException("Generation directory has no parent.");
        GenerationPackageInspector.Validate(request.FinalDirectory, generationsRoot, request.ReleaseId,
            request.PackagePath, request.SignaturePath, request.PublicKeyBase64);
        var oldId = registry.Current.Id;
        var newId = Guid.NewGuid();
        var launch = GenerationProcessSupervisor.CreateLaunch(newId, request.FinalDirectory);
        var process = await GenerationProcessSupervisor.StartAsync(launch);
        processes.Register(process);
        await coordinator.PrepareAsync(oldId, newId, launch.PipeName, launch.Capability);
        // Updater chỉ là caller prepare; disconnect/exit của nó không được hủy handoff.
        _completion = RunHandoffAsync(oldId, CancellationToken.None);
        await Task.CompletedTask;
    }

    private async Task RunHandoffAsync(Guid oldId, CancellationToken cancellationToken)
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
            await coordinator.RollbackAsync();
        }
    }
}
