using RouterBalancing.Contracts.Generations;

namespace RouterBalancing.LegacyMigrationBootstrap;

/// <summary>Trạng thái kết thúc của migration, không đồng nghĩa process đã exit là thành công.</summary>
public enum MigrationOutcomeState
{
    Committed,
    RolledBack,
    RecoveryRequired,
}

/// <summary>Outcome không nhạy cảm dùng cho diagnostics và released-binary acceptance.</summary>
public sealed record MigrationOutcome
{
    public MigrationOutcomeState State { get; init; }
    public string? ReleaseId { get; init; }
    public string? GenerationDirectory { get; init; }
    public int? AppProcessId { get; init; }
    public int? LegacyProcessId { get; init; }
    public string? Error { get; init; }
    public int ProcessExitCode { get; init; }

    /// <summary>Kiểm tra outcome trước khi persist để không ghi trạng thái giả hoặc PID không hợp lệ.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(State))
            throw new InvalidDataException("Migration outcome state is invalid.");
        if (ReleaseId is not null)
            GenerationBundleManifestLoader.ValidateReleaseId(ReleaseId);
        if (GenerationDirectory is not null && !Path.IsPathRooted(GenerationDirectory))
            throw new InvalidDataException("Generation directory must be absolute.");
        ValidatePid(AppProcessId);
        ValidatePid(LegacyProcessId);
        if (State == MigrationOutcomeState.Committed && (ProcessExitCode != 0 || Error is not null))
            throw new InvalidDataException("Committed outcome cannot contain a failure.");
        if (State == MigrationOutcomeState.RecoveryRequired && string.IsNullOrWhiteSpace(Error))
            throw new InvalidDataException("RecoveryRequired outcome requires an error explanation.");
    }

    private static void ValidatePid(int? processId)
    {
        if (processId is <= 0)
            throw new InvalidDataException("Process identity must be positive.");
    }
}
