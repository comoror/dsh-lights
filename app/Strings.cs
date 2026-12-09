using System.Globalization;

namespace DshLights;

/// <summary>
/// Every user-facing string, in Chinese and English.
///
/// The strip has no locale resources and no localisation framework: two
/// languages and twenty strings do not justify one. The language follows the
/// Windows UI culture, and <c>DSH_LIGHTS_LANG=zh|en</c> overrides it, which is
/// also how the English build is checked on a Chinese machine.
/// </summary>
internal static class Strings
{
    private static readonly bool Chinese = ResolveChinese();

    private static bool ResolveChinese()
    {
        var forced = Environment.GetEnvironmentVariable("DSH_LIGHTS_LANG")?.Trim().ToLowerInvariant();
        if (forced is "zh" or "zh-cn" or "zh-hans") return true;
        if (forced is "en" or "en-us") return false;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    }

    private static string T(string chinese, string english) => Chinese ? chinese : english;

    // Menu
    public static string MenuResetPosition => T("回到顶部居中", "Center at top");
    public static string MenuAutostart => T("开机自启", "Start with Windows");
    public static string MenuSound => T("提示音", "Sound");
    public static string MenuCheckOnStart => T("启动时检查更新", "Check for updates on start");
    public static string MenuCheck => T("检查更新", "Check for updates");
    public static string MenuChecking => T("检查更新（查询中…）", "Checking for updates…");
    public static string MenuDownloading => T("正在下载更新…", "Downloading update…");
    public static string MenuQuit => T("退出 DSH Lights", "Quit DSH Lights");
    public static string MenuCheckAvailable(string version) =>
        T($"检查更新（{version} 可用）", $"Check for updates ({version} available)");

    // Empty state: "idle" only makes sense once the Host has spoken. Before
    // that the strip has no data at all, and saying "idle" implies it does.
    public static string Idle => T("空闲", "idle");
    public static string NoHost => T("未连接 DSH · 还没装插件？", "no DSH yet — plugin installed?");

    /// <summary>A lane whose Session has no title yet.</summary>
    public static string Untitled => T("未命名会话", "untitled session");
    public static string NoHostTip => T(
        "灯条本身不读会话，需要先安装仓库里的 plugin/ 目录。详见 README 的「安装」。",
        "The strip cannot see Sessions by itself. Install the plugin/ directory from this repository first — see Install in the README.");

    // Update flow
    public static string CheckFailed => T(
        "检查更新失败：网络不可用或没有发布版本。",
        "Update check failed: no network, or nothing has been released yet.");
    public static string UpToDate(string version) =>
        T($"已是最新版本 v{version}。", $"You are on the latest version, v{version}.");
    public static string NewVersion(string version, string current) =>
        T($"发现新版本 {version}（当前 v{current}）。", $"Version {version} is available (you have v{current}).");
    public static string InstallPrompt => T(
        "现在下载到「下载」文件夹？下载完成后灯条会退出并启动新版本。",
        "Download it to your Downloads folder? The strip will quit and start the new version.");
    public static string ManualDownloadPrompt => T(
        "这个版本没有直接下载地址，打开发布页？",
        "This release has no direct download URL. Open the release page?");
    public static string ChecksumMismatch => T(
        "下载文件的 SHA-256 与清单不符。",
        "The downloaded file's SHA-256 does not match the manifest.");
    public static string DownloadFailed(string error) =>
        T($"下载更新失败：{error}\n\n可以到发布页手动下载。", $"Download failed: {error}\n\nYou can also download it from the release page.");
    public static string LaunchFailed(string path) =>
        T($"新版本已下载到：\n{path}\n\n但自动启动失败，请手动运行。", $"The new version was saved to:\n{path}\n\nStarting it automatically failed; please run it yourself.");
}
