using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>A YouTube video sent from the computer to the phone. The Now Playing widget plays it in place (embedded player).</summary>
/// <param name="Mirror">The computer keeps playing (and its sound): the phone shows the picture muted and follows it.</param>
public sealed record CastItem(string Id, string VideoId, int Start, long At, bool Mirror = false);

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

    /// <summary>
    /// "Play on phone" for the video the computer plays: browsers give MPRIS a title, a channel and a length but no
    /// link, so the video is looked up on YouTube (yt-dlp search) by title and channel, checked against the length,
    /// paused on the computer and cast from the same second. Returns the cast, or an error for the phone to show.
    /// </summary>
    public static async Task<(CastItem? Item, string? Error)> FromPcAsync(MediaSnapshot? m, CancellationToken ct)
    {
        if (m is null || string.IsNullOrWhiteSpace(m.Title)) return (null, "Nothing is playing on the computer");
        if (YtDlp() is not { } ytdlp) return (null, "yt-dlp is not installed");
        var query = m.Title.Contains(m.Artist, StringComparison.OrdinalIgnoreCase) ? m.Title : $"{m.Title} {m.Artist}";
        var psi = new System.Diagnostics.ProcessStartInfo(ytdlp)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in new[] { "--flat-playlist", "--no-warnings", "--print", "%(id)s\t%(duration)s\t%(channel)s\t%(title)s", "ytsearch5:" + query })
            psi.ArgumentList.Add(a);
        string output;
        using (var p = System.Diagnostics.Process.Start(psi)!)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                var read = p.StandardOutput.ReadToEndAsync(timeout.Token);
                _ = p.StandardError.ReadToEndAsync(timeout.Token);
                await p.WaitForExitAsync(timeout.Token);
                output = await read;
            }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (null, "YouTube search took too long"); }
        }
        var durSec = m.DurMs / 1000.0;
        string? best = null; var bestScore = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\t');
            if (f.Length < 4 || !BareId().IsMatch(f[0])) continue;
            var score = 0;
            if (string.Equals(f[3].Trim(), m.Title.Trim(), StringComparison.OrdinalIgnoreCase)) score += 4;
            if (m.Artist.Length > 0 && string.Equals(f[2].Trim(), m.Artist.Trim(), StringComparison.OrdinalIgnoreCase)) score += 2;
            if (durSec > 0 && double.TryParse(f[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
                score += Math.Abs(d - durSec) <= 3 ? 4 : Math.Abs(d - durSec) > 15 ? -4 : 0;
            if (score > bestScore) { bestScore = score; best = f[0]; }
        }
        // the title alone is not enough (re-uploads); with a known length it must match it as well
        if (best is null || bestScore < (durSec > 0 ? 6 : 4)) return (null, "This video was not found on YouTube");
        var start = (int)(m.PosMs / 1000);
        var item = Play(best);
        if (item is null) return (null, "This video was not found on YouTube");
        item = item with { Start = start, Mirror = true };
        Volatile.Write(ref _current, item);
        StateSignal.Poke();
        return (item, null);
    }

    private static string? YtDlp()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin")))
        {
            if (dir.Length == 0) continue;
            var f = Path.Combine(dir, OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
            if (File.Exists(f)) return f;
        }
        return null;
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
