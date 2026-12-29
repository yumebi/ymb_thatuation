namespace YmbThatuation.Services;

/// <summary>WebView2のブラウザプロセスが落ちた時の、再起動の判断。</summary>
public static class CrashRecovery
{
    public const string RecoveredArg = "--recovered";
    public const string HiddenArg = "--hidden";

    /// <summary>自動再起動した後、これより早くまた落ちたら、繰り返さない。</summary>
    public static readonly TimeSpan MinUptime = TimeSpan.FromMinutes(2);

    public static bool ShouldRestart(bool startedByRecovery, TimeSpan uptime) =>
        !startedByRecovery || uptime >= MinUptime;
}
