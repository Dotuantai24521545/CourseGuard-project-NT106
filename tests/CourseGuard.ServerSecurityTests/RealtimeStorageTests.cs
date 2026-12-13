// Tests for chat upload validation, classroom connection roster and ICE configuration (member 4 scope).
static class RealtimeStorageTests
{
    public static void Run(Action<bool, string> check)
    {
        UploadPolicy(check);
        Roster(check);
        SignalRules(check);
        IceServers(check);
    }

    static readonly byte[] Png = { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13 };
    static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16 };

    static void UploadPolicy(Action<bool, string> check)
    {
        var pdf = System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 test");
        var ok = ChatUploadPolicy.CheckFile("bai-tap.pdf", "", pdf);
        check(ok.Allowed && ok.MimeType == "application/pdf", "chat file: allowed extension accepted, MIME derived on server");
        check(ChatUploadPolicy.CheckFile("C:\\Users\\a\\..\\bai.pdf", null, pdf).FileName == "bai.pdf", "chat file: client path stripped from file name");
        check(ChatUploadPolicy.CheckFile("../../etc/bai.pdf", null, pdf).FileName == "bai.pdf", "chat file: traversal segments stripped");
        check(!ChatUploadPolicy.CheckFile("virus.exe", "", pdf).Allowed, "chat file: .exe rejected");
        check(!ChatUploadPolicy.CheckFile("script.ps1", "", pdf).Allowed, "chat file: script rejected");
        check(!ChatUploadPolicy.CheckFile("noext", "", pdf).Allowed, "chat file: missing extension rejected");
        check(!ChatUploadPolicy.CheckFile("a.pdf", "", Array.Empty<byte>()).Allowed, "chat file: empty file rejected");
        check(!ChatUploadPolicy.CheckFile("a.pdf", "", null).Allowed, "chat file: null bytes rejected (no 500)");
        check(!ChatUploadPolicy.CheckFile("a.pdf", "", new byte[ChatUploadPolicy.MaxFileBytes + 1]).Allowed, "chat file: over 5 MB rejected");
        check(ChatUploadPolicy.CheckFile("a.pdf", "", new byte[ChatUploadPolicy.MaxFileBytes]).Allowed, "chat file: exactly 5 MB accepted");
        check(!ChatUploadPolicy.CheckFile("a.pdf", new string('x', 4001), pdf).Allowed, "chat file: caption over 4000 chars rejected");
        check(!ChatUploadPolicy.CheckFile(new string('a', 251) + ".pdf", "", pdf).Allowed, "chat file: file name over 250 chars rejected");

        var exe = new byte[0x100]; exe[0] = (byte)'M'; exe[1] = (byte)'Z'; BitConverter.GetBytes(0x80).CopyTo(exe, 0x3C);
        exe[0x80] = (byte)'P'; exe[0x81] = (byte)'E';
        check(!ChatUploadPolicy.CheckFile("tai-lieu.pdf", "", exe).Allowed, "chat file: renamed Windows executable rejected");
        var mzText = System.Text.Encoding.ASCII.GetBytes("MZ company report " + new string('x', 100));
        check(ChatUploadPolicy.CheckFile("report.txt", "", mzText).Allowed, "chat file: text that merely starts with MZ accepted");

        check(ChatUploadPolicy.CheckFile("anh.PNG", "", Png).Allowed, "chat file: real PNG accepted (case-insensitive extension)");
        check(!ChatUploadPolicy.CheckFile("anh.png", "", pdf).Allowed, "chat file: .png that is not a PNG rejected");
        check(ChatUploadPolicy.CheckFile("anh.jpg", "", Jpeg).MimeType == "image/jpeg", "chat file: JPEG mapped to image/jpeg");

        var one = new ChatUploadPolicy.ImageItem("a.png", "image/png", Png);
        check(ChatUploadPolicy.CheckImageGroup("", new[] { one }) is null, "chat images: one PNG accepted");
        check(ChatUploadPolicy.CheckImageGroup(null, Enumerable.Repeat(one, 6).ToList()) is not null, "chat images: more than 5 rejected");
        check(ChatUploadPolicy.CheckImageGroup("", null) is not null, "chat images: missing list rejected (no 500)");
        check(ChatUploadPolicy.CheckImageGroup("", new[] { new ChatUploadPolicy.ImageItem("a.png", "image/png", Jpeg) }) is not null, "chat images: MIME/byte mismatch rejected");
        check(ChatUploadPolicy.CheckImageGroup("", new[] { new ChatUploadPolicy.ImageItem("a.gif", "image/gif", Png) }) is not null, "chat images: unsupported MIME rejected");
        var big = new byte[3 * 1024 * 1024]; Png.CopyTo(big, 0);
        var bigItem = new ChatUploadPolicy.ImageItem("b.png", "image/png", big);
        check(ChatUploadPolicy.CheckImageGroup("", new[] { bigItem, bigItem }) is not null, "chat images: total over 5 MB rejected");
    }

    static void Roster(Action<bool, string> check)
    {
        var roster = new ClassroomRoster<string>();
        Guid teacher = Guid.NewGuid(), studentA = Guid.NewGuid(), studentB = Guid.NewGuid(), other = Guid.NewGuid();
        check(roster.Add(teacher, 1, 10, "teacher", 32).Accepted, "classroom: teacher joins");
        check(roster.Add(studentA, 2, 10, "student-a1", 32).Replaced.Count == 0, "classroom: first student connection replaces nothing");
        roster.Add(other, 9, 99, "other-room", 32);

        check(roster.Targets(teacher, 10, null).SequenceEqual(new[] { "student-a1" }), "classroom: broadcast stays in the session and skips the sender");
        check(roster.Targets(studentA, 10, 1).SequenceEqual(new[] { "teacher" }), "classroom: targeted signal reaches only the receiver");
        check(roster.Targets(studentA, 10, 9).Count == 0, "classroom: cannot target a user in another session");

        var reconnect = roster.Add(studentB, 2, 10, "student-a2", 32);
        check(reconnect.Accepted && reconnect.Replaced.SequenceEqual(new[] { "student-a1" }), "classroom: reconnect replaces the old socket of the same user");
        check(roster.Targets(teacher, 10, null).SequenceEqual(new[] { "student-a2" }), "classroom: signals are not delivered twice after reconnect");
        check(!roster.Remove(studentA), "classroom: closing the replaced socket does not announce a leave");
        check(roster.Remove(studentB), "classroom: closing the last socket of a user announces the leave");
        check(!roster.Remove(studentB), "classroom: removing twice is harmless");

        var full = new ClassroomRoster<string>();
        full.Add(Guid.NewGuid(), 1, 5, "t", 2);
        full.Add(Guid.NewGuid(), 2, 5, "s", 2);
        check(!full.Add(Guid.NewGuid(), 3, 5, "x", 2).Accepted, "classroom: room limit enforced");
        check(full.Add(Guid.NewGuid(), 2, 5, "s-again", 2).Accepted, "classroom: a member can reconnect into a full room");
        check(!full.Add(Guid.NewGuid(), 2, 5, "native", 2, channel: "native").Accepted, "classroom: a second channel cannot exceed the connection limit");

        check(roster.InSession(10, exceptUser: u => u == 1).Count == 0 && roster.InSession(10).SequenceEqual(new[] { "teacher" }),
            "classroom: closing the room selects everyone except the teacher");

        var concurrent = new ClassroomRoster<string>();
        Parallel.For(0, 200, i => concurrent.Add(Guid.NewGuid(), 7, 1, "s" + i, 32));
        check(concurrent.InSession(1).Count == 1, "classroom: concurrent reconnects keep exactly one connection per user");

        // One classroom window opens a WebRTC page socket and a native form socket for the same user.
        var window = new ClassroomRoster<string>();
        var webrtc = Guid.NewGuid();
        var native = Guid.NewGuid();
        var otherWebRtc = Guid.NewGuid();
        var otherNative = Guid.NewGuid();
        var firstWebRtc = window.Add(webrtc, 5, 3, "webrtc", 32, channel: "webrtc");
        var firstNative = window.Add(native, 5, 3, "native", 32, channel: "native");
        window.Add(otherWebRtc, 6, 3, "other-webrtc", 32, channel: "webrtc");
        window.Add(otherNative, 6, 3, "other-native", 32, channel: "native");
        check(firstWebRtc.Accepted && firstNative.Accepted && firstNative.Replaced.Count == 0,
            "classroom: native form socket does not replace the WebRTC page socket of the same window");
        check(window.Targets(webrtc, 3, null).SequenceEqual(new[] { "other-webrtc" }),
            "classroom: WebRTC broadcast only targets WebRTC sockets (never native sockets)");
        check(window.Targets(webrtc, 3, 6).SequenceEqual(new[] { "other-webrtc" }),
            "classroom: targeted WebRTC signal reaches only the receiver's WebRTC socket");
        check(window.Targets(webrtc, 3, 999).Count == 0,
            "classroom: targeted WebRTC signal returns empty when receiver is absent");
        var onlyNativePeer = Guid.NewGuid();
        window.Add(onlyNativePeer, 7, 3, "user7-native", 32, channel: "native");
        check(window.Targets(webrtc, 3, 7).Count == 0,
            "classroom: targeted WebRTC signal does not cross into native channel of receiver");
        check(window.InSession(3, channel: "webrtc").OrderBy(p => p).SequenceEqual(new[] { "other-webrtc", "webrtc" }),
            "classroom: InSession with channel filter returns only that channel's sockets");
        check(window.Targets(native, 3, null).OrderBy(p => p).SequenceEqual(new[] { "other-native", "user7-native" }),
            "classroom: native broadcast only targets native sockets");
        var webRtcReconnect = window.Add(Guid.NewGuid(), 5, 3, "webrtc-2", 32, channel: "webrtc");
        check(webRtcReconnect.Epoch > firstWebRtc.Epoch,
            "classroom: reconnecting advances the connection epoch");
        var nativeReconnect = window.Add(Guid.NewGuid(), 5, 3, "native-2", 32, channel: "native");
        check(nativeReconnect.Replaced.SequenceEqual(new[] { "native" }) && window.InSession(3).OrderBy(p => p).SequenceEqual(new[] { "native-2", "other-native", "other-webrtc", "user7-native", "webrtc-2" }),
            "classroom: native reconnect replaces only the old native socket");
        check(!window.Remove(webrtc), "classroom: closing replaced WebRTC socket does not announce leave");
        check(window.CloseSession(3).OrderBy(p => p).SequenceEqual(new[] { "native-2", "other-native", "other-webrtc", "user7-native", "webrtc-2" }),
            "classroom: room close returns sockets of every channel");

        CloseSynchronization(check);
    }

    static void CloseSynchronization(Action<bool, string> check)
    {
        var roster = new ClassroomRoster<string>();
        roster.Add(Guid.NewGuid(), 1, 10, "teacher", 32);
        var studentInRoom = Guid.NewGuid();
        roster.Add(studentInRoom, 2, 10, "student-in-room", 32);
        roster.Add(Guid.NewGuid(), 9, 20, "other-session-student", 32);

        // Student 3 passes DB check before teacher closes room, then reaches Add after CloseSession.
        long student3Version = roster.GetCloseVersion(10);
        long otherSessionVersion = roster.GetCloseVersion(20);
        var evicted = roster.CloseSession(10, exceptUser: u => u == 1);
        check(evicted.SequenceEqual(new[] { "student-in-room" }), "classroom close: returns connected students to close and keeps teacher");
        check(roster.Remove(studentInRoom), "classroom close: closed student's socket ending still announces the leave to the teacher");
        check(roster.InSession(10).SequenceEqual(new[] { "teacher" }), "classroom close: closed student is gone once its socket ends");

        var lateJoin = roster.Add(Guid.NewGuid(), 3, 10, "student-late", 32, expectedCloseVersion: student3Version);
        check(!lateJoin.Accepted && lateJoin.Failure == ClassroomAddFailure.RoomClosed,
            "classroom close: rejects in-flight student join whose close version is stale");
        check(roster.InSession(10, exceptUser: u => u == 1).Count == 0,
            "classroom close: rejected in-flight student is not registered");

        // Closing session 10 must not interfere with session 20.
        check(roster.Add(Guid.NewGuid(), 10, 20, "other-session-join", 32, expectedCloseVersion: otherSessionVersion).Accepted,
            "classroom close: closing one session does not block joins in another session");
        check(roster.InSession(20).Count == 2, "classroom close: other session participants stay connected");

        // Re-opening lets a fresh student read the new close version and join.
        long reopenedVersion = roster.GetCloseVersion(10);
        check(reopenedVersion > student3Version, "classroom close: close version advances on close");
        check(roster.Add(Guid.NewGuid(), 3, 10, "student-reopened", 32, expectedCloseVersion: reopenedVersion).Accepted,
            "classroom close: fresh join succeeds after room reopens");

        // Teacher can still reconnect without being gated by student closeVersion.
        check(roster.Add(Guid.NewGuid(), 1, 10, "teacher-reconnect", 32, expectedCloseVersion: null).Accepted,
            "classroom close: teacher connection is not blocked by close version");

        // Concurrent stress test mirroring ClassroomApi.Run (GetCloseVersion -> DB check -> Add)
        // racing against DisconnectStudents (DB is_opened=false -> CloseSession).
        bool anyStudentMissed = false;
        for (int round = 0; round < 40 && !anyStudentMissed; round++)
        {
            var raceRoster = new ClassroomRoster<PeerState>();
            raceRoster.Add(Guid.NewGuid(), 1, 77, new PeerState(), 128);
            bool dbOpened = true;
            var accepted = new System.Collections.Concurrent.ConcurrentBag<PeerState>();

            var joinTask = Task.Run(() => Parallel.For(2, 42, studentId =>
            {
                long versionBeforeDb = raceRoster.GetCloseVersion(77);
                if (!Volatile.Read(ref dbOpened)) return;
                if ((studentId & 1) == 0) Thread.Yield();
                var peer = new PeerState();
                var res = raceRoster.Add(Guid.NewGuid(), studentId, 77, peer, 128, expectedCloseVersion: versionBeforeDb);
                if (res.Accepted) accepted.Add(peer);
            }));

            var closeTask = Task.Run(() =>
            {
                Thread.Yield();
                Volatile.Write(ref dbOpened, false);
                foreach (var peer in raceRoster.CloseSession(77, exceptUser: u => u == 1))
                    peer.Closed = true;
            });

            Task.WaitAll(joinTask, closeTask);
            // Every student still registered after the close, and every accepted join, must have been told to close.
            if (raceRoster.InSession(77, exceptUser: u => u == 1).Any(p => !p.Closed) || accepted.Any(p => !p.Closed))
                anyStudentMissed = true;
        }
        check(!anyStudentMissed, "classroom close: concurrent joins and close never leave an unclosed student");
    }

    sealed class PeerState
    {
        public volatile bool Closed;
    }

    sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    static void SignalRules(Action<bool, string> check)
    {
        check(ClassroomSignalRules.IsTeacherOnly("teacher-kick") && ClassroomSignalRules.IsTeacherOnly("teacher-mute"), "classroom: teacher controls are teacher-only");
        check(ClassroomSignalRules.IsTeacherOnly("room-full"), "classroom: students cannot send room-full to eject others");
        check(ClassroomSignalRules.IsTeacherOnly("CLOSE_ROOM"), "classroom: close signals are teacher-only");
        check(ClassroomSignalRules.IsTeacherOnly("screen-share-state"), "classroom: screen-share-state is teacher-only");
        check(!ClassroomSignalRules.IsTeacherOnly("offer") && !ClassroomSignalRules.IsTeacherOnly("participant-join"), "classroom: media negotiation open to students");
    }

    static void IceServers(Action<bool, string> check)
    {
        var start = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var defaults = IceServerConfig.Build(null, null, null, 0, 15, 42, start);
        check(defaults.Servers.Count == 1 && defaults.Servers[0].Urls == IceServerConfig.DefaultStun && defaults.TurnExpiresAt is null,
            "ice: default STUN when nothing configured");
        check(IceServerConfig.Build("http://evil", "https://evil", "secret", 900, 15, 42, start).Servers.Count == 0,
            "ice: non STUN/TURN URLs ignored");
        var noSecret = IceServerConfig.Build("stun:a:3478", "turn:t:3478", null, 900, 15, 42, start);
        check(noSecret.Servers.All(s => !s.Urls.StartsWith("turn")) && noSecret.TurnExpiresAt is null,
            "ice: TURN is never handed out without a secret (no fixed credential)");
        check(IceServerConfig.Build("stun:a:3478", "turn:t:3478", "secret", 900, 0, 42, start).Servers.All(s => !s.Urls.StartsWith("turn")),
            "ice: TURN credential is never issued without a user and session");

        // Time-limited coturn HMAC-SHA1 credentials and TTL clamping.
        check(IceServerConfig.ParseTurnTtlSeconds(null) == IceServerConfig.DefaultTurnTtlSeconds
            && IceServerConfig.ParseTurnTtlSeconds("0") == IceServerConfig.DefaultTurnTtlSeconds
            && IceServerConfig.ParseTurnTtlSeconds("abc") == IceServerConfig.DefaultTurnTtlSeconds,
            "ice: invalid or missing TURN TTL falls back to default");
        check(IceServerConfig.DefaultTurnTtlSeconds >= 2 * 60 * 60,
            "ice: default TURN TTL outlives a 2-hour class because the page fetches ICE servers once");
        check(IceServerConfig.ParseTurnTtlSeconds("10") == IceServerConfig.MinTurnTtlSeconds, "ice: TURN TTL below minimum is clamped");
        check(IceServerConfig.ParseTurnTtlSeconds("999999") == IceServerConfig.MaxTurnTtlSeconds, "ice: TURN TTL above maximum is clamped");

        var built = IceServerConfig.Build("stun:a:3478", "turn:t:3478?transport=udp,turns:t:5349", "shared-coturn-secret", 900, 15, 42, start);
        var turnEntries = built.Servers.Where(s => s.Urls.StartsWith("turn", StringComparison.OrdinalIgnoreCase)).ToList();
        var expectedExpiry = start.AddSeconds(900);
        string expectedUsername = $"{expectedExpiry.ToUnixTimeSeconds()}:u15-s42";
        string expectedCredential = Convert.ToBase64String(System.Security.Cryptography.HMACSHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes("shared-coturn-secret"), System.Text.Encoding.UTF8.GetBytes(expectedUsername)));
        check(built.TurnExpiresAt == expectedExpiry && turnEntries.Count == 2,
            "ice: time-limited TURN emits expiry for configured TURN URLs");
        check(turnEntries.All(t => t.Username == expectedUsername && t.Credential == expectedCredential),
            "ice: TURN uses coturn timestamp username and HMAC-SHA1(secret, username) credential");
        check(IceServerConfig.TryGetCredentialExpiry(expectedUsername, out var parsedExpiry) && parsedExpiry == expectedExpiry,
            "ice: TURN username encodes the Unix expiry timestamp");
        var otherSession = IceServerConfig.Build("", "turn:t:3478", "shared-coturn-secret", 900, 15, 43, start);
        check(otherSession.Servers.Single(s => s.Urls.StartsWith("turn")).Credential != expectedCredential,
            "ice: credentials are bound to the session they were issued for");

        // Session-level authorization gate before issuing ICE/TURN credentials.
        var clock = new FixedClock(start);
        int buildCalls = 0;
        IceServerConfig.BuiltIceServers BuildTimed(int u, int s, DateTimeOffset now)
        {
            buildCalls++;
            return IceServerConfig.Build("stun:a:3478", "turn:t:3478", "shared-coturn-secret", 3600, u, s, now);
        }

        var invalidSession = IceServerConfig.IssueForSessionAsync(
            15, 0, (_, _, _) => Task.FromResult<string?>("student"), BuildTimed, clock).GetAwaiter().GetResult();
        check(!invalidSession.Allowed && invalidSession.Servers.Count == 0 && buildCalls == 0,
            "ice auth: invalid session id is denied before generating TURN credentials");

        var forbidden = IceServerConfig.IssueForSessionAsync(
            99, 42, (_, _, _) => Task.FromResult<string?>(null), BuildTimed, clock).GetAwaiter().GetResult();
        check(!forbidden.Allowed && forbidden.Servers.Count == 0 && forbidden.TurnExpiresAt is null && buildCalls == 0,
            "ice auth: user outside the class or student of a closed class receives no TURN credentials");

        var allowedStudent = IceServerConfig.IssueForSessionAsync(
            15, 42, (u, s, _) => Task.FromResult<string?>(u == 15 && s == 42 ? "student" : null), BuildTimed, clock).GetAwaiter().GetResult();
        check(allowedStudent.Allowed && allowedStudent.TurnExpiresAt == start.AddSeconds(3600)
            && allowedStudent.Servers.Any(s => s.Username == $"{start.AddSeconds(3600).ToUnixTimeSeconds()}:u15-s42")
            && buildCalls == 1,
            "ice auth: authorized participant receives session-bound time-limited TURN credentials");

        var staticTurn = IceServerConfig.Build("stun:a:3478", "turn:t:80,turns:t:443?transport=tcp", null, 0, 15, 42, start, "relay-user", "relay-pass");
        var staticEntries = staticTurn.Servers.Where(s => s.Urls.StartsWith("turn", StringComparison.OrdinalIgnoreCase)).ToList();
        check(staticEntries.Count == 2 && staticEntries.All(t => t.Username == "relay-user" && t.Credential == "relay-pass") && staticTurn.TurnExpiresAt is null,
            "ice: managed TURN provider static credentials are used when WEBRTC_TURN_SECRET is absent");
        check(IceServerConfig.Build("stun:a:3478", "turn:t:80", null, 0, 0, 42, start, "relay-user", "relay-pass").Servers.All(s => !s.Urls.StartsWith("turn")),
            "ice: static TURN credentials are never issued without a valid user and session");
        var secretWins = IceServerConfig.Build("stun:a:3478", "turn:t:3478", "shared-coturn-secret", 900, 15, 42, start, "static-u", "static-p");
        check(secretWins.TurnExpiresAt != null && secretWins.Servers.Single(s => s.Urls.StartsWith("turn")).Username != "static-u",
            "ice: WEBRTC_TURN_SECRET takes precedence over static credentials when both are provided");
        var partialStatic = IceServerConfig.Build("stun:a:3478", "turn:t:80", null, 0, 15, 42, start, "only-user", null);
        check(partialStatic.Servers.All(s => !s.Urls.StartsWith("turn")),
            "ice: partial static TURN credentials emit no TURN servers");
    }

}
