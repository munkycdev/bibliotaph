using Bibliotaph.Core;
using Bibliotaph.Index;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Presentation.ViewModels;
using Bibliotaph.Processing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bibliotaph.Presentation.Tests;

public sealed class PlayerViewModelTests : IDisposable
{
    static readonly TimeSpan CrossFade = TimeSpan.FromSeconds(3);

    readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));
    readonly SilentAudioOutput _output = new();
    readonly Library _library = new();
    readonly PlayerViewModel _player;

    public PlayerViewModelTests() =>
        _player = new PlayerViewModel(_output, _library, new AppPaths(Path.GetTempPath()), ImmediateUiThread.Instance, _clock, NullLogger<PlayerViewModel>.Instance);

    public void Dispose() => _player.Dispose();

    /// <summary>A library of tracks 1 to 9, each a file named for its number, that counts the files held.</summary>
    sealed class Library : IPlayerLibrary
    {
        public HashSet<long> Broken { get; } = [];

        public List<long> Held { get; } = [];

        public string? CrossFade { get; set; }

        public Task<IReadOnlyDictionary<long, AudioTrack>> GetTracksAsync(IReadOnlyList<long> documentIds) =>
            Task.FromResult<IReadOnlyDictionary<long, AudioTrack>>(documentIds.Where(id => id is > 0 and < 10).Distinct()
                .ToDictionary(id => id, id => new AudioTrack(id, $"Track {id}", null, "MP3", TimeSpan.FromMinutes(3), null)));

        public Task<PlayerFile> OpenAsync(AudioTrack track)
        {
            if (Broken.Contains(track.DocumentId)) return Task.FromResult(new PlayerFile(null, "", $"{track.Title} couldn't be played."));
            Held.Add(track.DocumentId);
            return Task.FromResult(new PlayerFile(new LocalFile($"{track.DocumentId}.mp3", () => Held.Remove(track.DocumentId)), "audio/mpeg", null));
        }

        public Task RecordPlayedAsync(long documentId) => Task.CompletedTask;

        public Task<string?> GetCrossFadeAsync() => Task.FromResult(CrossFade);

        public Task SetCrossFadeAsync(int seconds)
        {
            CrossFade = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        }
    }

    SilentAudioOutput.SilentChannel Channel(int index) => _output.Channels[index];

    SilentAudioOutput.SilentChannel Playing(long track) => Assert.Single(_output.Channels, c => c.Path == $"{track}.mp3");

    [Fact]
    public async Task The_first_track_fades_in_from_silence_in_a_moment()
    {
        await _player.PlayAsync([1, 2], "Album", 0);

        Assert.True(_player.IsPlaying);
        Assert.Equal("Track 1", _player.Current!.Title);
        Assert.True(Playing(1).Playing);
        Assert.Equal(0, Playing(1).Volume);

        _clock.Advance(SoundMix.Touch);

        Assert.Equal(0.8, Playing(1).Volume, 3);
    }

    [Fact]
    public async Task Next_cross_fades_to_the_other_channel_and_then_lets_the_first_file_go()
    {
        await _player.PlayAsync([1, 2], "Album", 0);
        _clock.Advance(SoundMix.Touch);
        var first = Playing(1);

        await _player.NextCommand.ExecuteAsync(null);

        var second = Playing(2);
        Assert.NotSame(first, second);
        Assert.True(first.Playing);
        Assert.True(second.Playing);
        Assert.Equal("Track 2", _player.Current!.Title);

        _clock.Advance(CrossFade / 2);

        Assert.InRange(first.Volume, 0.35, 0.45);
        Assert.InRange(second.Volume, 0.35, 0.45);

        _clock.Advance(CrossFade / 2);

        Assert.Equal(0.8, second.Volume, 3);
        Assert.Null(first.Path);
        Assert.Equal([2], _library.Held);
    }

    [Fact]
    public async Task A_track_that_ends_by_itself_goes_straight_into_the_next_at_full_volume()
    {
        await _player.PlayAsync([1, 2], "Album", 0);
        _clock.Advance(SoundMix.Touch);

        Playing(1).End();

        var second = Playing(2);
        Assert.Equal("Track 2", _player.Current!.Title);
        Assert.Equal(0.8, second.Volume, 3);
        Assert.Equal([2], _library.Held);
    }

    [Fact]
    public async Task A_cut_is_a_cut_when_the_cross_fade_is_set_to_none()
    {
        _library.CrossFade = "0";
        await _player.PlayAsync([1, 2], "Album", 0);
        _clock.Advance(SoundMix.Touch);
        var first = Playing(1);

        await _player.NextCommand.ExecuteAsync(null);

        Assert.Equal(0, _player.CrossFadeSeconds);
        Assert.Same(first, Playing(2));
        Assert.Equal([2], _library.Held);
    }

    [Fact]
    public async Task The_track_before_ending_while_the_next_fades_in_doesnt_skip_a_track()
    {
        await _player.PlayAsync([1, 2, 3], "Album", 0);
        _clock.Advance(SoundMix.Touch);
        var first = Playing(1);
        await _player.NextCommand.ExecuteAsync(null);

        first.End();

        Assert.Equal("Track 2", _player.Current!.Title);
    }

    [Fact]
    public async Task Pause_fades_out_then_pauses_and_Play_fades_back_in()
    {
        await _player.PlayAsync([1], null, 0);
        _clock.Advance(SoundMix.Touch);
        var channel = Playing(1);

        await _player.PlayPauseCommand.ExecuteAsync(null);

        Assert.False(_player.IsPlaying);
        Assert.True(channel.Playing);
        _clock.Advance(SoundMix.Touch);
        Assert.False(channel.Playing);
        Assert.Equal(0, channel.Volume);

        await _player.PlayPauseCommand.ExecuteAsync(null);
        _clock.Advance(SoundMix.Touch);

        Assert.True(channel.Playing);
        Assert.Equal(0.8, channel.Volume, 3);
    }

    [Fact]
    public async Task A_track_plays_at_the_level_its_binder_saved_under_the_musics_volume()
    {
        await _player.PlayAsync([1], "Binder", 0, new Dictionary<long, double> { [1] = 0.5 });
        _clock.Advance(SoundMix.Touch);

        Assert.Equal(0.4, Playing(1).Volume, 3);

        _player.Volume = 100;

        Assert.Equal(0.5, Playing(1).Volume, 3);
    }

    [Fact]
    public async Task Loops_layer_under_the_music_each_at_its_own_volume()
    {
        await _player.PlayAsync([1], null, 0);
        await _player.LoopAsAmbienceAsync(5, volume: 40);
        await _player.LoopAsAmbienceAsync(6);
        _clock.Advance(CrossFade);

        Assert.Equal(["Track 5", "Track 6"], _player.Loops.Select(l => l.Title));
        Assert.Equal("Ambience · 2", _player.LoopsLabel);
        Assert.True(_player.AreLoopsPlaying);
        Assert.True(Playing(5).Loops);
        Assert.Equal(0.4, Playing(5).Volume, 3);
        Assert.Equal(0.5, Playing(6).Volume, 3);
        Assert.True(Playing(1).Playing);

        _player.Loops[0].Volume = 70;

        Assert.Equal(0.7, Playing(5).Volume, 3);
    }

    [Fact]
    public async Task A_fourth_loop_makes_the_one_playing_longest_give_way_and_the_bar_says_so()
    {
        foreach (var id in new long[] { 4, 5, 6, 7 }) await _player.LoopAsAmbienceAsync(id);

        Assert.Equal(["Track 5", "Track 6", "Track 7"], _player.Loops.Select(l => l.Title));
        Assert.Contains("Track 4 made way for Track 7", _player.Problem, StringComparison.Ordinal);

        _clock.Advance(CrossFade);

        Assert.Equal([5, 6, 7], _library.Held.Order());
    }

    [Fact]
    public async Task Stopping_a_loop_fades_it_out_and_lets_its_file_go()
    {
        await _player.LoopAsAmbienceAsync(5);
        _clock.Advance(CrossFade);
        var channel = Playing(5);

        _player.StopLoop(5);

        Assert.Empty(_player.Loops);
        Assert.False(_player.IsShowing);
        Assert.True(channel.Playing);
        _clock.Advance(CrossFade);
        Assert.Null(channel.Path);
        Assert.Empty(_library.Held);
    }

    [Fact]
    public async Task Pausing_the_ambience_pauses_every_loop_together()
    {
        await _player.LoopAsAmbienceAsync(5);
        await _player.LoopAsAmbienceAsync(6);
        _clock.Advance(CrossFade);

        _player.ToggleLoopsCommand.Execute(null);
        _clock.Advance(SoundMix.Touch);

        Assert.False(_player.AreLoopsPlaying);
        Assert.False(Playing(5).Playing);
        Assert.False(Playing(6).Playing);

        _player.ToggleLoopsCommand.Execute(null);
        _clock.Advance(SoundMix.Touch);

        Assert.True(Playing(5).Playing);
        Assert.Equal(0.5, Playing(6).Volume, 3);
    }

    [Fact]
    public async Task A_one_shot_plays_once_over_the_music_and_lets_go_when_it_ends()
    {
        await _player.PlayAsync([1], null, 0);
        _clock.Advance(SoundMix.Touch);

        await _player.PlayOnceAsync(8, 0.6);

        var shot = Playing(8);
        Assert.True(shot.Playing);
        Assert.False(shot.Loops);
        Assert.Equal(0.6, shot.Volume, 3);
        Assert.True(Playing(1).Playing);
        Assert.Equal("Track 1", _player.Current!.Title);

        shot.End();

        Assert.Null(shot.Path);
        Assert.Equal([1], _library.Held);
    }

    [Fact]
    public async Task A_third_one_shot_at_once_cuts_the_oldest_short()
    {
        await _player.PlayOnceAsync(7);
        await _player.PlayOnceAsync(8);
        await _player.PlayOnceAsync(9);

        Assert.Equal([8, 9], _library.Held.Order());
    }

    [Fact]
    public async Task A_scene_cross_fades_the_music_swaps_the_loops_and_keeps_the_one_in_both()
    {
        await _player.PlaySceneAsync([1], null, "The Rusty Anchor", [(5, 60), (6, 30)]);
        _clock.Advance(CrossFade);
        var rain = Playing(6);

        await _player.PlaySceneAsync([2], null, "The storm", [(6, 80), (7, 50)]);

        Assert.Equal("Track 2", _player.Current!.Title);
        Assert.Equal(["Track 6", "Track 7"], _player.Loops.Select(l => l.Title));
        Assert.Same(rain, Playing(6));
        Assert.Equal(["6.mp3"], rain.Opened);

        _clock.Advance(CrossFade);

        Assert.Equal(0.8, rain.Volume, 3);
        Assert.Equal(0.5, Playing(7).Volume, 3);
        Assert.Equal([2, 6, 7], _library.Held.Order());
    }

    [Fact]
    public async Task A_scene_with_no_music_fades_the_music_out()
    {
        await _player.PlayAsync([1], null, 0);
        _clock.Advance(SoundMix.Touch);

        await _player.PlaySceneAsync([], null, "The storm", [(6, 80)]);

        Assert.Null(_player.Current);
        Assert.True(_player.IsShowing);
        _clock.Advance(CrossFade);
        Assert.Equal([6], _library.Held);
    }

    [Fact]
    public async Task Fade_out_everything_silences_the_lot_and_Play_brings_the_music_back()
    {
        await _player.PlayAsync([1, 2], "Album", 0);
        await _player.LoopAsAmbienceAsync(5);
        await _player.PlayOnceAsync(8);
        _clock.Advance(CrossFade);
        var music = Playing(1);

        _player.FadeOutEverythingCommand.Execute(null);

        Assert.False(_player.IsPlaying);
        Assert.Empty(_player.Loops);
        Assert.Equal("Track 1", _player.Current!.Title);
        _clock.Advance(CrossFade);
        Assert.False(music.Playing);
        Assert.Equal([1], _library.Held);

        await _player.PlayPauseCommand.ExecuteAsync(null);
        _clock.Advance(SoundMix.Touch);

        Assert.True(music.Playing);
        Assert.Equal(0.8, music.Volume, 3);
    }

    [Fact]
    public async Task A_track_that_wont_open_is_passed_over_and_says_why()
    {
        _library.Broken.Add(1);

        await _player.PlayAsync([1, 2], "Album", 0);

        Assert.Equal("Track 2", _player.Current!.Title);
        Assert.True(_player.IsPlaying);
        Assert.Null(_player.Problem);
    }

    [Fact]
    public async Task The_systems_media_controls_show_the_music_whichever_channel_it_is_on()
    {
        await _player.PlayAsync([1, 2], "Album", 0);
        _clock.Advance(SoundMix.Touch);
        await _player.NextCommand.ExecuteAsync(null);
        _clock.Advance(CrossFade);

        Assert.Equal("Track 2", Channel(0).Shown!.Title);
        Assert.NotSame(Channel(0), Playing(2));

        Channel(0).Press(MediaKey.Pause);
        _clock.Advance(SoundMix.Touch);

        Assert.False(Playing(2).Playing);
    }

    [Fact]
    public async Task What_sounds_is_known_by_track_and_role()
    {
        var changes = 0;
        _player.MixChanged += (_, _) => changes++;

        await _player.PlayAsync([1], null, 0);
        await _player.LoopAsAmbienceAsync(5);

        Assert.True(changes >= 2);
        Assert.True(_player.IsSounding(1, SoundRole.Music));
        Assert.False(_player.IsSounding(1, SoundRole.Ambience));
        Assert.True(_player.IsSounding(5, SoundRole.Ambience));
        Assert.False(_player.IsSounding(2, SoundRole.Music));
    }

    [Fact]
    public async Task Close_stops_everything_and_puts_the_bar_away()
    {
        await _player.PlayAsync([1], null, 0);
        await _player.LoopAsAmbienceAsync(5);
        await _player.PlayOnceAsync(8);

        _player.CloseCommand.Execute(null);
        _clock.Advance(SoundMix.Touch);

        Assert.False(_player.IsShowing);
        Assert.Empty(_library.Held);
    }
}
