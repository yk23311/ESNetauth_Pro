namespace ESNetauthPro.Gui.Models;

public sealed record LogEntry(string Time, string Level, string Message, string Raw)
{
    public bool Warning => Level is "WARN" or "FATAL" or "ERROR";
    public bool Info => Level is "INFO";

    public bool Matches(string query, int filter)
        => (filter == 0 || filter == 1 && Info || filter == 2 && Warning) &&
           (Raw.Contains(query, StringComparison.OrdinalIgnoreCase) || Time.Contains(query, StringComparison.Ordinal));

    public static LogEntry Parse(string raw)
    {
        // The native logger writes Unix seconds, a bracketed level, then a message.
        var start = raw.IndexOf(" [", StringComparison.Ordinal);
        var end = start > 0 ? raw.IndexOf(']', start + 2) : -1;
        if (start < 1 || end < 0 || !long.TryParse(raw.AsSpan(0, start), out var epoch) ||
            epoch is < 0 or > 253402300799L)
            return new("—", "—", raw, raw);
        return new(DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime().ToString("HH:mm:ss"),
            raw[(start + 2)..end], raw[(end + 1)..].TrimStart(), raw);
    }

    public static LogEntry[] ParseAll(string content)
    {
        var entries = new List<LogEntry>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line) entries.Add(Parse(line));
        entries.Reverse();
        return entries.ToArray();
    }
}
