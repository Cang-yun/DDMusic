namespace CloudLitePlayer;

public static class AppInfo
{
    public const string Id = "DDMusic";
    public static string Name { get; } = typeof(AppInfo).Assembly.GetName().Name!;
    public static string Version => typeof(AppInfo).Assembly.GetName().Version!.ToString(3);
    public static string VersionLabel => $"{Name} v{Version}";
    public static string ExecutableName => Name + ".exe";
    public static string DesktopLyricsTitle => Name + " 桌面歌词";
    public static string InstallerTitle => Name + " 安装与更新";
}
