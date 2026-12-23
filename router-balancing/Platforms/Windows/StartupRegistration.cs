using Microsoft.Win32;
using RouterBalancing.Core.Platform;

namespace router_balancing.Platforms.Windows;

/// <summary>HKCU Run — không cần quyền admin; giá trị là đường dẫn exe bọc trong nháy kép.</summary>
internal sealed class StartupRegistration : IStartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "router-balancing";

    /// <summary>
    /// "Đã bật" = giá trị Run tồn tại VÀ trỏ đúng exe đang chạy (so không phân biệt hoa/thường,
    /// bỏ nháy kép). Setting là nguồn sự thật: path cũ sau khi exe bị di chuyển phải bị coi là
    /// chưa đăng ký, để sync ghi lại giá trị đúng thay vì tin rằng key đã ổn.
    /// </summary>
    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            var stored = key?.GetValue(ValueName) as string;
            var current = Environment.ProcessPath;
            if (stored is null || current is null) return false;
            return string.Equals(Unquote(stored.Trim()), ResolveStableLauncherPath(current), StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enabled)
        {
            var exe = Environment.ProcessPath
                ?? throw new InvalidOperationException("Không xác định được đường dẫn exe để đăng ký khởi động.");
            key.SetValue(ValueName, $"\"{ResolveStableLauncherPath(exe)}\"");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>Bỏ nháy kép bọc ngoài - giá trị Run có thể do người dùng ghi tay không theo format của app.</summary>
    /// <summary>
    /// Startup luôn trỏ root launcher (bootstrapper) cho cả layout Generations lẫn stable
    /// (root có bundle.json + Owner); layout không nhận diện được giữ nguyên đường dẫn App
    /// như trước. Logon phải đi qua orchestration của stable launch, không chạy App exe trực tiếp.
    /// </summary>
    internal static string ResolveStableLauncherPath(string processPath)
    {
        var full = Path.GetFullPath(processPath);
        var appDirectory = Directory.GetParent(full);
        if (appDirectory is null || appDirectory.Name != "App") return full;
        var root = RouterBalancing.Contracts.Generations.GenerationInstallLayout.ResolveInstallRoot(full);
        if (string.Equals(root, appDirectory.FullName, StringComparison.OrdinalIgnoreCase)) return full;
        var launcher = Path.Combine(root, "router-balancing-launcher.cmd");
        return File.Exists(launcher) ? launcher : Path.Combine(root, Path.GetFileName(full));
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
}
