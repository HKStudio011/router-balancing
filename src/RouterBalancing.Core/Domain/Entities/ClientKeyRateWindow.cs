namespace RouterBalancing.Core.Domain;

/// <summary>Fixed window RPM/TPM 60 giây của một client key, dùng chung giữa các Keeper generation.</summary>
public class ClientKeyRateWindow
{
    /// <summary>PK và FK tới <see cref="ClientKey"/>.</summary>
    public long ClientKeyId { get; set; }

    /// <summary>UTC ticks khi window hiện tại bắt đầu.</summary>
    public long WindowStartedAtTicks { get; set; }

    /// <summary>Số admission đã chấp nhận trong window.</summary>
    public long Requests { get; set; }

    /// <summary>Số token đã hoàn tất ghi nhận trong window.</summary>
    public long Tokens { get; set; }

    /// <summary>Key sở hữu window; xóa key sẽ cascade window.</summary>
    public ClientKey? ClientKey { get; set; }
}
