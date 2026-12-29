using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watcher;

internal sealed record ActivityInterval(DateTime StartUtc, DateTime EndUtc, string Process,
    string? Title = null, string? Site = null, string? Page = null);

// Только суммарное время за пакет сеанса, без привязки к приложению.
internal sealed record InputWindow(long RecentMs, long IdleMs, long UnknownMs);

public static class ActivityPage
{
    // Значения вне словаря не копируем даже в локальную очередь.
    private static readonly HashSet<string> Sections = new((
        "crm orders clients customers deals leads contacts reports analytics dashboard " +
        "catalog products product store shop cart checkout account settings profile " +
        "tasks task projects boards tickets browse issues pulls commits repository repos " +
        "documents document docs spreadsheets presentation forms files drive downloads " +
        "news articles blog posts search results help support wiki courses lessons " +
        "video videos watch shorts live stream audio music images photos maps " +
        "mail inbox chat messages forum groups feed calendar meetings edit view " +
        "code learn social meeting map image").Split(' '), StringComparer.Ordinal);

    // Форматы старых очередей 1.1.0 до появления раскрываемых путей.
    private static readonly HashSet<string> LegacyCategories = new(
        "video document search mail chat news shop code tasks files learn meeting social audio image map help home other".Split(' '),
        StringComparer.Ordinal);

    public static string? Classify(string? address, string? site, string? mode)
    {
        if (mode != "path" || string.IsNullOrWhiteSpace(address) || site is null ||
            address.Length > 2048 || address.Any(char.IsControl)) return null;
        string clean = address.Trim().Split(['?', '#'], 2)[0];
        if (clean.Contains('\\') || clean.Contains('@')) return null;
        int offset = clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 :
            clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        var parts = clean[offset..].TrimEnd('/').Split('/');
        string host = parts[0].ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        // Порт не относится к домену. Браузер может опустить стандартный порт.
        string expectedSite = host;
        int colon = host.LastIndexOf(':');
        if (colon > 0)
        {
            var port = host[(colon + 1)..];
            if (port.Length is < 1 or > 5 || !port.All(char.IsAsciiDigit) ||
                !ushort.TryParse(port, out ushort number)) return null;
            host = host[..colon];
            if (number == (offset == 8 ? 443 : 80)) expectedSite = host;
        }
        if (site != expectedSite || Uri.CheckHostName(host) != UriHostNameType.Dns) return null;
        var path = parts.AsSpan(1);
        for (int i = 0; i < path.Length; i++)
        {
            string segment = Uri.UnescapeDataString(path[i]);
            if (segment is "" or "." or ".." || segment.Any(char.IsControl) ||
                segment.IndexOfAny(['%', '/', '\\', '@', '?', '#']) >= 0) return null;
            path[i] = segment;
        }
        if (path is ["document", "d", _, "edit"]) return "/document/d/{id}/edit";
        if (path.Length > 0 && IsLocale(path[0])) path = path[1..];
        if (path.IsEmpty) return "/";
        var result = new List<string>(4);
        foreach (var segment in path)
        {
            if (result.Count == 3) { result.Add("{...}"); break; }
            string section = segment.ToLowerInvariant();
            if (!Sections.Contains(section))
            {
                result.Add("{id}");
                if (path.Length > result.Count) result.Add("{...}");
                break;
            }
            result.Add(section);
        }
        return "/" + string.Join('/', result);
    }

    private static bool IsLocale(string s) => s is "ru" or "en" or "de" or "es" or "fr" or "zh" or "pt" or "it" or "ja" ||
        s.Length == 5 && s[2] == '-' && char.IsAsciiLetter(s[0]) && char.IsAsciiLetter(s[1]) &&
        char.IsAsciiLetter(s[3]) && char.IsAsciiLetter(s[4]);

