using System.Security.Cryptography;
using System.Text;

/// <summary>
/// WebRTC ICE servers handed to authorized classroom participants, read from the server environment
/// so a TURN server can be added for cross-network classes without changing every client's config.
///   WEBRTC_STUN_URLS        comma separated, default stun:stun.l.google.com:19302
///   WEBRTC_TURN_URLS        comma separated turn:/turns: URLs (optional)
///   WEBRTC_TURN_SECRET      coturn "use-auth-secret" shared secret; TURN is only handed out with
///                           time-limited HMAC-SHA1 credentials derived from it (no fixed password)
///   WEBRTC_TURN_TTL_SECONDS credential lifetime, default 14400 (4 h), clamped 600..86400
/// The classroom page fetches this list once when it opens and does not refresh it, so the
/// lifetime has to cover a whole class (signaling sockets live up to 2 h before reconnecting).
/// </summary>
internal static class IceServerConfig
{
    public const string DefaultStun = "stun:stun.l.google.com:19302";
    public const int DefaultTurnTtlSeconds = 4 * 60 * 60;
    public const int MinTurnTtlSeconds = 10 * 60;
    public const int MaxTurnTtlSeconds = 24 * 60 * 60;

    public sealed record IceServer(string Urls, string? Username = null, string? Credential = null);
    public sealed record BuiltIceServers(IReadOnlyList<IceServer> Servers, DateTimeOffset? TurnExpiresAt);
    public sealed record IceServerIssueResult(bool Allowed, IReadOnlyList<IceServer> Servers, DateTimeOffset? TurnExpiresAt);

    public static BuiltIceServers FromEnvironment(int userId, int sessionId, DateTimeOffset now) => Build(
        Environment.GetEnvironmentVariable("WEBRTC_STUN_URLS"),
        Environment.GetEnvironmentVariable("WEBRTC_TURN_URLS"),
        Environment.GetEnvironmentVariable("WEBRTC_TURN_SECRET"),
        ParseTurnTtlSeconds(Environment.GetEnvironmentVariable("WEBRTC_TURN_TTL_SECONDS")),
        userId,
        sessionId,
        now,
        Environment.GetEnvironmentVariable("WEBRTC_TURN_USERNAME"),
        Environment.GetEnvironmentVariable("WEBRTC_TURN_CREDENTIAL"));

    public static int ParseTurnTtlSeconds(string? raw)
    {
        if (!int.TryParse(raw, out int parsed) || parsed <= 0)
            return DefaultTurnTtlSeconds;
        return Math.Clamp(parsed, MinTurnTtlSeconds, MaxTurnTtlSeconds);
    }

    public static BuiltIceServers Build(
        string? stunUrls,
        string? turnUrls,
        string? turnSecret,
        int ttlSeconds,
        int userId,
        int sessionId,
        DateTimeOffset now,
        string? staticTurnUsername = null,
        string? staticTurnCredential = null)
    {
        var servers = new List<IceServer>();
        foreach (var url in Split(string.IsNullOrWhiteSpace(stunUrls) ? DefaultStun : stunUrls))
            if (url.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase))
                servers.Add(new(url));

        var validTurnUrls = Split(turnUrls)
            .Where(url => url.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("turns:", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (validTurnUrls.Count == 0 || userId <= 0 || sessionId <= 0)
            return new(servers, null);

        // Prefer time-limited coturn HMAC-SHA1 credentials when WEBRTC_TURN_SECRET is configured.
        if (!string.IsNullOrWhiteSpace(turnSecret))
        {
            int effectiveTtl = Math.Clamp(ttlSeconds <= 0 ? DefaultTurnTtlSeconds : ttlSeconds, MinTurnTtlSeconds, MaxTurnTtlSeconds);
            DateTimeOffset expiresAt = now.AddSeconds(effectiveTtl);
            // coturn REST API format "<unix expiry>:<user tag>"; coturn rejects the credential once the time has passed.
            string username = $"{expiresAt.ToUnixTimeSeconds()}:u{userId}-s{sessionId}";
            string credential = ComputeTurnCredential(turnSecret.Trim(), username);
            foreach (var url in validTurnUrls)
                servers.Add(new(url, username, credential));
            return new(servers, expiresAt);
        }

        // Optional fallback for managed TURN providers (e.g. Metered/Cloudflare) that issue static credentials.
        if (!string.IsNullOrWhiteSpace(staticTurnUsername) && !string.IsNullOrWhiteSpace(staticTurnCredential))
        {
            string username = staticTurnUsername.Trim();
            string credential = staticTurnCredential.Trim();
            foreach (var url in validTurnUrls)
                servers.Add(new(url, username, credential));
            return new(servers, null);
        }

        return new(servers, null);
    }

    /// <summary>
    /// Enforces session-level authorization before issuing ICE/TURN configuration. Users outside
    /// the session or students asking while the session is closed receive nothing.
    /// </summary>
    public static async Task<IceServerIssueResult> IssueForSessionAsync(
        int userId,
        int sessionId,
        Func<int, int, CancellationToken, Task<string?>> resolveRole,
        Func<int, int, DateTimeOffset, BuiltIceServers> buildServers,
        TimeProvider? clock = null,
        CancellationToken ct = default)
    {
        if (userId <= 0 || sessionId <= 0)
            return new(false, Array.Empty<IceServer>(), null);

        string? role = await resolveRole(userId, sessionId, ct);
        if (string.IsNullOrWhiteSpace(role))
            return new(false, Array.Empty<IceServer>(), null);

        var built = buildServers(userId, sessionId, (clock ?? TimeProvider.System).GetUtcNow());
        return new(true, built.Servers, built.TurnExpiresAt);
    }

    public static string ComputeTurnCredential(string secret, string username) =>
        Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(username)));

    public static bool TryGetCredentialExpiry(string? username, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        if (string.IsNullOrWhiteSpace(username)) return false;
        int colon = username.IndexOf(':');
        if (colon <= 0) return false;
        if (!long.TryParse(username.AsSpan(0, colon), out long unixSeconds) || unixSeconds <= 0) return false;
        expiresAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        return true;
    }

    private static IEnumerable<string> Split(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
