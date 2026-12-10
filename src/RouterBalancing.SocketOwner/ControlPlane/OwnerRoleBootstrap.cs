using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace RouterBalancing.SocketOwner.ControlPlane;

/// <summary>Role được phép gọi Owner control plane.</summary>
public enum OwnerRole
{
    /// <summary>MAUI UI.</summary>
    Ui,

    /// <summary>Updater/update broker.</summary>
    Updater,
}

/// <summary>Connection record trả về cho role hợp lệ; capability không được log.</summary>
public sealed record OwnerRoleConnection(OwnerRole Role, string PipeName, Guid OwnerEpoch, string Capability);

/// <summary>Phát hành và đọc role connection records bảo vệ bằng DPAPI CurrentUser.</summary>
public sealed class OwnerRoleBootstrap
{
    private readonly string _directory;
    private readonly SemaphoreSlim _sync = new(1, 1);

    /// <summary>Tạo runtime metadata directory có ACL current user.</summary>
    public OwnerRoleBootstrap(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        _directory = directory;
        Directory.CreateDirectory(_directory);
        ApplyCurrentUserAcl(_directory);
    }

    /// <summary>Phát hành capability mới cho role và lưu secret dưới DPAPI.</summary>
    public async Task<OwnerRoleConnection> IssueAsync(OwnerRole role, string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI role records are supported only on Windows.");
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        await _sync.WaitAsync();
        try
        {
            var epoch = await EnsureEpochAsync();
            var capability = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var protectedCapability = ProtectedData.Protect(Encoding.UTF8.GetBytes(capability), null,
                DataProtectionScope.CurrentUser);
            var record = new StoredRecord(pipeName, epoch, Convert.ToBase64String(protectedCapability));
            var path = RolePath(role);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(record));
            ApplyCurrentUserAcl(path);
            return new OwnerRoleConnection(role, pipeName, epoch, capability);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>Đọc role record và từ chối role/epoch cũ mà không lộ capability trong error.</summary>
    public async Task<OwnerRoleConnection> ReadAsync(OwnerRole role, Guid expectedEpoch,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI role records are supported only on Windows.");
        await _sync.WaitAsync(cancellationToken);
        try
        {
            var record = await ReadStoredAsync(role, cancellationToken);
            if (record.OwnerEpoch != expectedEpoch)
                throw new InvalidDataException("Role connection is invalid or stale.");
            var plaintext = ProtectedData.Unprotect(Convert.FromBase64String(record.ProtectedCapability),
                null, DataProtectionScope.CurrentUser);
            return new OwnerRoleConnection(role, record.PipeName, record.OwnerEpoch,
                Encoding.UTF8.GetString(plaintext));
        }
        catch (Exception ex) when (ex is not InvalidDataException and not OperationCanceledException)
        {
            throw new InvalidDataException("Role connection is invalid or stale.", ex);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>Đọc owner epoch hiện tại rồi role record tương ứng.</summary>
    public async Task<OwnerRoleConnection> ReadCurrentAsync(OwnerRole role,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(EpochPath) || !Guid.TryParse(
                await File.ReadAllTextAsync(EpochPath, cancellationToken), out var epoch))
            throw new InvalidDataException("Owner epoch is unavailable.");
        return await ReadAsync(role, epoch, cancellationToken);
    }

    /// <summary>Rotate epoch và cấp capability mới cho các role đã đăng ký.</summary>
    public async Task<Guid> RotateAsync()
    {
        var previous = new List<(OwnerRole Role, string PipeName)>();
        var epoch = Guid.NewGuid();
        await _sync.WaitAsync();
        try
        {
            foreach (OwnerRole role in Enum.GetValues<OwnerRole>())
            {
                var path = RolePath(role);
                if (!File.Exists(path)) continue;
                try { previous.Add((role, (await ReadStoredAsync(role)).PipeName)); }
                catch (InvalidDataException)
                {
                    // Runtime hỏng không có authority; Owner sẽ cấp role/capability mới sau rotate.
                }
            }
            await File.WriteAllTextAsync(EpochPath, epoch.ToString());
            ApplyCurrentUserAcl(EpochPath);
        }
        finally
        {
            _sync.Release();
        }

        foreach (var (role, pipeName) in previous)
            await IssueAsync(role, pipeName);
        return epoch;
    }

    private string EpochPath => Path.Combine(_directory, "owner-epoch");
    private string RolePath(OwnerRole role) => Path.Combine(_directory, $"{role.ToString().ToLowerInvariant()}-owner.json");

    private async Task<Guid> EnsureEpochAsync()
    {
        if (File.Exists(EpochPath) && Guid.TryParse(await File.ReadAllTextAsync(EpochPath), out var existing))
            return existing;
        var created = Guid.NewGuid();
        await File.WriteAllTextAsync(EpochPath, created.ToString());
        ApplyCurrentUserAcl(EpochPath);
        return created;
    }

    private async Task<StoredRecord> ReadStoredAsync(OwnerRole role,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var record = JsonSerializer.Deserialize<StoredRecord>(
                await File.ReadAllTextAsync(RolePath(role), cancellationToken));
            if (record is null || string.IsNullOrEmpty(record.PipeName) || record.OwnerEpoch == Guid.Empty
                || string.IsNullOrEmpty(record.ProtectedCapability))
            {
                throw new InvalidDataException("Role connection is invalid or stale.");
            }
            return record;
        }
        catch (Exception ex) when (ex is not InvalidDataException and not OperationCanceledException)
        {
            throw new InvalidDataException("Role connection is invalid or stale.", ex);
        }
    }

    private static void ApplyCurrentUserAcl(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var identity = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Cannot resolve current Windows identity.");
        if (Directory.Exists(path))
        {
            var security = new DirectorySecurity();
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
    }

    private sealed record StoredRecord(string PipeName, Guid OwnerEpoch, string ProtectedCapability);
}
