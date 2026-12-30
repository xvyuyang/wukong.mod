using WkAccess.A11y;
using WkAccess.Integration;
using WkAccess.Exploration;

namespace WkAccess.BM.Navigation;

// The upstream lock is the sole owner of a local route. Story requests are
// owned by the station session and have no scan owner.
internal static class RouteFollower
{
    public static event Action<string>? Arrived, AutoStopped;
    public static bool IsFollowing => Journey.Active;
    public static NavMenu.NavPoint? CurrentOwner { get; private set; }

    public static void StartFollowTo(NavMenu.NavPoint point)
    {
        Stop();
        var trace = RouteStartTrace.Create();
        if (Journey.Begin(point.Actor, trace))
        {
            CurrentOwner = point;
            A11yLog.Info($"[导航] 已开始规划路线，目标={point.Name}");
        }
        else A11yLog.Warning($"[导航] 未能开始规划，目标={point.Name}，探索已启动={Journey.Initialized}{trace?.Failure(point.Name)}");
    }

    public static void Finished(bool arrived)
    {
        var owner = CurrentOwner;
        if (owner == null) return;
        if (arrived) Arrived?.Invoke(owner.Name);
        else AutoStopped?.Invoke(owner.Name);
        if (CurrentOwner == owner) CurrentOwner = null;
    }

    public static void RequestRepath() => Journey.Refresh();
    public static void SpeakHeadingGuide() => Journey.Heading();
    public static void SpeakProgress() => Journey.Status();
    public static void StopIfOwner(object? owner)
    {
        if (owner != null && ReferenceEquals(owner, CurrentOwner)) Stop();
    }
    public static void ReleaseOwner() => CurrentOwner = null;
    public static void Stop()
    {
        ReleaseOwner();
        Journey.Cancel();
    }
}
