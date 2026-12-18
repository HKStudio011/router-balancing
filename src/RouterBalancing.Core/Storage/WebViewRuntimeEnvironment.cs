namespace RouterBalancing.Core.Storage;

/// <summary>Đặt WebView2 user-data ngoài application payload để runtime không làm bẩn manifest.</summary>
public static class WebViewRuntimeEnvironment
{
    /// <summary>Tạo runtime WebView directory và export biến môi trường trước khi WebView khởi tạo.</summary>
    public static string Configure(string runtimeDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(runtimeDirectory);
        var directory = Path.Combine(Path.GetFullPath(runtimeDirectory), "webview2");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", directory);
        return directory;
    }
}
