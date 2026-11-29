using System.Collections.ObjectModel;
using Bibliotaph.Core;
using Bibliotaph.Index;
using Bibliotaph.Presentation.Services;
using Bibliotaph.Processing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Bibliotaph.Presentation.ViewModels;

/// <summary>A track in the player's queue, or one looping as ambience.</summary>
public sealed partial class PlayerTrackViewModel(AudioTrack track, string? album, string? albumCover) : ObservableObject
{
    public AudioTrack Track { get; } = track;

    public long DocumentId => Track.DocumentId;

    public string Title => Track.Title;

    public string? Artist => Track.Artist;

    public string? Album { get; } = album;

    /// <summary>"Artist · Album", whichever it has, under the title.</summary>
    public string Byline => string.Join(" · ", new[] { Artist, Album }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>Its own cover, else its album's.</summary>
    public string? Cover { get; } = track.Cover ?? albumCover;

    /// <summary>"4:32", or empty when its length isn't known.</summary>
    public string LengthText => Track.Duration is { } length ? CardText.Length(length) : "";

    /// <summary>The track playing, or paused, in the queue.</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>How loud it plays against the music's volume, from 0 to 1: what its binder saved for it.</summary>
    public double Level { get; init; } = 1;
}

/// <summary>A track looping as ambience under the music, at a volume of its own.</summary>
public sealed partial class PlayerLoopViewModel(PlayerTrackViewModel track, double volume) : ObservableObject
{
    public PlayerTrackViewModel Track { get; } = track;

    public long DocumentId => Track.DocumentId;

    public string Title => Track.Title;

    /// <summary>From 0 to 100.</summary>
    [ObservableProperty]
    public partial double Volume { get; set; } = Math.Clamp(volume, 0, 100);

    public string VolumeLabel => $"Volume of {Title}";

    public string StopLabel => $"Fade out {Title}";
}

/// <summary>
/// The player, one for the app. Music is a queue of tracks (an album, a track, a binder's music) with repeat and
/// shuffle, and a change the user makes cross-fades from one track to the next. Under it up to three tracks loop as
/// ambience, each at its own volume, so rain or a tavern's murmur goes on while the music changes; and short sounds
/// play once over everything. A binder's section plays as a scene: its music and loops take the place of what was
/// playing in one move. It keeps playing while books are opened and read, in any window; the bar at the bottom of the
/// main window shows it, and the system's media keys drive the music. Each sound holds its file (a copy, for one in a
/// ZIP or the web library) while it plays and lets it go when it stops. The rules of the mix are
/// <see cref="SoundMix"/>'s, shared with the web player.
/// </summary>
public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    /// <summary>Previous goes back a track this early in one; later it starts this one again, as players do.</summary>
    static readonly TimeSpan RestartAfter = TimeSpan.FromSeconds(3);

    /// <summary>A loop started from the Library, with no binder to say how loud, plays at this volume.</summary>
    const double LoopVolume = 50;

    readonly IAudioOutput _output;
    readonly IPlayerLibrary _library;
    readonly AppPaths _paths;
    readonly IUiThread _ui;
    readonly ILogger<PlayerViewModel> _log;
    readonly UiTimer _clock;
    readonly VolumeFades _fades;
    readonly PlayOrder _order = new();
    readonly SoundMix _mix = new();
    // The music plays on one deck and cross-fades to the other. The first is the channel with the system's media
    // controls, which show the music whichever deck it is on.
    readonly Voice[] _decks;
    readonly Dictionary<PlayerLoopViewModel, Voice> _loopVoices = [];
    readonly Voice?[] _shots = new Voice?[SoundMix.MaxOneShots];
    // Channels a loop has finished with, for the next loop.
    readonly Stack<Voice> _spare = new();
    int _front;
    // Moved on by every change of track, so a file still opening when another was asked for is let go rather than
    // played, and a deck still playing the track before says nothing of the one now.
    int _musicLoad;
    // True while the clock moves Position on, so that isn't taken for the user dragging the slider.
    bool _ticking;
    Task? _ready;

    /// <summary>One sound's channel, the file it holds, and which load it plays.</summary>
    sealed class Voice(IAudioChannel channel)
    {
        public IAudioChannel Channel { get; } = channel;

        public LocalFile? File { get; set; }

        /// <summary>Moved on by each load and release, so a file that opens late isn't played.</summary>
        public int Load { get; set; }

