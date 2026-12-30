using System.Text.RegularExpressions;

namespace router_balancing_test.Ui;

/// <summary>
/// CONTRACT source cho T007 (spec 005 — audit-truth-table §2/D1/D3/D8/D9 + US1/US3):
/// UI hiển thị vòng đời/model thật/nguồn hủy đúng nguồn sự thật — test project không
/// tham chiếu app MAUI nên khóa bằng source-contract (pattern <c>UiServiceRegistrationTests</c>).
/// </summary>
public sealed class ObservabilityUiContractTests
{
    [Fact]
    public void TraceColors_MapsWaitingToDistinctDot_NotPlainWhite()
    {
        var source = File.ReadAllText(SourcePath("router-balancing", "Components", "Shared", "TraceColors.cs"));

        // Waiting phải có nhánh riêng (không rơi vào _ → trắng như Queued) và phân biệt
        // bằng ring vàng đứt — cùng visual marker Parked của Live Trace (spec 005 D1)
        Assert.Contains("ApiCallState.Waiting =>", source, StringComparison.Ordinal);
        Assert.Contains(@"""trace-dot--white trace-dot--park""", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ApiMonitorPanel_ShowsWaitingCount_AndReadsStateThroughCentralMapping()
    {
        var source = File.ReadAllText(SourcePath("router-balancing", "Components", "Shared", "ApiMonitorPanel.razor"));

        // Strip/legend có Waiting (item trống khi chưa có park = lỗi thiếu key)
        Assert.Contains("trace.count.waiting", source, StringComparison.Ordinal);
        // Đếm state KHÔNG map inline — đi qua LifecycleMapping (nguồn duy nhất, D10)
        Assert.Contains("LifecycleMapping.MonitorState(", source, StringComparison.Ordinal);
        // Dot màu qua overload record của TraceColors (mapping trung tâm bên trong)
        Assert.Contains("TraceColors.ForState(record)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RequestDetailModal_ShowsResolvedModel_ComboBreadcrumb_AndCancelSource()
    {
        var source = File.ReadAllText(SourcePath("router-balancing", "Components", "Shared", "RequestDetailModal.razor"));

        // Model thật (ResolvedModel từ Route — không suy diễn từ alias) + combo breadcrumb lồng
        Assert.Contains("detail.resolvedModel", source, StringComparison.Ordinal);
        Assert.Contains("detail.combo", source, StringComparison.Ordinal);
        Assert.Contains("ComboPath", source, StringComparison.Ordinal);
        // Nguồn hủy: 4 nguồn có label riêng, thiếu nguồn (null) → "—" tại chỗ hiển thị
        Assert.Contains("detail.cancelSource", source, StringComparison.Ordinal);
        foreach (var key in new[] { "trace.cancel.client", "trace.cancel.userApi", "trace.cancel.system", "trace.cancel.upstream" })
            Assert.Contains(key, source, StringComparison.Ordinal);
        Assert.Contains("CancelSourceLabel(record.CancelSource) ?? \"—\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Translations_CancelSourceKeys_AreSnakeCaseConsistent_NoWhitespaceDrift()
    {
        // Key mới phải được định nghĩa đúng tên trong Translations (en + vi) — lệch tên
        // làm LocalizationService trả chính key ra UI (rò key ra màn hình)
        var source = File.ReadAllText(SourcePath("src", "RouterBalancing.Core", "Localization", "Translations.cs"));
        // 4 key cancel được khóa presence trong razor (test nguồn huỷ) — khóa cả định nghĩa tại đây:
        // thiếu định nghĩa thì LocalizationService trả chính key ra màn hình.
        foreach (var key in new[] { "trace.count.waiting", "detail.combo", "detail.resolvedModel", "detail.cancelSource", "trace.cancel.client", "trace.cancel.userApi", "trace.cancel.system", "trace.cancel.upstream" })
            Assert.Equal(2, Regex.Matches(source, Regex.Escape($@"""{key}""]")).Count);
    }

    private static string SourcePath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "router-balancing.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine([directory?.FullName
            ?? throw new InvalidOperationException("Cannot locate router-balancing.slnx."), .. parts]);
    }
}
