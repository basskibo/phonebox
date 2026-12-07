using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>A YouTube video sent from the computer to the phone. The Now Playing widget plays it in place (embedded player).</summary>
public sealed record CastItem(string Id, string VideoId, int Start, long At);

/// <summary>
/// Play a YouTube video on the phone: POST /api/cast?url=… (local only) sets it, it travels to the phone in the state
/// frame ("cast"), and the Now Playing widget shows YouTube's embedded player inside its own tile. POST
/// /api/media/cast/stop (the widget's ×, or the computer) takes it off. Kept in memory only.
/// </summary>
public static partial class CastStore
{
    private static CastItem? _current;

    public static CastItem? Current => Volatile.Read(ref _current);

    public static CastItem? Play(string url)
    {
        if (Parse(url) is not { } p) return null;
        var item = new CastItem(Guid.NewGuid().ToString("N")[..12], p.VideoId, p.Start, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Volatile.Write(ref _current, item);
        StateSignal.Poke();
        return item;
    }

    public static void Stop()
    {
        if (Interlocked.Exchange(ref _current, null) is not null) StateSignal.Poke();
    }

    /// <summary>The video id and start second of a YouTube link (watch, youtu.be, shorts, embed, live, music) or a bare id.</summary>
    internal static (string VideoId, int Start)? Parse(string? url)
    {
        url = (url ?? "").Trim();
        if (url.Length is 0 or > 2000) return null;
        if (BareId().IsMatch(url)) return (url, 0);
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        if (host.StartsWith("m.")) host = host[2..];
        var query = System.Web.HttpUtility.ParseQueryString(u.Query);
        string? id = null;
        if (host == "youtu.be") id = u.AbsolutePath.Trim('/').Split('/')[0];
        else if (host is "youtube.com" or "music.youtube.com" or "youtube-nocookie.com")
        {
            var parts = u.AbsolutePath.Trim('/').Split('/');
            id = parts[0] switch
            {
                "watch" => query["v"],
                "shorts" or "embed" or "live" or "v" when parts.Length > 1 => parts[1],
                _ => null,
            };
        }
        if (id is null || !BareId().IsMatch(id)) return null;
        return (id, ParseTime(query["t"] ?? query["start"]));
    }

    /// <summary>"90", "90s", "1m30s", "1h2m3s" → seconds.</summary>
    internal static int ParseTime(string? t)
    {
        if (string.IsNullOrEmpty(t)) return 0;
        if (int.TryParse(t, out var s)) return Math.Max(0, s);
        var m = TimeParts().Match(t);
        if (!m.Success) return 0;
        int Part(int g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value) : 0;
        return Part(1) * 3600 + Part(2) * 60 + Part(3);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex BareId();

    [GeneratedRegex("^(?:(\\d+)h)?(?:(\\d+)m)?(?:(\\d+)s)?$")]
    private static partial Regex TimeParts();
}