        /// <summary>For a deck: the change of track (<see cref="_musicLoad"/>) whose track it plays.</summary>
        public int Token { get; set; }
    }

    public PlayerViewModel(IAudioOutput output, IPlayerLibrary library, AppPaths paths, IUiThread ui, TimeProvider time, ILogger<PlayerViewModel> log)
    {
        _output = output;
        _library = library;
        _paths = paths;
        _ui = ui;
        _log = log;
        _clock = new UiTimer(ui, time, TimeSpan.FromMilliseconds(250), repeat: true, Tick);
        _fades = new VolumeFades(ui, time);
        _decks = [new Voice(output.CreateChannel(systemControls: true)), new Voice(output.CreateChannel(systemControls: false))];
        foreach (var deck in _decks)
        {
            deck.Channel.Ended += (_, _) => _ui.Post(() => OnDeckEndedAsync(deck));
            deck.Channel.Failed += (_, message) => _ui.Post(() => OnDeckFailedAsync(deck, message));
        }
        _decks[0].Channel.KeyPressed += (_, key) => _ui.Post(() => OnKeyAsync(key));
        _decks[0].Channel.SeekAsked += (_, to) => _ui.Post(() => Position = to.TotalSeconds);
        Loops.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsShowing));
            OnPropertyChanged(nameof(HasLoops));
            OnPropertyChanged(nameof(LoopsLabel));
        };
    }

    /// <summary>The queue, in album order; shuffle changes the order it plays in, not this.</summary>
    public ObservableCollection<PlayerTrackViewModel> Queue { get; } = [];

    /// <summary>What the queue is: an album's title, a binder's, or null for a single track.</summary>
    [ObservableProperty]
    public partial string? QueueTitle { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowing), nameof(HasMusic), nameof(CanGoBack), nameof(CanGoNext))]
    public partial PlayerTrackViewModel? Current { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseLabel))]
    public partial bool IsPlaying { get; private set; }

    /// <summary>Where the track is, in seconds. Setting it seeks, as the bar's slider does.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    public partial double Position { get; set; }

    /// <summary>How long the track plays, in seconds; 0 until it is known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LengthText))]
    public partial double Length { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatLabel), nameof(IsRepeating), nameof(RepeatsOne), nameof(CanGoBack), nameof(CanGoNext))]
    public partial RepeatMode Repeat { get; set; }

    public bool IsRepeating => Repeat != RepeatMode.Off;

    public bool RepeatsOne => Repeat == RepeatMode.One;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShuffleLabel))]
    public partial bool Shuffle { get; set; }

    /// <summary>The music's volume, from 0 to 100.</summary>
    [ObservableProperty]
    public partial double Volume { get; set; } = 80;

    /// <summary>Why the last track didn't play, or which loop made way for another, for a moment in the bar; null when all is well.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? Problem { get; private set; }

    /// <summary>The tracks looping under the music, the one that has played longest first.</summary>
    public ObservableCollection<PlayerLoopViewModel> Loops { get; } = [];

    /// <summary>The loops are sounding rather than paused.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoopsPlayPauseLabel))]
    public partial bool AreLoopsPlaying { get; private set; }

    /// <summary>The loops' list, opened from the bar for each one's volume.</summary>
    [ObservableProperty]
    public partial bool IsLoopsOpen { get; set; }

    /// <summary>The queue's list, opened from the bar to pick a track.</summary>
    [ObservableProperty]
    public partial bool IsQueueOpen { get; set; }

    /// <summary>The bar shows while there is music or ambience to play.</summary>
    public bool IsShowing => Current is not null || Loops.Count > 0;

    public bool HasMusic => Current is not null;

    public bool HasLoops => Loops.Count > 0;

    /// <summary>"Ambience · 2".</summary>
    public string LoopsLabel => $"Ambience · {Loops.Count}";

    public bool HasProblem => Problem is not null;

    public bool CanGoBack => Current is not null;

    public bool CanGoNext => _order.HasNext;

    public string PlayPauseLabel => IsPlaying ? "Pause" : "Play";

    public string LoopsPlayPauseLabel => AreLoopsPlaying ? "Pause ambience" : "Play ambience";

    public string PositionText => CardText.Length(TimeSpan.FromSeconds(Position));

    public string LengthText => Length > 0 ? CardText.Length(TimeSpan.FromSeconds(Length)) : "";

    public string RepeatLabel => Repeat switch
    {
        RepeatMode.All => "Repeat all",
        RepeatMode.One => "Repeat this track",
        _ => "Repeat off",
    };

    public string ShuffleLabel => Shuffle ? "Shuffle on" : "Shuffle off";

    /// <summary>
    /// How long one sound takes to give way to the next when the user changes it, in seconds: one of
    /// <see cref="SoundMix.CrossFadeChoices"/>, 0 for a cut. Kept for this PC.
    /// </summary>
    public int CrossFadeSeconds
    {
        get => (int)_mix.CrossFade.TotalSeconds;
        set
        {
            if (value == CrossFadeSeconds) return;
            _mix.CrossFade = TimeSpan.FromSeconds(value);
            OnPropertyChanged();
            _library.SetCrossFadeAsync(CrossFadeSeconds).FireAndForget();
        }
    }

    /// <summary>What sounds changed: the track playing, whether it plays, or the loops. A binder marks its items by it.</summary>
    public event EventHandler? MixChanged;

    /// <summary>Whether a track is sounding now in a role: the music playing, or one of the loops.</summary>
    public bool IsSounding(long documentId, SoundRole role) => role switch
    {
        SoundRole.Music => IsPlaying && Current?.DocumentId == documentId,
        SoundRole.Ambience => _mix.IsLooping(documentId),
        _ => false,
    };

    /// <summary>Reads what this PC keeps for the player, once; Settings waits for it before showing the cross-fade.</summary>
    public Task ReadyAsync() => _ready ??= LoadSettingsAsync();

    async Task LoadSettingsAsync()
    {
        try
        {
            _mix.CrossFade = SoundMix.CrossFadeFrom(await _library.GetCrossFadeAsync());
            OnPropertyChanged(nameof(CrossFadeSeconds));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "Reading the player's cross-fade failed");
        }
    }

    /// <summary>Whether a request is for audio, which the player takes rather than the reader.</summary>
    public static bool Plays(ViewerRequest request) => request.IsAudio;

    /// <summary>
    /// Plays what a card, a binder or the reader asked to open: an album's tracks from the one asked for, or one track.
    /// The files of a pack that aren't audio are left to the reader.
    /// </summary>
    public async Task PlayAsync(ViewerRequest request)
    {
        if (request.Pack is { } pack && pack.Any(p => p.IsAudio))
        {
            var tracks = pack.Where(p => p.IsAudio).Select(p => p.DocumentId).ToList();
            await PlayAsync(tracks, request.PackTitle, Math.Max(0, tracks.IndexOf(request.DocumentId)));
        }
        else await PlayAsync([request.DocumentId], request.PackTitle, 0);
    }

    /// <summary>
    /// Puts these tracks in the queue, in this order, and plays from <paramref name="startAt"/>, cross-fading from
    /// whatever music was playing. <paramref name="levels"/> is how loud each plays against the music's volume, from 0
    /// to 1, for those a binder saved a volume for.
    /// </summary>
    public async Task PlayAsync(IReadOnlyList<long> documentIds, string? title, int startAt, IReadOnlyDictionary<long, double>? levels = null)
    {
        await ReadyAsync();
        var found = await _library.GetTracksAsync(documentIds);
        var tracks = documentIds.Where(found.ContainsKey).Select(id => found[id]).ToList();
        if (tracks.Count == 0) return;
        var start = Math.Clamp(startAt < documentIds.Count ? tracks.FindIndex(t => t.DocumentId == documentIds[startAt]) : 0, 0, tracks.Count - 1);
        var albumCover = tracks.FirstOrDefault(t => t.Cover is not null)?.Cover;
        Queue.Clear();
        foreach (var track in tracks)
            Queue.Add(new PlayerTrackViewModel(track, title, albumCover) { Level = levels is not null && levels.TryGetValue(track.DocumentId, out var level) ? level : 1 });
        QueueTitle = title;
        _order.Start(tracks.Count, start);
        await LoadAsync(play: true, byHand: true);
        _library.RecordPlayedAsync(tracks[start].DocumentId).FireAndForget();
    }

    /// <summary>
    /// Loops a track as ambience while the music plays on, fading it in. At three loops the one that has played
    /// longest makes way. One already looping only moves to <paramref name="volume"/>, when that is given.
    /// </summary>
    public async Task LoopAsAmbienceAsync(long documentId, string? album = null, double? volume = null)
    {
        await ReadyAsync();
        var found = await _library.GetTracksAsync([documentId]);
        if (!found.TryGetValue(documentId, out var track)) return;
        var change = _mix.AddLoop(documentId);
        if (!change.Started)
        {
            if (volume is { } level && Loops.FirstOrDefault(l => l.DocumentId == documentId) is { } playing) playing.Volume = level;
            return;
        }
        if (change.Replaced is { } replaced && Loops.FirstOrDefault(l => l.DocumentId == replaced) is { } old)
        {
            Problem = $"{old.Title} made way for {track.Title}: {SoundMix.MaxLoops} loops play at once.";
            EndLoop(old);
        }
        ResumeLoops();
        MixChanged?.Invoke(this, EventArgs.Empty);
        if (await StartLoopAsync(track, album, volume ?? LoopVolume) && change.Replaced is null) Problem = null;
    }

    /// <summary>Fades a loop out and takes it off the list.</summary>
    public void StopLoop(long documentId)
    {
        if (Loops.FirstOrDefault(l => l.DocumentId == documentId) is not { } loop) return;
        _mix.RemoveLoop(documentId);
        EndLoop(loop);
        MixChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Plays a track once over everything else, at <paramref name="level"/> from 0 to 1. A third at once cuts the oldest short.</summary>
    public async Task PlayOnceAsync(long documentId, double level = 1)
    {
        await ReadyAsync();
        var found = await _library.GetTracksAsync([documentId]);
        if (!found.TryGetValue(documentId, out var track)) return;
        var index = _mix.TakeVoice();
        var voice = _shots[index] ??= OneShotVoice(index);
        Release(voice);
        var load = voice.Load;
        var problem = await OpenAsync(voice, track, load);
        if (voice.Load != load) return;
        if (problem is not null)
        {
            _mix.FreeVoice(index);
            Problem = problem;
            return;
        }
        voice.Channel.Volume = Math.Clamp(level, 0, 1);
        voice.Channel.Play();
    }

    /// <summary>
    /// A change of scene, as a binder's section asks for: the music cross-fades to these tracks, or fades out when
    /// there are none, and the loops become these, each at its volume. A loop in both scenes keeps playing and only
    /// moves to its new volume.
    /// </summary>
    public async Task PlaySceneAsync(IReadOnlyList<long> music, IReadOnlyDictionary<long, double>? levels, string? title, IReadOnlyList<(long DocumentId, double Volume)> loops)
    {
        await ReadyAsync();
        var volumes = loops.GroupBy(l => l.DocumentId).ToDictionary(g => g.Key, g => g.First().Volume);
        var found = await _library.GetTracksAsync([.. volumes.Keys]);
        var change = _mix.Scene([.. loops.Select(l => l.DocumentId).Where(found.ContainsKey)]);
        foreach (var gone in change.Stop)
            if (Loops.FirstOrDefault(l => l.DocumentId == gone) is { } loop) EndLoop(loop);
        foreach (var kept in change.Stay)
            if (Loops.FirstOrDefault(l => l.DocumentId == kept) is { } loop) Settle(loop, volumes[kept]);
        if (change.Stay.Count + change.Start.Count > 0) ResumeLoops();
        var starting = change.Start.Select(id => StartLoopAsync(found[id], title, volumes[id])).ToList();
        if (music.Count > 0) await PlayAsync(music, title, 0, levels);
        else StopMusic(Fade);
        await Task.WhenAll(starting);
        MixChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    async Task PlayPause()
    {
        if (Current is null) return;
        var deck = _decks[_front];
        if (IsPlaying)
        {
            IsPlaying = false;
            _clock.Stop();
            // A track before, still fading out or playing on while the one asked for opens, stops with it.
            foreach (var other in _decks.Where(d => d != deck || d.Token != _musicLoad)) Release(other);
            if (deck.Token == _musicLoad && deck.File is not null) _fades.To(deck.Channel, 0, SoundMix.Touch, deck.Channel.Pause);
        }
        else if (deck.File is null || deck.Token != _musicLoad) await LoadAsync(play: true, byHand: false);
        else
        {
            deck.Channel.Play();
            _fades.To(deck.Channel, MusicLevel, SoundMix.Touch);
            IsPlaying = true;
            _clock.Start();
        }
        ShowNowPlaying();
        MixChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    Task Next() => StepAsync(ended: false);

    [RelayCommand]
    async Task Previous()
    {
        if (Current is null) return;
        if (Playhead > RestartAfter || _order.Previous() is null)
        {
            Seek(TimeSpan.Zero);
            return;
        }
        await LoadAsync(play: true, byHand: true);
    }

    /// <summary>Plays a track from the queue's list.</summary>
    [RelayCommand]
    async Task PlayTrack(PlayerTrackViewModel track)
    {
        var index = Queue.IndexOf(track);
        if (index < 0) return;
        IsQueueOpen = false;
        _order.Jump(index);
        await LoadAsync(play: true, byHand: true);
    }

    /// <summary>Repeat off, then all, then this track, then off again.</summary>
    [RelayCommand]
    void CycleRepeat() => Repeat = Repeat switch
    {
        RepeatMode.Off => RepeatMode.All,
        RepeatMode.All => RepeatMode.One,
        _ => RepeatMode.Off,
    };

    [RelayCommand]
    void ToggleShuffle() => Shuffle = !Shuffle;

    [RelayCommand]
    void ToggleQueue() => IsQueueOpen = !IsQueueOpen;

    [RelayCommand]
    void ToggleLoopsList() => IsLoopsOpen = !IsLoopsOpen;

    /// <summary>
    /// Moves the track playing to the loops, to go round under whatever plays next, and the music goes on to the next
    /// track if there is one.
    /// </summary>
    [RelayCommand]
    async Task LoopCurrentAsAmbience()
    {
        if (Current is not { } track) return;
        var album = Current.Album;
        if (Queue.Count > 1) await StepAsync(ended: false);
        else StopMusic(SoundMix.Touch);
        await LoopAsAmbienceAsync(track.DocumentId, album);
    }

    /// <summary>Pauses every loop together, or plays them again.</summary>
    [RelayCommand]
    void ToggleLoops()
    {
        if (Loops.Count == 0) return;
        if (!AreLoopsPlaying)
        {
            ResumeLoops();
            return;
        }
        AreLoopsPlaying = false;
        foreach (var voice in _loopVoices.Values.Where(v => v.File is not null)) _fades.To(voice.Channel, 0, SoundMix.Touch, voice.Channel.Pause);
    }

    [RelayCommand]
    void StopLoop(PlayerLoopViewModel loop) => StopLoop(loop.DocumentId);

    /// <summary>
    /// Fade out everything: the music, every loop and any one-shot go to silence together. The queue stays where it
    /// is, so Play brings the music back.
    /// </summary>
    [RelayCommand]
    void FadeOutEverything()
    {
        var over = Fade;
        var deck = _decks[_front];
        foreach (var other in _decks.Where(d => d != deck || d.Token != _musicLoad)) Release(other);
        if (IsPlaying && deck.Token == _musicLoad && deck.File is not null) _fades.To(deck.Channel, 0, over, deck.Channel.Pause);
        IsPlaying = false;
        _clock.Stop();
        _mix.ClearLoops();
        foreach (var loop in Loops.ToList()) EndLoop(loop, over);
        IsLoopsOpen = false;
        foreach (var shot in _shots.OfType<Voice>().Where(v => v.File is not null)) FadeOut(shot, over);
        _mix.FreeVoices();
        ShowNowPlaying();
        MixChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Stops the music, the loops and any one-shot and puts the bar away.</summary>
    [RelayCommand]
    void Close()
    {
        StopMusic(SoundMix.Touch);
        _mix.ClearLoops();
        foreach (var loop in Loops.ToList()) EndLoop(loop, SoundMix.Touch);
        IsLoopsOpen = false;
        foreach (var shot in _shots.OfType<Voice>()) Release(shot);
        _mix.FreeVoices();
        Problem = null;
        MixChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>How long a scene, a loop or Fade out everything takes: the cross-fade, or a touch when that is a cut.</summary>
    TimeSpan Fade => _mix.CrossFade > SoundMix.Touch ? _mix.CrossFade : SoundMix.Touch;

    /// <summary>How loud the track playing should be on its channel: the music's volume and the track's own level.</summary>
    double MusicLevel => Math.Clamp(Volume, 0, 100) / 100 * (Current?.Level ?? 1);

    /// <summary>Where the track playing is; zero while it is still opening and the one before plays on.</summary>
    TimeSpan Playhead => _decks[_front] is { } deck && deck.Token == _musicLoad ? deck.Channel.Position : TimeSpan.Zero;

    partial void OnPositionChanged(double value)
    {
        if (!_ticking && Current is not null && _decks[_front] is { } deck && deck.Token == _musicLoad)
            deck.Channel.Position = TimeSpan.FromSeconds(Math.Max(0, value));
    }

    partial void OnVolumeChanged(double value)
    {
        var deck = _decks[_front];
        if (IsPlaying && deck.Token == _musicLoad && deck.File is not null) _fades.To(deck.Channel, MusicLevel, _fades.IsFading(deck.Channel) ? SoundMix.Touch : TimeSpan.Zero);
    }

    partial void OnRepeatChanged(RepeatMode value)
    {
        _order.Repeat = value;
        OnPropertyChanged(nameof(CanGoNext));
        ShowNowPlaying();
    }

    partial void OnShuffleChanged(bool value)
    {
        _order.SetShuffle(value);
        OnPropertyChanged(nameof(CanGoNext));
    }

    async Task StepAsync(bool ended)
    {
        if (Current is null) return;
        if (ended && Repeat == RepeatMode.One)
        {
            Seek(TimeSpan.Zero);
            _decks[_front].Channel.Play();
            return;
        }
        // The end of the queue: it waits at its first track, as the album was before it started.
        if (_order.Next(ended) is null) await LoadAsync(play: false, byHand: !ended);
        else await LoadAsync(play: true, byHand: !ended);
    }

    /// <summary>
    /// Opens the track the play order is at, and plays it unless <paramref name="play"/> is false. A change made
    /// <paramref name="byHand"/> while music sounds cross-fades: the track opens on the other deck while the one before
    /// plays on, and they change places as it starts. Otherwise the track before stops and this one starts.
    /// </summary>
    async Task LoadAsync(bool play, bool byHand, int skipped = 0)
    {
        if (_order.Current is not { } index) return;
        var front = _decks[_front];
        var sounding = IsPlaying && front.File is not null;
        var over = play ? _mix.MusicChange(byHand, sounding) : TimeSpan.Zero;
        var crossing = over > TimeSpan.Zero;
        var load = ++_musicLoad;
        var track = Queue[index];
        foreach (var queued in Queue) queued.IsCurrent = ReferenceEquals(queued, track);
        Current = track;
        var deck = crossing ? _decks[1 - _front] : front;
        // The deck the track goes on is emptied; without a cross-fade, so is the other.
        foreach (var other in _decks.Where(d => d == deck || !crossing)) Release(other);
        _clock.Stop();
        SetPosition(0);
        Length = track.Track.Duration?.TotalSeconds ?? 0;
        IsPlaying = play;
        OnPropertyChanged(nameof(CanGoNext));
        MixChanged?.Invoke(this, EventArgs.Empty);
        if (!play)
        {
            ShowNowPlaying();
            return;
        }
        var voiceLoad = deck.Load;
        var problem = await OpenAsync(deck, track.Track, voiceLoad);
        if (load != _musicLoad || deck.Load != voiceLoad) return;
        if (problem is not null)
        {
            Problem = problem;
            // One track that won't play shouldn't stop an album; a queue where none will stops.
            if (skipped + 1 < _order.Count && _order.Next(ended: false) is not null)
                await LoadAsync(play: true, byHand, skipped + 1);
            else
            {
                foreach (var other in _decks) Release(other);
                IsPlaying = false;
                ShowNowPlaying();
                MixChanged?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        deck.Token = load;
        if (deck.Channel.Duration is { } duration && duration > TimeSpan.Zero) Length = duration.TotalSeconds;
        Problem = null;
        if (crossing)
        {
            var leaving = front;
            _fades.To(leaving.Channel, 0, over, () => Release(leaving));
        }
        _front = Array.IndexOf(_decks, deck);
        // Paused while it was opening: it waits, loaded, for Play.
        if (!IsPlaying)
        {
            deck.Channel.Volume = 0;
            ShowNowPlaying();
            return;
        }
        // A track that follows another by itself starts as it was recorded; one the user asked for fades in.
        deck.Channel.Volume = byHand || crossing ? 0 : MusicLevel;
        deck.Channel.Play();
        if (byHand || crossing) _fades.To(deck.Channel, MusicLevel, crossing ? over : SoundMix.Touch);
        _clock.Start();
        ShowNowPlaying();
    }

    /// <summary>Holds the track's file and opens it on a voice's channel: null, or why it can't play (or that the voice moved on).</summary>
    async Task<string?> OpenAsync(Voice voice, AudioTrack track, int load)
    {
        var opened = await _library.OpenAsync(track);
        if (opened.File is not { } file) return opened.Problem ?? $"{track.Title} couldn't be played.";
        if (voice.Load != load)
        {
            await file.DisposeAsync();
            return "Moved on.";
        }
        string? problem;
        try
        {
            problem = await voice.Channel.OpenAsync(file.Path, opened.MediaType);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "Opening audio document {DocumentId} to play failed", track.DocumentId);
            problem = $"{track.Title} couldn't be played. Its file may be in use, or still downloading.";
        }
        if (problem is not null || voice.Load != load)
        {
            await file.DisposeAsync();
            return problem ?? "Moved on.";
        }
        voice.File = file;
        return null;
    }

    /// <summary>
    /// Starts a loop the mix has already counted in: on the list at once, sounding once its file opens. False when it
    /// couldn't be played, or was stopped before it could.
    /// </summary>
    async Task<bool> StartLoopAsync(AudioTrack track, string? album, double volume)
    {
        var loop = new PlayerLoopViewModel(new PlayerTrackViewModel(track, album, null), volume);
        var voice = _spare.Count > 0 ? _spare.Pop() : new Voice(_output.CreateChannel(systemControls: false));
        voice.Channel.Loops = true;
        _loopVoices[loop] = voice;
        loop.PropertyChanged += OnLoopChanged;
        Loops.Add(loop);
        var load = ++voice.Load;
        var problem = await OpenAsync(voice, track, load);
        if (voice.Load != load) return false;
        if (problem is not null)
        {
            _mix.RemoveLoop(track.DocumentId);
            EndLoop(loop, TimeSpan.Zero);
            Problem = problem;
            MixChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }
        voice.Channel.Volume = 0;
        if (!AreLoopsPlaying) return true;
        voice.Channel.Play();
        _fades.To(voice.Channel, loop.Volume / 100, Fade);
        return true;
    }

    /// <summary>Takes a loop off the list and fades it out; its channel waits for the next loop.</summary>
    void EndLoop(PlayerLoopViewModel loop, TimeSpan? over = null)
    {
        loop.PropertyChanged -= OnLoopChanged;
        Loops.Remove(loop);
        if (Loops.Count == 0)
        {
            AreLoopsPlaying = false;
            IsLoopsOpen = false;
        }
        if (!_loopVoices.Remove(loop, out var voice)) return;
        ++voice.Load;
        var fade = over ?? Fade;
        if (voice.File is null || fade <= TimeSpan.Zero)
        {
            Release(voice);
            _spare.Push(voice);
            return;
        }
        _fades.To(voice.Channel, 0, fade, () =>
        {
            Release(voice);
            _spare.Push(voice);
        });
    }

    /// <summary>A loop that stays through a change of scene moves to the scene's volume for it.</summary>
    void Settle(PlayerLoopViewModel loop, double volume)
    {
        if (Math.Abs(loop.Volume - volume) < 0.5) return;
        loop.PropertyChanged -= OnLoopChanged;
        loop.Volume = volume;
        loop.PropertyChanged += OnLoopChanged;
        if (AreLoopsPlaying && _loopVoices.TryGetValue(loop, out var voice) && voice.File is not null) _fades.To(voice.Channel, loop.Volume / 100, Fade);
    }

    void ResumeLoops()
    {
        if (AreLoopsPlaying) return;
        AreLoopsPlaying = true;
        foreach (var (loop, voice) in _loopVoices.Where(v => v.Value.File is not null))
        {
            voice.Channel.Play();
            _fades.To(voice.Channel, loop.Volume / 100, SoundMix.Touch);
        }
    }

    void OnLoopChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerLoopViewModel.Volume) || sender is not PlayerLoopViewModel loop) return;
        if (AreLoopsPlaying && _loopVoices.TryGetValue(loop, out var voice) && voice.File is not null) _fades.To(voice.Channel, loop.Volume / 100, TimeSpan.Zero);
    }

    Voice OneShotVoice(int index)
    {
        var voice = new Voice(_output.CreateChannel(systemControls: false));
        voice.Channel.Ended += (_, _) => _ui.Post(() =>
        {
            Release(voice);
            _mix.FreeVoice(index);
        });
        voice.Channel.Failed += (_, message) => _ui.Post(() =>
        {
            Release(voice);
            _mix.FreeVoice(index);
            Problem = message;
        });
        return voice;
    }

    /// <summary>Stops the music and empties the queue, fading what was playing out over <paramref name="over"/>.</summary>
    void StopMusic(TimeSpan over)
    {
        var deck = _decks[_front];
        var sounding = IsPlaying && deck.File is not null;
        ++_musicLoad;
        _clock.Stop();
        foreach (var other in _decks.Where(d => d != deck || !sounding)) Release(other);
        if (sounding) FadeOut(deck, over);
        foreach (var queued in Queue) queued.IsCurrent = false;
        Queue.Clear();
        _order.Clear();
        Current = null;
        QueueTitle = null;
        IsPlaying = false;
        IsQueueOpen = false;
        SetPosition(0);
        Length = 0;
        _decks[0].Channel.ShowNowPlaying(null, false);
        MixChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Fades a voice to silence and lets its file go; anything asked of it meanwhile takes its place.</summary>
    void FadeOut(Voice voice, TimeSpan over)
    {
        var load = ++voice.Load;
        _fades.To(voice.Channel, 0, over, () =>
        {
            if (voice.Load == load) Release(voice);
        });
    }

    /// <summary>Stops a voice at once and lets go of its file.</summary>
    void Release(Voice voice)
    {
        ++voice.Load;
        _fades.Cancel(voice.Channel);
        voice.Channel.Close();
        voice.File?.Dispose();
        voice.File = null;
        voice.Token = 0;
    }

    void Seek(TimeSpan to)
    {
        if (_decks[_front] is { } deck && deck.Token == _musicLoad) deck.Channel.Position = to;
        SetPosition(to.TotalSeconds);
    }

    void SetPosition(double seconds)
    {
        _ticking = true;
        try
        {
            Position = seconds;
        }
        finally
        {
            _ticking = false;
        }
    }

    void Tick()
    {
        var deck = _decks[_front];
        if (!IsPlaying || deck.Token != _musicLoad) return;
        SetPosition(deck.Channel.Position.TotalSeconds);
        if (Length <= 0 && deck.Channel.Duration is { } duration && duration > TimeSpan.Zero) Length = duration.TotalSeconds;
    }

    // A deck playing the track before, as the next opens or as it fades out, has nothing to say when it ends.
    Task OnDeckEndedAsync(Voice deck) => deck.Token == _musicLoad && deck.File is not null ? StepAsync(ended: true) : Task.CompletedTask;

    async Task OnDeckFailedAsync(Voice deck, string message)
    {
        if (deck.Token != _musicLoad || deck.File is null) return;
        Problem = message;
        if (_order.HasNext) await StepAsync(ended: true);
        else
        {
            _clock.Stop();
            IsPlaying = false;
            ShowNowPlaying();
            MixChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    Task OnKeyAsync(MediaKey key) => key switch
    {
        MediaKey.PlayPause => PlayPause(),
        MediaKey.Play when !IsPlaying => PlayPause(),
        MediaKey.Pause when IsPlaying => PlayPause(),
        MediaKey.Next => Next(),
        MediaKey.Previous => Previous(),
        MediaKey.Stop => StopAsync(),
        _ => Task.CompletedTask,
    };

    Task StopAsync()
    {
        StopMusic(SoundMix.Touch);
        return Task.CompletedTask;
    }

    void ShowNowPlaying()
    {
        var controls = _decks[0].Channel;
        if (Current is not { } track)
        {
            controls.ShowNowPlaying(null, false);
            return;
        }
        var cover = track.Cover is { } name ? Path.Combine(_paths.Covers, name) : null;
        controls.ShowNowPlaying(new NowPlaying(track.Title, track.Artist, track.Album, cover, CanGoBack, CanGoNext)
        {
            Position = Playhead,
            Duration = Length > 0 ? TimeSpan.FromSeconds(Length) : null,
        }, IsPlaying);
    }

    public void Dispose()
    {
        _clock.Stop();
        _fades.Stop();
        foreach (var voice in _decks.Concat(_loopVoices.Values).Concat(_spare).Concat(_shots.OfType<Voice>()))
        {
            voice.Channel.Close();
            voice.File?.Dispose();
            voice.File = null;
            voice.Channel.Dispose();
        }
    }
}