    internal static bool Allowed(string? site, string? page, string? mode)
    {
        if (page is null) return true;
        if (site is null) return false;
        if (mode == "category") return LegacyCategories.Contains(page);
        if (mode != "path" || page.Length is 0 or > 80 || page[0] != '/') return false;
        if (page is "/" or "/document/d/{id}/edit") return true;
        string[] parts = page[1..].Split('/');
        if (parts.Length > 4) return false;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "{...}") return i == parts.Length - 1 && i == 3;
            if (i == 3) return false;
            if (parts[i] == "{id}") return i == parts.Length - 1 ||
                i == parts.Length - 2 && parts[^1] == "{...}";
            if (!Sections.Contains(parts[i])) return false;
        }
        return true;
    }
}

public sealed record InputCounters(
    [property: JsonRequired] int MouseClicks,
    [property: JsonRequired] int KeyPresses,
    [property: JsonRequired] int MouseMoveMs);

internal sealed record ActivityBatch(int Version, Guid BatchId, long PolicyRevision, string SessionId,
    string User, DateTime StartUtc, DateTime EndUtc, ActivityInterval[] Intervals, InputWindow? Input = null,
    InputCounters? Counters = null)
{
    internal const int MaxBytes = 256 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 5,
    };

    internal static ActivityBatch? Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxBytes) return null;
        static bool Unique(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Array => e.EnumerateArray().All(Unique),
            JsonValueKind.Object => e.EnumerateObject().Select(p => p.Name).Distinct().Count() == e.EnumerateObject().Count()
                && e.EnumerateObject().All(p => Unique(p.Value)),
            _ => true,
        };
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 5 });
            return Unique(doc.RootElement) ? doc.RootElement.Deserialize<ActivityBatch>(Json) : null;
        }
        catch (JsonException) { return null; }
    }

    internal bool Valid()
    {
        static bool Field(string? s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max &&
            !s.Any(char.IsControl) && !s.Contains("://", StringComparison.Ordinal);
        if (Version != 1 || BatchId == Guid.Empty || PolicyRevision < 1 ||
            !Field(SessionId, 128) || !Field(User, 256) ||
            StartUtc.Kind != DateTimeKind.Utc || EndUtc.Kind != DateTimeKind.Utc ||
            EndUtc <= StartUtc || EndUtc - StartUtc > TimeSpan.FromMinutes(2) ||
            Intervals is not { Length: > 0 and <= 120 }) return false;
        long observedMs = 0;
        var last = StartUtc;
        foreach (var i in Intervals)
        {
            if (i is null || i.StartUtc.Kind != DateTimeKind.Utc || i.EndUtc.Kind != DateTimeKind.Utc ||
                i.StartUtc < last || i.EndUtc <= i.StartUtc || i.EndUtc > EndUtc ||
                !Field(i.Process, 128) || i.Process.IndexOfAny(['/', '\\', ':']) >= 0 ||
                i.Title is not null && (i.Title.Length > 512 || i.Title.Any(char.IsControl) || i.Title.Contains("://", StringComparison.Ordinal)) ||
                i.Site is not null && (i.Site.Length > 253 || Uri.CheckHostName(i.Site) != UriHostNameType.Dns ||
                    i.Site.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))) return false;
            if (!ActivityPage.Allowed(i.Site, i.Page, "path") && !ActivityPage.Allowed(i.Site, i.Page, "category")) return false;
            observedMs += (i.EndUtc - i.StartUtc).Ticks / TimeSpan.TicksPerMillisecond;
            last = i.EndUtc;
        }
        if (Counters is { } counts && (EndUtc - StartUtc > TimeSpan.FromMinutes(1) ||
            counts.MouseClicks is < 0 or > 60000 || counts.KeyPresses is < 0 or > 60000 ||
            counts.MouseMoveMs < 0 || counts.MouseMoveMs > observedMs)) return false;
        return Input is null || Input is { RecentMs: >= 0 and <= 60000, IdleMs: >= 0 and <= 60000, UnknownMs: >= 0 and <= 60000 } &&
            EndUtc - StartUtc <= TimeSpan.FromMinutes(1) &&
            Input.RecentMs + Input.IdleMs + Input.UnknownMs == observedMs;
    }

    internal ActivityBatch Minimize(string detail) => detail switch
    {
        "full" => this,
        "process" => this with { Intervals = Intervals.Select(i => i with { Title = null, Site = null, Page = null }).ToArray() },
        _ => throw new InvalidDataException("activity disabled"),
    };
}
