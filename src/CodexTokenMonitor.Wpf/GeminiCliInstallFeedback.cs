namespace CodexTokenMonitor;

internal static class GeminiCliInstallFeedback
{
    internal const string MissingCli = "未找到 Antigravity CLI（agy）";

    internal static string Format(GeminiCliInstallResult result) => result.Status switch
    {
        GeminiCliInstallStatus.Installed => $"Antigravity CLI {result.Version} 已安装，版本检查通过。",
        GeminiCliInstallStatus.AlreadyInstalled => $"已检测到 Antigravity CLI {result.Version}，版本检查通过。",
        GeminiCliInstallStatus.InstallationInProgress => "另一个监控器实例正在安装 Antigravity CLI。请稍后重试。",
        GeminiCliInstallStatus.DownloadFailed => "无法下载 Google 安装脚本。请检查网络后重试。",
        GeminiCliInstallStatus.TimedOut => "安装 Antigravity CLI 超时。请检查网络后重试。",
        GeminiCliInstallStatus.VerificationFailed => "无法通过 agy --version 验证安装。请检查安装后重试。",
        _ => "Google 安装程序未能完成安装。请重试。"
    };
}
