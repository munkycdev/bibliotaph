using Bibliotaph.Audio;
using Bibliotaph.Catalog;
using Bibliotaph.Core;
using Bibliotaph.Index;
using Bibliotaph.Processing;
using Microsoft.Extensions.Logging;

namespace Bibliotaph.Presentation.Services;

/// <summary>A track's file held to play, with its media type; or why it can't be played.</summary>
public sealed record PlayerFile(LocalFile? File, string MediaType, string? Problem);

/// <summary>
/// What the player asks of the library: tracks by their documents, a track's file held while it plays, the play
/// recorded as an opening, and the cross-fade length this PC keeps.
/// </summary>
public interface IPlayerLibrary
{
    Task<IReadOnlyDictionary<long, AudioTrack>> GetTracksAsync(IReadOnlyList<long> documentIds);

    Task<PlayerFile> OpenAsync(AudioTrack track);

    Task RecordPlayedAsync(long documentId);

    /// <summary>The saved cross-fade length in seconds, as text; null when none was saved.</summary>
    Task<string?> GetCrossFadeAsync();

    Task SetCrossFadeAsync(int seconds);
}

/// <summary>The player's library on a PC or a Mac: the index's tracks and the files of the user's folders.</summary>
public sealed class PlayerLibrary(LibraryStore library, LibraryQueries queries, SourceFiles sources, ReadingService reading, SettingsStore settings,
    ILogger<PlayerLibrary> log) : IPlayerLibrary
{
    public Task<IReadOnlyDictionary<long, AudioTrack>> GetTracksAsync(IReadOnlyList<long> documentIds) => Task.Run(() => queries.GetTracksAsync(documentIds));

    public async Task<PlayerFile> OpenAsync(AudioTrack track)
    {
        try
        {
            if (await Task.Run(() => library.GetSourceAsync(track.DocumentId)) is not { } source)
                return new PlayerFile(null, "", $"{track.Title} can't be reached: its folder may be offline.");
            var file = await Task.Run(() => sources.OpenToReadAsync(source));
            return new PlayerFile(file, AudioFile.MediaType(source.Format) ?? "audio/mpeg", null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning(ex, "Opening audio document {DocumentId} to play failed", track.DocumentId);
            return new PlayerFile(null, "", ex is WebLibraryUnreachableException
                ? $"{track.Title} is only in your web library, which can't be reached right now."
                : $"{track.Title} couldn't be played. Its file may be in use, or still downloading.");
        }
    }

    public async Task RecordPlayedAsync(long documentId)
    {
        try
        {
            await Task.Run(() => reading.RecordOpenAsync(documentId));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogError(ex, "Recording the play of document {DocumentId} failed", documentId);
        }
    }

    public Task<string?> GetCrossFadeAsync() => Task.Run(() => settings.GetAsync(SettingKeys.CrossFade));

    public Task SetCrossFadeAsync(int seconds) =>
        Task.Run(() => settings.SetAsync(SettingKeys.CrossFade, seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
