using System.Runtime.InteropServices;
using JeekPhoto.Core.Imaging;
using JeekTools;

namespace JeekPhoto.Services;

/// <summary>
/// Background generation follows what the user is doing: full speed when away, a few workers
/// while the computer is in use, and none during full-screen games, videos or presentations.
/// </summary>
public sealed class ActivityGovernor : IWorkloadGovernor
{
    private static readonly TimeSpan IdleThreshold = TimeSpan.FromMinutes(2);

    public int AllowedParallelism(int configuredMaximum)
    {
        if (IsFullScreenBusy())
            return 0;
        return UserActivityDetector.GetIdleTimeMs() >= IdleThreshold.TotalMilliseconds
            ? configuredMaximum
            : Math.Max(1, configuredMaximum / 4);
    }

    public string Describe()
    {
        if (IsFullScreenBusy())
            return "全屏程序运行中，后台生成已暂停";
        return UserActivityDetector.GetIdleTimeMs() >= IdleThreshold.TotalMilliseconds ? "电脑空闲，全速生成" : "电脑使用中，降速生成";
    }

    private static bool IsFullScreenBusy() =>
        SHQueryUserNotificationState(out var state) == 0
        && state is QueryUserNotificationState.Busy or QueryUserNotificationState.RunningD3DFullScreen or QueryUserNotificationState.PresentationMode;

    private enum QueryUserNotificationState
    {
        NotPresent = 1,
        Busy = 2,
        RunningD3DFullScreen = 3,
        PresentationMode = 4,
        AcceptsNotifications = 5,
        QuietTime = 6,
        App = 7,
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QueryUserNotificationState state);
}
