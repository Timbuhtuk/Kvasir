using System.Diagnostics;
using System.Text.Json;
using Kvasir.Configuration;

namespace Kvasir.Media;

internal static class YtDlpProcess
{
    public static async Task<string> RunWithYouTubeAuthenticationAsync(string input, string[] arguments, TimeSpan limit,
        CancellationToken cancellationToken = default, Action<string>? onOutput = null, bool preferAnonymous = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool isYouTube = input.StartsWith("ytsearch1:", StringComparison.Ordinal);
        if (Uri.TryCreate(input, UriKind.Absolute, out var address) && YtDlpMetadata.IsYoutube(address) &&
            address.IsDefaultPort && address.UserInfo.Length == 0)
        {
            isYouTube = true;
            if (address.Scheme == "http") input = new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
        }
        if (!isYouTube) return await RunAsync([.. arguments, "--", input], limit, cancellationToken, onOutput);

        YouTubeAuthentication settings;
        try
        {
            var store = new BotConfiguration();
            settings = File.Exists(store.FilePath) ? store.ReadYouTubeAuthentication() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new MediaSourceException("Не удалось прочитать настройки входа в YouTube.", "youtube-auth");
        }

        string? browser = BrowserCookieSource(settings.Mode);
        async Task<string> RequestAsync(bool useAuthentication)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!useAuthentication)
                return await RunAsync([.. arguments, "--", input], limit, cancellationToken, onOutput, isYouTube: true);

            string? temporary = null;
            try
            {
                string[] authentication;
                if (browser != null)
                    authentication = ["--cookies-from-browser", browser];
                else
                {
                    try
                    {
                        if (settings.CookiesFile is not { Length: > 0 } file || !Path.IsPathFullyQualified(file))
                            throw new InvalidDataException();
                        string cookies = YouTubeCookieFile.ReadYouTubeCookies(file);
                        // yt-dlp writes back to its cookie jar, so each request gets its own copy.
                        temporary = Path.GetTempFileName();
                        File.WriteAllText(temporary, cookies);
                        authentication = ["--cookies", temporary];
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                    {
                        throw new MediaSourceException("Не удалось прочитать файл cookies YouTube.", "youtube-auth");
                    }
                }
                return await RunAsync([.. arguments, .. authentication, "--use-extractors", "(?i)youtube.*", "--", input],
                    limit, cancellationToken, onOutput, isYouTube: true, authenticated: true);
            }
            finally
            {
                if (temporary != null) File.Delete(temporary);
            }
        }

