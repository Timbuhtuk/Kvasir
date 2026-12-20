using Kvasir.Media;
using Application.Interfaces;
using Application.Models;
using Entities.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Kvasir.Configuration;

namespace Infrastructure;

public sealed class MediaCacheService : IMediaCache
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IAudioDownloaderService _downloader;
    private readonly IAudioNormalizer _normalizer;
    private readonly LocalTrackLibrary _localTracks;
    private readonly IConfiguration _config;
    private readonly string _root;
    private readonly long _limit;
    private readonly int _maxAgeDays;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, int> _leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _prepare = new(1, 1);
    private int _preparingSongId;
    public int? PreparingSongId => Volatile.Read(ref _preparingSongId) is int id and > 0 ? id : null;
    public MediaCacheService(IServiceScopeFactory scopes, IAudioDownloaderService downloader, IAudioNormalizer normalizer,
        IConfiguration config, LocalTrackLibrary localTracks)
    {
        _scopes = scopes; _downloader = downloader; _normalizer = normalizer;
        _localTracks = localTracks;
        _config = config;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config["music_client:music_folder"] ?? "music"));
        _limit = long.TryParse(config["music_client:cache_limit_mb"], out long mb) ? Math.Clamp(mb, 64, 1048576) * 1024 * 1024 : 2L * 1024 * 1024 * 1024;
        _maxAgeDays = int.TryParse(config["music_client:cache_max_age_days"], out int days) ? Math.Clamp(days, 1, 3650) : 30;
        Directory.CreateDirectory(_root);
        if ((File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0) throw new IOException("Папка кэша не должна быть ссылкой.");
    }
    public bool IsManaged(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(full), _root, StringComparison.OrdinalIgnoreCase)
            && (!File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0);
    }
    private static bool Valid(string? path, double? seconds = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        long length = new FileInfo(path).Length;
        if (length < 4 || length % 4 != 0) return false;
        return seconds is not > 0 || Math.Abs(length / 192000d - seconds.Value) <= Math.Max(5, seconds.Value * .1);
    }
    private bool DecodeOnPlayback =>
        bool.TryParse(_config[$"music_client:{BotConfiguration.DecodeOnPlaybackKey}"], out bool enabled) && enabled;

    private static bool IsCompressed(string path) => path.EndsWith(".audio", StringComparison.OrdinalIgnoreCase);

    private static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    private static bool ValidCachedFile(string path, double? seconds = null) =>
        IsCompressed(path) ? HasContent(path) : Valid(path, seconds);

    public Task<Stream?> TryOpenReadyAsync(Song song, CancellationToken cancellationToken) =>
        TryOpenReadyAsync(song, DecodeOnPlayback, cancellationToken);

    private async Task<Stream?> TryOpenReadyAsync(Song song, bool decodeOnPlayback, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            Song entity = await db.Songs.FirstAsync(s => s.Id == song.Id, cancellationToken);
            if (decodeOnPlayback && entity.LocalSource is { } source && _localTracks.GetPath(source) is { } localPath)
                return Lease(localPath);
            string destination = Destination(entity.Id, decodeOnPlayback);
            if (!ValidCachedFile(destination, entity.Duration))
            {
                if (!decodeOnPlayback) return null;
                destination = Destination(entity.Id, false);
                if (!Valid(destination, entity.Duration))
                {
                    if (entity.FilePath is not string legacy || !IsManaged(legacy) ||
                        !legacy.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase) || !Valid(legacy, entity.Duration))
                        return null;
                    destination = Path.GetFullPath(legacy);
                }
            }

            if (!entity.IsDownloaded || entity.FilePath != destination)
            {
                entity.FilePath = destination;
                entity.IsDownloaded = true;
                await db.SaveChangesAsync(cancellationToken);
            }
            lock (_leases)
                if (!_leases.ContainsKey(destination)) File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
            return Lease(destination);
        }
        finally { _gate.Release(); }
    }

    private string Destination(int id, bool compressed)
    {
        string path = Path.Combine(_root, id + (compressed ? ".audio" : ".norm.pcm"));
        if (!IsManaged(path)) throw new IOException("Небезопасный путь кэша.");
        return path;
    }

    private FileStream Lease(string path)
    {
        void Release()
        {
            lock (_leases) if (--_leases[path] == 0) _leases.Remove(path);
        }
        lock (_leases) _leases[path] = _leases.GetValueOrDefault(path) + 1;
        try { return new LeasedStream(path, Release); }
        catch { Release(); throw; }
    }

    public Task<Stream> OpenAsync(Song song, CancellationToken cancellationToken = default) =>
        OpenCoreAsync(song, false, cancellationToken);

    private async Task<Stream> OpenCoreAsync(Song song, bool replaceCompressed, CancellationToken cancellationToken)
    {
        bool decodeOnPlayback = replaceCompressed || DecodeOnPlayback;
        Stream? ready = replaceCompressed ? null : await TryOpenReadyAsync(song, decodeOnPlayback, cancellationToken);
        if (ready != null) return ready;

        await _prepare.WaitAsync(cancellationToken);
        try
        {
            ready = replaceCompressed ? null : await TryOpenReadyAsync(song, decodeOnPlayback, cancellationToken);
            if (ready != null) return ready;

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            Song entity = await db.Songs.FirstAsync(s => s.Id == song.Id, cancellationToken);
            string destination = Destination(entity.Id, decodeOnPlayback);
            string temporary = destination + ".part";
            if (!IsManaged(temporary)) throw new IOException("Небезопасный временный путь кэша.");
            Volatile.Write(ref _preparingSongId, entity.Id);
            try
            {
                await PrepareFileAsync(entity, temporary, decodeOnPlayback, cancellationToken);
                if (decodeOnPlayback ? !HasContent(temporary) || !await _normalizer.CanDecodeCompressedAsync(temporary, cancellationToken) :
                    !Valid(temporary, entity.Duration))
                    throw new IOException("Загружен неполный аудиофайл.");
                await _gate.WaitAsync(cancellationToken);
                try
                {
                    lock (_leases) if (_leases.ContainsKey(destination)) throw new IOException("Файл кэша занят.");
                    File.Move(temporary, destination, true);
                    entity.FilePath = destination;
                    entity.IsDownloaded = true;
                    db.Entry(entity).Property(s => s.FilePath).IsModified = true;
                    db.Entry(entity).Property(s => s.IsDownloaded).IsModified = true;
                    await db.SaveChangesAsync(cancellationToken);
                    return Lease(destination);
                }
                finally { _gate.Release(); }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { Volatile.Write(ref _preparingSongId, 0); _prepare.Release(); }
    }
    private async Task PrepareFileAsync(Song song, string temporary, bool decodeOnPlayback, CancellationToken token)
    {
        if (song.LocalSource is { } source)
        {
            string path = _localTracks.GetPath(source) ?? throw new IOException("Сохранённый аудиофайл недоступен. Добавьте исходный файл заново.");
            if (decodeOnPlayback) File.Copy(path, temporary);
            else await _normalizer.NormalizeCompressedAsync(path, temporary, token);
            return;
        }

        FileStream? original = null;
        if (!decodeOnPlayback)
        {
            await _gate.WaitAsync(token);
            try
            {
                string compressed = Destination(song.Id, true);
                if (HasContent(compressed))
                    original = Lease(compressed);
                else if (song.FilePath is string path && IsManaged(path) && !IsCompressed(path) && Valid(path, song.Duration) &&
                    !string.Equals(Path.GetFullPath(path), Destination(song.Id, false), StringComparison.OrdinalIgnoreCase))
                    original = Lease(Path.GetFullPath(path));
            }
            finally { _gate.Release(); }
        }

        if (original != null)
        {
            await using (original)
            {
                if (IsCompressed(original.Name))
                    await _normalizer.NormalizeCompressedAsync(original.Name, temporary, token);
                else
                    await _normalizer.NormalizeAsync(original.Name, temporary, token);
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(song.Link)) throw new IOException("Источник аудио недоступен.");
        bool downloaded = decodeOnPlayback
            ? await _downloader.DownloadCompressedAsync(song.Link, temporary, song.Name, token)
            : await _downloader.DownloadAsync(song.Link, temporary, song.Name, token);
        if (!downloaded) throw new IOException("Источник аудио недоступен.");
    }

    public async Task<Stream> OpenPlaybackStreamAsync(Stream source, CancellationToken token)
    {
        if (source is not FileStream file || !IsCompressed(file.Name)) return source;
        return await BufferedPcmStream.OpenAsync(file, token);
    }

    private List<FileInfo> Files(IEnumerable<Song> songs)
    {
        // A custom cache folder can also contain local tracks, effects or unrelated recordings.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var song in songs)
        {
            names.Add(song.Id + ".norm.pcm");
            names.Add(song.Id + ".audio");
            if (song.FilePath is string path && path.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _) && IsManaged(path))
                names.Add(Path.GetFileName(path));
        }
        return new DirectoryInfo(_root).EnumerateFiles().Where(f => names.Contains(f.Name) && IsManaged(f.FullName)).ToList();
    }
    public Task<CacheReport> InspectAsync() => InspectAsync(CancellationToken.None);

    private async Task<CacheReport> InspectAsync(CancellationToken cancellationToken)
    {
        List<FileInfo> files;
        List<Song> songs;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            songs = await db.Songs.AsNoTracking().ToListAsync(cancellationToken);
            files = Files(songs);
        }
        finally { _gate.Release(); }

        int invalid = files.Count(f => !ValidCachedFile(f.FullName));
        foreach (var file in files.Where(f => IsCompressed(f.FullName) && HasContent(f.FullName)))
            if (!await _normalizer.CanDecodeCompressedAsync(file.FullName, cancellationToken)) invalid++;
        invalid += songs.Count(s => s.IsDownloaded && s.LocalSource == null && (s.FilePath == null || !File.Exists(s.FilePath) ||
            ValidCachedFile(s.FilePath) && !ValidCachedFile(s.FilePath, s.Duration)));
        return new(files.Sum(f => f.Length), _limit, files.Count, invalid);
    }
    public Task TrimAsync(CancellationToken cancellationToken = default) => TrimFilesAsync(cancellationToken);

    private async Task<int> TrimFilesAsync(CancellationToken cancellationToken, HashSet<string>? retryPaths = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            List<Song> songs = await db.Songs.ToListAsync(cancellationToken);
            var files = Files(songs).OrderBy(f => f.LastWriteTimeUtc).ToList();
            long bytes = files.Sum(f => f.Length);
            int removed = 0;
            var owners = songs.Where(s => !string.IsNullOrWhiteSpace(s.FilePath))
                .ToLookup(s => Path.GetFullPath(s.FilePath!), StringComparer.OrdinalIgnoreCase);
            foreach (FileInfo file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (retryPaths?.Contains(file.FullName) == true) continue;
                lock (_leases) if (_leases.GetValueOrDefault(file.FullName) > 0) continue;
                if (bytes <= _limit && file.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-_maxAgeDays) && ValidCachedFile(file.FullName)) continue;
                long length = file.Length;
                try { file.Delete(); } catch (IOException) { continue; }
                bytes -= length;
                removed++;
                foreach (Song song in owners[file.FullName])
                {
                    if (song.LocalSource != null) song.FilePath = null;
                    song.IsDownloaded = song.LocalSource is { } source && _localTracks.GetPath(source) != null;
                }
            }
            await db.SaveChangesAsync(cancellationToken);
            return removed;
        }
        finally { _gate.Release(); }
    }
    public async Task<CacheReport> MaintainAsync(bool repair, CancellationToken cancellationToken = default)
    {
        int repaired = 0, failed = 0;
        var retryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (repair)
        {
            using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            List<Song> songs = await db.Songs.AsNoTracking().Where(s => s.IsDownloaded && (s.LocalSource == null || s.FilePath != null))
                .ToListAsync(cancellationToken);
            foreach (Song song in songs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    bool replaceCompressed = false;
                    if (song.FilePath is string path && IsManaged(path))
                    {
                        replaceCompressed = IsCompressed(path);
                        if (replaceCompressed ? await CheckCompressedForRepairAsync(song, path, cancellationToken) : Valid(path, song.Duration))
                            continue;
                    }
                    // Keep the damaged file registered until a replacement has passed decoding.
                    await using (await OpenCoreAsync(song, replaceCompressed, cancellationToken)) { }
                    repaired++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    if (!string.IsNullOrWhiteSpace(song.FilePath)) retryPaths.Add(Path.GetFullPath(song.FilePath));
                    failed++;
                }
            }
        }
        int removed = await TrimFilesAsync(cancellationToken, retryPaths);
        CacheReport after = await InspectAsync(cancellationToken);
        return after with { Removed = removed, Repaired = repaired, FailedRepairs = failed };
    }

    private async Task<bool> CheckCompressedForRepairAsync(Song song, string path, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(path);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!string.Equals(fullPath, Destination(song.Id, true), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Файл не относится к кэшу этого трека.");
            if (HasContent(fullPath) && await _normalizer.CanDecodeCompressedAsync(fullPath, cancellationToken)) return true;
            lock (_leases) if (_leases.ContainsKey(fullPath)) throw new IOException("Файл кэша занят.");

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>();
            var current = await db.Songs.FirstOrDefaultAsync(s => s.Id == song.Id, cancellationToken);
            return current == null || current.FilePath != path;
        }
        finally { _gate.Release(); }
    }
    private sealed class LeasedStream(string path, Action release) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true)
    {
        private int _released;
        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (Interlocked.Exchange(ref _released, 1) == 0) release(); }
        public override async ValueTask DisposeAsync() { await base.DisposeAsync(); if (Interlocked.Exchange(ref _released, 1) == 0) release(); }
    }
}
