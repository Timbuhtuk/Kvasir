using System.Diagnostics;
using System.Globalization;

namespace Kvasir.Media;

public static class LocalAudioImport
{
    public static async Task<double> ConvertAsync(string source, string destination, CancellationToken token)
    {
        var start = new ProcessStartInfo(MediaTools.RuntimeFile("ffmpeg.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[]
        {
            "-nostdin", "-loglevel", "error", "-xerror", "-n", "-progress", "pipe:1", "-nostats",
            "-protocol_whitelist", "file,pipe", "-format_whitelist", "mp3,wav,flac,mov,ogg,aac,asf,aiff,matroska,ape,wv,alac,ac3",
            "-i", source, "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
            "-c:a", "flac", "-sample_fmt", "s16", "-ar", "48000", "-ac", "2", "-f", "flac", destination
        })
            start.ArgumentList.Add(argument);

        using Process process = Process.Start(start) ?? throw new IOException("FFmpeg не запустился.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        Task<string> errors = process.StandardError.ReadToEndAsync();
        long microseconds = 0;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long elapsed))
                    microseconds = elapsed;
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new MediaSourceException("FFmpeg не завершил обработку аудио за пять минут.", "conversion-timeout");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await errors;
        }

        if (process.ExitCode != 0 || microseconds <= 0)
            throw new MediaSourceException("Файл повреждён или не содержит поддерживаемого аудио.", "track-file");
        return microseconds / 1_000_000d;
    }
}
