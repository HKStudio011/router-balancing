using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using RouterBalancing.Contracts.Keeper.V1;
using RouterBalancing.Contracts.Owner.V1;
using RouterBalancing.Core.Settings;
using RouterBalancing.Core.Storage;
using RouterBalancing.SocketOwner.ControlPlane;
using router_balancing.Services;

namespace router_balancing_test.Update;

public sealed class OwnerControlClientFactoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rb-owner-launch-settings-").FullName;
    private readonly string _recordPath;

    public OwnerControlClientFactoryTests()
    {
        _recordPath = Path.Combine(_root, "owner-launch.json");
    }

    [Fact]
    public void ResolveCurrentOwnerExecutable_UsesOwnerWithinPayload()
    {
        var payload = Path.Combine(_root, "payload");
        var owner = Path.Combine(payload, "Owner", "RouterBalancing.SocketOwner.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
        File.WriteAllText(owner, "owner");

        var appBase = Path.Combine(payload, "App") + Path.DirectorySeparatorChar;
        var resolvedRoot = OwnerControlClientFactory.ResolveCurrentPayloadRoot(appBase);
        var resolved = OwnerControlClientFactory.ResolveCurrentOwnerExecutable(resolvedRoot);

        Assert.Equal(payload, resolvedRoot);
        Assert.Equal(owner, resolved);
    }

    [Fact]
    public async Task GetStatusAsync_CamelCaseRecord_UsesOwnerExecutablePath()
    {
        var missingOwner = Path.Combine(_root, "missing-owner.exe");
        await File.WriteAllTextAsync(_recordPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = missingOwner,
            generationDirectory = _root,
            packagePath = Path.Combine(_root, "package.zip"),
            signaturePath = Path.Combine(_root, "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_root, "runtime"),
        }));
        using var factory = new OwnerControlClientFactory(_recordPath);

        await Assert.ThrowsAsync<Win32Exception>(() => factory.GetStatusAsync());
    }

    [Fact]
    public async Task GetStatusAsync_InvalidRecord_FailsBeforeProcessStart()
    {
        await File.WriteAllTextAsync(_recordPath, "{}");
        using var factory = new OwnerControlClientFactory(_recordPath);

        await Assert.ThrowsAsync<InvalidDataException>(() => factory.GetStatusAsync());
    }

    [Fact]
    public async Task GetStatusAsync_RelativeOwnerPath_FailsBeforeProcessStart()
    {
        await File.WriteAllTextAsync(_recordPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = "owner.exe",
            generationDirectory = _root,
            packagePath = Path.Combine(_root, "package.zip"),
            signaturePath = Path.Combine(_root, "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory = Path.Combine(_root, "runtime"),
        }));
        using var factory = new OwnerControlClientFactory(_recordPath);

        await Assert.ThrowsAsync<InvalidDataException>(() => factory.GetStatusAsync());
    }

    [Fact]
    public async Task GetStatusAsync_WhenColdClientVerificationIsBlocked_CancelsAcquisition()
    {
        var roleDirectory = Path.Combine(_root, "runtime");
        var bootstrap = new OwnerRoleBootstrap(roleDirectory);
        var existing = await bootstrap.IssueAsync(OwnerRole.Ui, Guid.NewGuid().ToString("N"));
        var missingOwner = Path.Combine(_root, "missing-owner.exe");
        await File.WriteAllTextAsync(_recordPath, JsonSerializer.Serialize(new
        {
            ownerExecutablePath = missingOwner,
            generationDirectory = _root,
            packagePath = Path.Combine(_root, "package.zip"),
            signaturePath = Path.Combine(_root, "package.zip.sig"),
            publicKeyBase64 = "public-key",
            port = 5280,
            roleDirectory,
        }));
        using var factory = new OwnerControlClientFactory(_recordPath);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            factory.GetStatusAsync(cancellation.Token));
    }

    [Fact]
    public async Task CancelAsync_WhenCancelled_StopsUnderlyingOperation()
    {
        var control = new BlockingControl();
        using var factory = new OwnerControlClientFactory(_recordPath);
        typeof(OwnerControlClientFactory).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(factory, control);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            factory.CancelAsync("request-1", cancellation.Token));
    }

    [Fact]
    public async Task RestartAsync_WhenOperationInFlight_CancelsWithoutBlockingDispatcher()
    {
        var control = new BlockingControl();
        using var db = new TestDb();
        DbInitializer.Initialize(db.CreateFactory());
        using var settings = new AppSettingsService(db.CreateFactory());
        using var factory = new OwnerControlClientFactory(_recordPath);
        typeof(OwnerControlClientFactory).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(factory, control);
        await using var host = new SocketOwnerProxyHost(factory, settings);
        var operation = factory.CancelAsync("request-1");
        await control.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var restart = Task.Run(() => host.RestartAsync(cancellation.Token));
        try
        {
            var completed = await Task.WhenAny(restart, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(restart, completed);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart);
        }
        finally
        {
            control.Release();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            try { await restart.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Reset_WhenOperationInFlight_WaitsBeforeDisposingClient()
    {
        var control = new BlockingControl();
        using var factory = new OwnerControlClientFactory(_recordPath);
        typeof(OwnerControlClientFactory).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(factory, control);

        var operation = factory.CancelAsync("request-1");
        await control.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reset = Task.Run(factory.Reset);
        await Task.Delay(50);

        Assert.NotNull(typeof(OwnerControlClientFactory).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(factory));
        control.Release();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await reset.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(typeof(OwnerControlClientFactory).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(factory));
    }

    private sealed class BlockingControl : IOwnerControlClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public void Release() => _release.TrySetResult();
        public void Dispose() => Disposed = true;
        public Task<GenerationStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GenerationStatus());
        public Task<HandoffSnapshot> GetHandoffAsync() => Task.FromResult(new HandoffSnapshot());
        public Task RegisterAsync(Guid generationId, string pipeName) => Task.CompletedTask;
        public Task<QueuedList> ListQueuedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedList());
        public Task<QueuedReply> GetQueuedAsync(string requestId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new QueuedReply());
        public async Task<CancelResponse> CancelAsync(string requestId, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new CancelResponse { Result = CancelResponse.Types.Result.Cancelled };
        }
        public Task<SetPriorityResponse> SetPriorityAsync(string requestId, RequestPriority priority,
            CancellationToken cancellationToken = default) => Task.FromResult(new SetPriorityResponse());
        public Task<bool> InvalidateConfigurationAsync(ulong revision, IReadOnlyCollection<string> changedAreas) =>
            Task.FromResult(true);
        public Task<IReadOnlyList<KeeperEvent>> WatchEventsAsync(ulong afterEventId,
            IReadOnlyCollection<string> areas, string? generationId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<KeeperEvent>>([]);
        public Task<Acknowledgement> StopListenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new Acknowledgement());
        public Task<Acknowledgement> ShutdownAsync() => Task.FromResult(new Acknowledgement());
        public Task<Acknowledgement> PrepareHandoffAsync(PrepareHandoffRequest request) =>
            Task.FromResult(new Acknowledgement());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