        if (settings.Mode == YouTubeAuthMode.Anonymous) return await RequestAsync(false);
        if (preferAnonymous) return await RunAudioRequestAsync(RequestAsync);
        return browser == null ? await RequestAsync(true) : await RetryBrowserRequestAsync(RequestAsync);
    }

    internal static async Task<string> RunAudioRequestAsync(Func<bool, Task<string>> request)
    {
        // A signed-in session can return fewer audio formats than a public request.
        try { return await request(false); }
        catch (MediaSourceException anonymousError) when (anonymousError.Code is
            "youtube-auth" or "youtube-format" or "youtube-forbidden" or "source" or "source-timeout")
        {
            try { return await request(true); }
            catch (MediaSourceException signedInError) when (signedInError.Code is "source" or "source-timeout" ||
                signedInError.Code == "youtube-format" && anonymousError.Code == "youtube-forbidden" ||
                (signedInError.Code is "youtube-auth" or "youtube-browser-auth") && anonymousError.Code != "youtube-auth")
            {
                // Keep the anonymous diagnostic when sign-in failed without explaining the source error.
            }
            throw;
        }
    }

    internal static async Task<string> RetryBrowserRequestAsync(Func<bool, Task<string>> request)
    {
        try { return await request(true); }
        catch (MediaSourceException browserError) when (browserError.Code == "youtube-browser-auth")
        {
            // Browser cookie access can fail before yt-dlp contacts YouTube at all.
            try { return await request(false); }
            catch (MediaSourceException anonymousError) when (anonymousError.Code == "youtube-auth") { }
            throw;
        }
    }

    public static async Task<string> RunAsync(IEnumerable<string> arguments, TimeSpan limit, CancellationToken cancellationToken = default,
        Action<string>? onOutput = null, bool isYouTube = false, bool authenticated = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string executable = MediaTools.RuntimeFile("yt-dlp.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Не найден yt-dlp.exe.", executable);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.Environment.Remove("KVASIR_CONTROL_STDIN");
        info.Environment.Remove("KVASIR_CONTROL_PIPE");
        info.Environment.Remove("KVASIR_CONTROL_SESSION");
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close();
        Task<string> output = onOutput == null ? process.StandardOutput.ReadToEndAsync() : ReadProgressAsync(process.StandardOutput, onOutput);
        Task<string> errors = onOutput == null ? process.StandardError.ReadToEndAsync() : ReadProgressAsync(process.StandardError, onOutput, keepErrors: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, errors);
            cancellationToken.ThrowIfCancellationRequested();
            string diagnostic = errors.Result.Trim();
            if (diagnostic.Length > 1200) diagnostic = diagnostic[^1200..];
            throw new MediaSourceException(authenticated ? "Источник не ответил за отведённое время." :
                "Источник не ответил за отведённое время. " + diagnostic, "source-timeout");
        }
        await Task.WhenAll(output, errors);
        if (process.ExitCode != 0)
        {
            string detail = string.Join(" | ", errors.Result.Split('\n').Where(s => s.Contains("ERROR", StringComparison.OrdinalIgnoreCase)).Take(3));
            if (string.IsNullOrWhiteSpace(detail)) detail = errors.Result.Trim()[..Math.Min(errors.Result.Trim().Length, 1200)];
            throw DescribeFailure(authenticated ? errors.Result : detail, isYouTube, authenticated);
        }
        return output.Result;
    }

    internal static string? BrowserCookieSource(YouTubeAuthMode mode) => mode switch
    {
        YouTubeAuthMode.Chrome => "chrome",
        YouTubeAuthMode.Edge => "edge",
        YouTubeAuthMode.Firefox => "firefox::none",
        _ => null,
    };

    internal static MediaSourceException DescribeFailure(string detail, bool isYouTube, bool authenticated)
    {
        bool Has(string value) => detail.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (isYouTube && (Has("HTTP Error 429") || Has("HTTP 429") || Has("429: Too Many Requests")))
            return new("YouTube временно ограничил запросы (HTTP 429).", "youtube-rate-limited");
        if (isYouTube && authenticated && (Has("Failed to decrypt with DPAPI") || Has("app-bound encryption") ||
            Has("Could not copy") && Has("cookie database") || Has("Could not find") && Has("cookies database")))
            return new("Не удалось прочитать cookies браузера для YouTube.", "youtube-browser-auth");

        if (isYouTube && (Has("sign in") || Has("confirm you're not a bot") || Has("login required") || Has("age-restricted") || Has("private video") ||
            Has("cookies") && (Has("firefox") || Has("expired") || Has("no longer valid"))))
            return new("Для этого запроса проверьте настройки входа в YouTube.", "youtube-auth");
        if (isYouTube && (Has("Requested format is not available") || Has("No video formats found")))
            return new("YouTube не предоставил доступный аудиоформат.", "youtube-format");
        if (isYouTube && Has("HTTP Error 403"))
            return new("YouTube отклонил запрос аудиопотока (HTTP 403).", "youtube-forbidden");

        string code = Has("sign in") || Has("confirm you're not a bot") ? "source-restricted" : "source";
        return new(authenticated ? "YouTube не смог обработать запрос." : "Не удалось получить источник через yt-dlp. " + detail, code);
    }

    private static async Task<string> ReadProgressAsync(StreamReader reader, Action<string> report, bool keepErrors = false)
    {
        var diagnostics = new Queue<string>();
        while (await reader.ReadLineAsync() is string line)
        {
            if (line.StartsWith("kvasir ", StringComparison.Ordinal)) report(line);
            else if (keepErrors)
            {
                diagnostics.Enqueue(line);
                if (diagnostics.Count > 12) diagnostics.Dequeue();
            }
        }
        return string.Join(Environment.NewLine, diagnostics);
    }
}
