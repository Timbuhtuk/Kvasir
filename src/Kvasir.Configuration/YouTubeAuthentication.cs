namespace Kvasir.Configuration;

public enum YouTubeAuthMode { Anonymous, Firefox, CookiesFile, Chrome, Edge }

public sealed record YouTubeAuthentication(YouTubeAuthMode Mode = YouTubeAuthMode.Anonymous, string? CookiesFile = null);

public static class YouTubeCookieFile
{
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const string Header = "# Netscape HTTP Cookie File";
    private const string HttpOnly = "#HttpOnly_";

    public static string ReadYouTubeCookies(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxFileBytes) throw InvalidFile();
        using var reader = new StreamReader(stream);
        if (reader.ReadLine() is not (Header or "# HTTP Cookie File")) throw InvalidFile();

        var cookies = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            bool httpOnly = line.StartsWith(HttpOnly, StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') && !httpOnly) continue;

            var fields = (httpOnly ? line[HttpOnly.Length..] : line).Split('\t');
            string host = fields[0].TrimStart('.');
            if (!host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                !host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)) continue;
            if (fields.Length != 7 || fields[1] is not ("TRUE" or "FALSE") ||
                !fields[2].StartsWith('/') || fields[3] is not ("TRUE" or "FALSE") ||
                !long.TryParse(fields[4], out _) || fields[5].Length == 0) throw InvalidFile();
            cookies.Add(line);
        }
        if (cookies.Count == 0) throw InvalidFile();

        return Header + Environment.NewLine + string.Join(Environment.NewLine, cookies) + Environment.NewLine;
    }

    private static InvalidDataException InvalidFile() =>
        new("Выберите файл cookies в формате Netscape с данными YouTube.");
}
