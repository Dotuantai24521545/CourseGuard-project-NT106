internal enum ClassroomAddFailure
{
    None,
    RoomFull,
    RoomClosed
}

/// <summary>
/// Thread-safe list of signaling connections per classroom session. One connection per user, session
/// and channel: a reconnect replaces the previous socket instead of doubling every forwarded signal.
/// A channel is one kind of client socket (the WebRTC page and the native classroom form each open
/// their own), so the two sockets of one classroom window never replace each other.
/// Also tracks a per-session close version under the same lock so in-flight student joins cannot
/// slip past a concurrent room close. Free of ASP.NET types so the rules can be unit tested.
/// </summary>
internal sealed class ClassroomRoster<TPeer> where TPeer : class
{
    private sealed record Entry(Guid Key, int User, int Session, string Channel, TPeer Peer);
    private readonly object sync = new();
    private readonly Dictionary<Guid, Entry> entries = new();
    private readonly Dictionary<int, long> closeVersions = new();
    private long nextEpoch;

    public sealed record AddResult(bool Accepted, IReadOnlyList<TPeer> Replaced, ClassroomAddFailure Failure = ClassroomAddFailure.None, long Epoch = 0);

    /// <summary>Captures the session's close version before checking DB access so a concurrent
    /// <see cref="CloseSession"/> is observed atomically when <see cref="Add"/> runs.</summary>
    public long GetCloseVersion(int session)
    {
        lock (sync)
            return closeVersions.TryGetValue(session, out var version) ? version : 0;
    }

    /// <summary>Adds a connection. Older connections of the same user in the same session and
    /// <paramref name="channel"/> are removed and returned so the caller can close them. Rejected when
    /// the session was closed after <paramref name="expectedCloseVersion"/> was captured, or when the
    /// room is full.</summary>
    public AddResult Add(Guid key, int user, int session, TPeer peer, int maxConnectionsPerSession, long? expectedCloseVersion = null, string channel = "")
    {
        lock (sync)
        {
            if (expectedCloseVersion.HasValue)
            {
                long currentVersion = closeVersions.TryGetValue(session, out var version) ? version : 0;
                if (currentVersion != expectedCloseVersion.Value)
                    return new(false, Array.Empty<TPeer>(), ClassroomAddFailure.RoomClosed);
            }
            var replaced = entries.Values.Where(e => e.Session == session && e.User == user && e.Channel == channel).ToList();
            int others = entries.Values.Count(e => e.Session == session) - replaced.Count;
            if (others >= maxConnectionsPerSession) return new(false, Array.Empty<TPeer>(), ClassroomAddFailure.RoomFull);
            foreach (var entry in replaced) entries.Remove(entry.Key);
            long epoch = ++nextEpoch;
            entries[key] = new(key, user, session, channel, peer);
            return new(true, replaced.Select(e => e.Peer).ToList(), ClassroomAddFailure.None, epoch);
        }
    }

    /// <summary>Atomically advances the session close version and returns every connection in the
    /// session except those matched by <paramref name="exceptUser"/>, so the caller can close them.
    /// Together with the version check in <see cref="Add"/>, no student can register after this call
    /// with an access check made while the room was still open.
    /// Entries stay registered until their socket ends: <see cref="Remove"/> then reports the leave,
    /// so the teacher's page drops the student's tile like for any other disconnect.</summary>
    public IReadOnlyList<TPeer> CloseSession(int session, Func<int, bool>? exceptUser = null)
    {
        lock (sync)
        {
            closeVersions[session] = (closeVersions.TryGetValue(session, out var version) ? version : 0) + 1;
            return entries.Values
                .Where(e => e.Session == session && (exceptUser is null || !exceptUser(e.User)))
                .Select(e => e.Peer)
                .ToList();
        }
    }

    /// <summary>Removes a connection. Returns true only when this key was still registered and the
    /// user has no other connection left in the session on the same channel, i.e. the user really
    /// left that part of the room (for the WebRTC channel: their video tile should go).</summary>
    public bool Remove(Guid key)
    {
        lock (sync)
        {
            if (!entries.Remove(key, out var removed)) return false;
            return !entries.Values.Any(e => e.Session == removed.Session && e.User == removed.User && e.Channel == removed.Channel);
        }
    }

    /// <summary>Recipients of a signal on the sender's channel: everyone else in the session, or only <paramref name="receiver"/>.</summary>
    public IReadOnlyList<TPeer> Targets(Guid sender, int session, int? receiver)
    {
        lock (sync)
        {
            string? channel = entries.TryGetValue(sender, out var source) ? source.Channel : null;
            return entries.Values
                .Where(e => e.Key != sender
                    && e.Session == session
                    && (channel is null || e.Channel == channel)
                    && (receiver is null || e.User == receiver))
                .Select(e => e.Peer).ToList();
        }
    }

    /// <summary>Connections in a session, optionally filtered by channel and leaving out users matched by <paramref name="exceptUser"/>.</summary>
    public IReadOnlyList<TPeer> InSession(int session, Func<int, bool>? exceptUser = null, string? channel = null)
    {
        lock (sync)
            return entries.Values
                .Where(e => e.Session == session
                    && (channel is null || e.Channel == channel)
                    && (exceptUser is null || !exceptUser(e.User)))
                .Select(e => e.Peer).ToList();
    }
}

internal static class ClassroomSignalRules
{
    /// <summary>Signal types only the teacher may send: they mute, kick or turn away other participants.</summary>
    public static bool IsTeacherOnly(string type) =>
        type.StartsWith("teacher-", StringComparison.OrdinalIgnoreCase)
        || type.Equals("room-full", StringComparison.OrdinalIgnoreCase)
        || type.Equals("screen-share-state", StringComparison.OrdinalIgnoreCase)
        || type.Contains("CLOSE", StringComparison.OrdinalIgnoreCase);
}
