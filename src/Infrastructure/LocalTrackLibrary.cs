using System.Security.Cryptography;
using Entities.Models;
using Kvasir.Configuration;
using Kvasir.Media;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Infrastructure;

public sealed class LocalTrackLibrary(IServiceScopeFactory scopes, string root)
{
    private readonly SemaphoreSlim _import = new(1, 1);

    public LocalTrackLibrary(IServiceScopeFactory scopes)
        : this(scopes, Path.Combine(ApplicationPaths.DataDirectory, "local-tracks"))
    {
    }

    public string? GetPath(string source)
    {
        if (source.Length != 64 || !source.All(Uri.IsHexDigit)) return null;
        string path = Path.Combine(root, source + ".audio");
        return new FileInfo(path) is { Exists: true, Length: > 0 } file &&
            (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0 ? path : null;
    }

    public async Task<Song> ImportAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new MediaSourceException("Аудиофайл недоступен.", "track-file");

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        string source = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
        await _import.WaitAsync(token);
        string temporary = Path.Combine(root, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Папка локальных треков не должна быть ссылкой.");
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            Song? existing = await db.Songs.SingleOrDefaultAsync(song => song.LocalSource == source, token);
            if (existing != null && GetPath(source) != null)
                return existing;

            double duration = await LocalAudioImport.ConvertAsync(path, temporary, token);
            string name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(path);
            Song song = existing ?? new Song { Name = name[..Math.Min(name.Length, 128)], LocalSource = source };
            song.Duration = duration;
            song.IsDownloaded = true;
            if (existing == null) db.Songs.Add(song);

            File.Move(temporary, Path.Combine(root, source + ".audio"), overwrite: true);
            await db.SaveChangesAsync(token);
            return song;
        }
        finally
        {
            try { File.Delete(temporary); }
            finally { _import.Release(); }
        }
    }
}
