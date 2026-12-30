using System.Collections.Generic;

namespace WkAccess.Exploration;

// Only created by the diagnostic build for an explicit lock. Never retain an actor.
internal sealed class RouteStartTrace
{
    private static readonly HashSet<string> Seen = new();
    private string _reason = "目标为空";
    internal string Phase = "启动";

    internal static RouteStartTrace? Create()
    {
#if WK_TRACE_ROUTE_START
        return new RouteStartTrace();
#else
        return null;
#endif
    }

    internal void Mark(string reason) => _reason = reason;

    internal string Failure(string name)
    {
        string message = $"，阶段={Phase}，原因={_reason}";
        lock (Seen)
            return Seen.Count < 12 && Seen.Add(name + message) ? message : "";
    }
}
