using Application.Interfaces;
using Application.Models;
using Application.Services;
using Connectors.Media;
using CS_Discord_Bot.DesktopControl;
using Infrastructure;
using Infrastructure.Repository;
using Kvasir.Control;
using Kvasir.Media;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetCord;
using NetCord.Gateway;
using System.Reflection;

namespace Kvasir.Tests;

internal static partial class Program
{
    private static async Task TestLocalTrackFilesAsync(string root)
    {
        string cacheDirectory = Path.Combine(root, "local-track-cache");
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["music_client:music_folder"] = cacheDirectory,
            ["music_client:preferences_file"] = Path.Combine(root, "local-track-preferences.json"),
            ["music_client:cache_max_age_days"] = "1"
        }).Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(settings)
            .AddDbContext<DiscordMusicDBContext>(o => o.UseSqlite("Data Source=" + Path.Combine(root, "local-tracks.db")))
            .AddSingleton(p => new LocalTrackLibrary(p.GetRequiredService<IServiceScopeFactory>(), Path.Combine(root, "local-tracks")))
            .AddSingleton<IAudioNormalizer, AudioNormalizer>()
            .AddSingleton<IAudioDownloaderService, FakeDownloader>()
            .AddSingleton<IVideoFinderService, FakeFinder>()
            .AddSingleton<IMediaCache, MediaCacheService>()
            .AddSingleton<IMusicPreferences, MusicPreferences>()
            .AddSingleton<IMusicDiagnostics, MusicDiagnostics>()
            .AddSingleton<IMusicLibrary, MusicLibraryService>()
            .AddSingleton<PlaylistImportService>()
            .AddSingleton<TrackService>()
            .AddScoped<IGuildRepository, GuildRepository>();
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DiscordMusicDBContext>().Database.MigrateAsync();

        BotGuild guild = new(1, "Local tracks");
        var connector = new FakeConnector { Guilds = [guild] };
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var localTracks = provider.GetRequiredService<LocalTrackLibrary>();
        var cache = provider.GetRequiredService<IMediaCache>();
        var library = provider.GetRequiredService<IMusicLibrary>();
        await using var guilds = new GuildService(scopes, connector);
        using var gateway = new GatewayClient(new BotToken("NDQ.fixture.fixture"), new());
        using var control = new DesktopControlService(gateway, connector, guilds, library, provider.GetRequiredService<PlaylistImportService>(),
            provider.GetRequiredService<IMusicDiagnostics>(), cache, new SoundboardLibrary(new SoundEffectDecoder(), Path.Combine(root, "unused-effects")),
            provider.GetRequiredService<IVideoFinderService>(), new MediaActivity(), provider.GetRequiredService<TrackService>(), localTracks);
        var handle = typeof(DesktopControlService).GetMethod("HandleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ControlResponse> Send(ControlRequest request) =>
            (Task<ControlResponse>)handle.Invoke(control, [request, timeout.Token])!;

        var selected = await Send(new("fixture", "playlist-create", guild.Id, Value: "Selected"));
        var target = await Send(new("fixture", "playlist-create", guild.Id, Value: "Destination") { CreateLocalPlaylist = true });
        string original = Path.Combine(root, "локальный трек.wav");
        File.Copy(Path.Combine(root, "эффект mono 22k.wav"), original);
        var drop = new ControlRequest("fixture", "track-file-import", guild.Id, PlaylistId: selected.State!.PlaylistId, Value: original)
        {
            DestinationPlaylistId = target.State!.PlaylistId
        };
        var result = await Send(drop);
        Check(result is { Success: true, State.Songs.Length: 0 } && result.State.Playlists.Single(p => p.Id == drop.DestinationPlaylistId).Count == 1,
            "Dropping a file on another playlist adds it and preserves the selected playlist");
        var actor = new MusicActor(connector.CurrentUserId, 10, IsManager: true) { CanAccessLocalPlaylists = true };
        var song = (await library.GetAsync(guild.Id, actor, drop.DestinationPlaylistId!.Value))!.Songs.Single();
        Check(song is { LocalSource: not null, Link: null, IsDownloaded: true } && Math.Abs(song.Duration.GetValueOrDefault() - 1) < 0.02,
            "Imported tracks store a managed source and their decoded duration");
        Check((await Send(drop)).Success &&
            (await library.GetAsync(guild.Id, actor, drop.DestinationPlaylistId.Value))!.Songs.Count == 1,
            "Repeated drops into a playlist reuse the imported track");

        string invalid = Path.Combine(root, "invalid.mp3");
        await File.WriteAllTextAsync(invalid, "No audio", timeout.Token);
        try
        {
            await Send(drop with { Value = invalid });
            Check(false, "Invalid local audio must be rejected");
        }
        catch (MediaSourceException ex)
        {
            Check(ex.Code == "track-file" && Directory.GetFiles(Path.Combine(root, "local-tracks")).Length == 1,
                "A failed import leaves no partial audio file");
        }

        Check(!(await Send(drop with { DestinationPlaylistId = null, VoiceChannelId = null })).Success,
            "Queue drops require a voice channel");
        var music = await guilds.GetOrCreateAsync(guild);
        var import = typeof(DesktopControlService).GetMethod("ImportTrackFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var queueResult = await (Task<OperationResult>)import.Invoke(control,
            [guild.Id, music, new BotVoiceChannel(10, guild.Id, "Test voice"), actor, drop with { DestinationPlaylistId = null }, timeout.Token])!;
        File.Delete(original);
        Check(queueResult.Success, "A local file enters the normal playback queue");
        await Until(() => connector.LastVoice?.Frames.Any(frame => frame.Any(b => b != 0)) == true);
        await music.StopAsync(actor, true);

        foreach (string cached in Directory.GetFiles(cacheDirectory, "*.pcm"))
            File.SetLastWriteTimeUtc(cached, DateTime.UtcNow.AddDays(-2));
        await cache.TrimAsync(timeout.Token);
        Check(Directory.GetFiles(cacheDirectory, "*.pcm").Length == 0 && localTracks.GetPath(song.LocalSource!) != null,
            "Trimming PCM keeps the managed copy of a local track");
        settings["music_client:decode_on_playback"] = "true";
        await using var pcm = await cache.OpenPlaybackStreamAsync(await cache.OpenAsync(song, timeout.Token), timeout.Token);
        byte[] frame = new byte[PcmEffectMixer.FrameBytes];
        await pcm.ReadExactlyAsync(frame, timeout.Token);
        Check(frame.Any(b => b != 0), "Decode-on-playback works after removing the original and expiring PCM");
    }
}
