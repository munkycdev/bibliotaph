using Bibliotaph.Api.Contracts;
using Bibliotaph.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Bibliotaph.Web.Services;

/// <summary>A sound a binder asks for: a card's track or album, the file to play from in an album, and how loud, from 0 to 100.</summary>
public readonly record struct SoundCue(long EntryId, long? DocumentId, double Volume = 100);

/// <summary>A sound looping as ambience: its track, the card it is read through, the layer it plays on, and its own volume.</summary>
public sealed class PlayerLoop(PlayerTrack track, long entryId, string layer, double volume)
{
    public PlayerTrack Track { get; } = track;

    public long EntryId { get; } = entryId;

    internal string Layer { get; } = layer;

    /// <summary>From 0 to 100.</summary>
    public double Volume { get; internal set; } = Math.Clamp(volume, 0, 100);

    /// <summary>Its file has opened, so it can sound.</summary>
    internal bool IsOpen { get; set; }
}

/// <summary>
/// The player, as the Windows app's: a queue of music (an album, a track, a binder's songs) with repeat and shuffle, up
/// to three sounds looping as ambience under it, each at its own volume, and sounds played once over everything. A
/// change of music the user makes cross-fades; a track that ends goes straight into the next. It lives with the page,
/// so it plays on as pages change; the bar at the foot of the work area shows it. Each track's bytes come through the
/// reader's cache from the user's storage, never through the server. <see cref="SoundMix"/> holds the rules it shares
/// with the desktop apps.
/// </summary>
public sealed class Player(ReaderClient api, IJSRuntime js, NavigationManager navigation) : IAsyncDisposable
{
    /// <summary>Previous goes back a track this early in one; later it starts this one again, as players do.</summary>
    const double RestartAfterSeconds = 3;

    /// <summary>A loop's volume when nothing says otherwise: under the music.</summary>
    const double LoopVolume = 50;

    /// <summary>The two layers the music plays on: one holds the track, the other the one fading out or coming in.</summary>
    static readonly string[] Decks = ["music0", "music1"];

    readonly PlayOrder _order = new();
    readonly SoundMix _mix = new();
    readonly List<PlayerLoop> _loops = [];
    readonly Stack<string> _freeLoopLayers = new();
    readonly bool[] _open = new bool[2];
    List<PlayerTrack> _queue = [];
    IJSObjectReference? _module;
    DotNetObjectReference<Player>? _self;
    /// <summary>The card each track in the queue is read through: one album's, or a binder's several.</summary>
    List<long> _entries = [];
    /// <summary>How loud each track in the queue plays against the music's volume, from 0 to 1: a binder's own volume for it.</summary>
    List<double> _levels = [];
    Task? _ready;
    int _load;
    int _front;
    int _loopLayers;
    bool _opening;
    DateTimeOffset _fadeEnds;

    public event Action? Changed;

    /// <summary>What sounds changed: the track playing, whether it plays, or the loops. A binder marks its items by it.</summary>
    public event Action? MixChanged;

    public IReadOnlyList<PlayerTrack> Queue => _queue;

    /// <summary>The album's title, or null for a track of its own.</summary>
    public string? QueueTitle { get; private set; }

    public PlayerTrack? Current => _order.Current is { } at && at < _queue.Count ? _queue[at] : null;

    public bool IsPlaying { get; private set; }

    /// <summary>Where the track is, and how long it plays, in seconds.</summary>
    public double Position { get; private set; }

    public double Length { get; private set; }

    public RepeatMode Repeat => _order.Repeat;

    public bool Shuffle => _order.Shuffle;

    public bool CanGoNext => _order.HasNext;

    public double Volume { get; private set; } = 80;

    /// <summary>The sounds looping as ambience, in the order they started.</summary>
    public IReadOnlyList<PlayerLoop> Loops => _loops;

    public bool HasLoops => _loops.Count > 0;

    /// <summary>False while the loops are paused together.</summary>
    public bool AreLoopsPlaying { get; private set; }

    public bool IsLoopsOpen { get; set; }

    /// <summary>"Ambience · 2".</summary>
    public string LoopsLabel => $"Ambience · {_loops.Count}";

    public string LoopsPlayPauseLabel => AreLoopsPlaying ? "Pause ambience" : "Play ambience";

    /// <summary>Why the last track didn't play, for a moment in the bar.</summary>
    public string? Problem { get; private set; }

    public bool IsQueueOpen { get; set; }

    public bool IsShowing => Current is not null || HasLoops;

    public string RepeatLabel => Repeat switch
    {
        RepeatMode.All => "Repeat all",
        RepeatMode.One => "Repeat this track",
        _ => "Repeat off",
    };

    public string ShuffleLabel => Shuffle ? "Shuffle on" : "Shuffle off";

    /// <summary>How long one sound takes to give way to the next when the user changes it, in seconds; 0 for a cut. Kept in this browser.</summary>
    public int CrossFadeSeconds => (int)_mix.CrossFade.TotalSeconds;

    static double Touch => SoundMix.Touch.TotalSeconds;

    /// <summary>How long a sound takes to come or go: the cross-fade, and never less than a touch.</summary>
    double Fade => Math.Max(_mix.CrossFade.TotalSeconds, Touch);

    double MusicLevel => Volume / 100 * (_order.Current is { } at && at < _levels.Count ? _levels[at] : 1);

    /// <summary>"Artist · Album" under the title, whichever it has.</summary>
    public string Byline(PlayerTrack track) => string.Join(" · ", new[] { track.Artist, QueueTitle }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>The cross-fade length this browser keeps is read once, before the first sound.</summary>
    public Task ReadyAsync() => _ready ??= ReadSettingsAsync();

    async Task ReadSettingsAsync() => _mix.CrossFade = SoundMix.CrossFadeFrom(await AskAsync<string?>("crossFade"));

    public async Task SetCrossFadeAsync(int seconds)
    {
        await ReadyAsync();
        _mix.CrossFade = TimeSpan.FromSeconds(seconds);
        await CallAsync("setCrossFade", CrossFadeSeconds);
        Changed?.Invoke();
    }

    /// <summary>
    /// Whether a card's sound is sounding now in a role: the music playing (the track <paramref name="documentId"/>,
    /// or any track of the album without one), or one of the loops.
    /// </summary>
    public bool IsSounding(long entryId, long? documentId, SoundRole role) => role switch
    {
        SoundRole.Music => IsPlaying && IsCurrent(entryId, documentId),
        SoundRole.Ambience => documentId is { } id && _mix.IsLooping(id),
        _ => false,
    };

    /// <summary>Whether the track in the player, playing or paused, is this card's: the track itself, or any track of an album.</summary>
    public bool IsCurrent(long entryId, long? documentId) =>
        Current is { } track && (documentId is { } id ? track.DocumentId == id : EntryOf(_order.Current) == entryId);

    /// <summary>Plays a card: an album from <paramref name="documentId"/> (else its first track), or the card's track.</summary>
    public async Task PlayAsync(long entryId, long? documentId = null)
    {
        await ReadyAsync();
        if (await TracksAsync(entryId, documentId) is not { } tracks) return;
        _queue = [.. tracks.Tracks];
        _entries = [.. tracks.Tracks.Select(_ => entryId)];
        _levels = [.. tracks.Tracks.Select(_ => 1.0)];
        QueueTitle = tracks.Title;
        _order.Start(_queue.Count, tracks.Start);
        await LoadAsync(play: true, byHand: true);
    }

    /// <summary>
    /// A binder's music as one queue, so Next and Previous step through its songs: each item's track, or its album's
    /// tracks, in the binder's order and each at its item's volume, playing from the item at <paramref name="startAt"/>.
    /// </summary>
    public async Task PlayAsync(IReadOnlyList<SoundCue> items, string? title, int startAt)
    {
        await ReadyAsync();
        if (await TracksAsync(items) is not { } found) return;
        var queue = new List<PlayerTrack>();
        var entries = new List<long>();
        var levels = new List<double>();
        long? first = null;
        for (var i = 0; i < found.Length; i++)
        {
            if (i == startAt && found[i].Tracks is { Count: > 0 } starting) first = starting[Math.Clamp(found[i].Start, 0, starting.Count - 1)].DocumentId;
            // A song in the binder twice plays once, where it first comes.
            foreach (var track in found[i].Tracks.Where(t => queue.TrueForAll(q => q.DocumentId != t.DocumentId)))
            {
                queue.Add(track);
                entries.Add(found[i].EntryId);
                levels.Add(Math.Clamp(items[i].Volume, 0, 100) / 100);
            }
        }
        if (queue.Count == 0) return;
        _queue = queue;
        _entries = entries;
        _levels = levels;
        QueueTitle = title;
        _order.Start(_queue.Count, Math.Max(0, queue.FindIndex(t => t.DocumentId == first)));
        await LoadAsync(play: true, byHand: true);
    }

    /// <summary>A card's track or album: a file in an album on a card of its own plays from that file, in its album.</summary>
    public Task PlayAsync(BookCard card) => PlayAsync(card.EntryId, PlayedFrom(card));

    /// <summary>The file a card plays from: a file in an album on a card of its own plays from that file; any other card from its start.</summary>
    public static long? PlayedFrom(BookCard card) =>
        card.Id != card.EntryId.ToString(System.Globalization.CultureInfo.InvariantCulture) && card.DocumentId > 0 ? card.DocumentId : null;

    /// <summary>
    /// Loops a card's track as ambience while the music plays on, fading it in. At three loops the one that has played
    /// longest makes way. One already looping only moves to <paramref name="volume"/>, when that is given.
    /// </summary>
    public async Task LoopAsync(long entryId, long? documentId, double? volume = null)
    {
        await ReadyAsync();
        if (await TracksAsync(entryId, documentId) is { Tracks.Count: > 0 } tracks)
            await LoopAsAmbienceAsync(entryId, tracks.Tracks[Math.Clamp(tracks.Start, 0, tracks.Tracks.Count - 1)], volume);
    }

    async Task LoopAsAmbienceAsync(long entryId, PlayerTrack track, double? volume = null)
    {
        var change = _mix.AddLoop(track.DocumentId);
        if (!change.Started)
        {
            if (volume is { } level && Looping(track.DocumentId) is { } playing) await SetLoopVolumeAsync(playing, level);
            return;
        }
        var made = false;
        if (change.Replaced is { } replaced && Looping(replaced) is { } old)
        {
            Problem = $"{old.Track.Title} made way for {track.Title}: {SoundMix.MaxLoops} loops play at once.";
            made = true;
            await EndLoopAsync(old, Fade);
        }
        await ResumeLoopsAsync();
        if (await StartLoopAsync(entryId, track, volume ?? LoopVolume) && !made) Problem = null;
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    /// <summary>Fades a loop out and takes it off the list.</summary>
    public async Task StopLoopAsync(PlayerLoop loop)
    {
        if (!_loops.Contains(loop)) return;
        _mix.RemoveLoop(loop.Track.DocumentId);
        await EndLoopAsync(loop, Fade);
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    /// <summary>Fades out the loop of a track, if it is one of the loops.</summary>
    public Task StopLoopAsync(long documentId) => Looping(documentId) is { } loop ? StopLoopAsync(loop) : Task.CompletedTask;

    public async Task SetLoopVolumeAsync(PlayerLoop loop, double value, double? over = null)
    {
        loop.Volume = Math.Clamp(value, 0, 100);
        if (loop.IsOpen && AreLoopsPlaying) await CallAsync("fade", loop.Layer, loop.Volume / 100, over ?? 0.05, null);
        Changed?.Invoke();
    }

    /// <summary>Pauses every loop together, or plays them again.</summary>
    public async Task ToggleLoopsAsync()
    {
        if (!HasLoops) return;
        if (!AreLoopsPlaying) await ResumeLoopsAsync();
        else
        {
            AreLoopsPlaying = false;
            foreach (var loop in _loops.Where(l => l.IsOpen)) await CallAsync("fade", loop.Layer, 0, Touch, "pause");
        }
        Changed?.Invoke();
    }

    /// <summary>Plays a card's track once over everything else, at <paramref name="level"/> from 0 to 1. A third at once cuts the oldest short.</summary>
    public async Task PlayOnceAsync(long entryId, long? documentId, double level = 1)
    {
        await ReadyAsync();
        if (await TracksAsync(entryId, documentId) is not { Tracks.Count: > 0 } tracks) return;
        var track = tracks.Tracks[Math.Clamp(tracks.Start, 0, tracks.Tracks.Count - 1)];
        var voice = _mix.TakeVoice();
        var layer = OneShot(voice);
        var problem = track.Problem ?? await AskAsync<string?>("open", layer, Options(entryId, track), false);
        if (problem == "moved on") return;
        if (problem is null && await AskAsync<bool>("play", layer, Math.Clamp(level, 0, 1), 0)) return;
        _mix.FreeVoice(voice);
        await CallAsync("close", layer);
        if (problem is null) return;
        Problem = problem;
        Changed?.Invoke();
    }

    /// <summary>
    /// A change of scene, as a binder's section asks for: the music cross-fades to these, or fades out when there are
    /// none, and the loops become these, each at its volume. A loop in both scenes keeps playing and only moves to its
    /// new volume.
    /// </summary>
    public async Task PlaySceneAsync(IReadOnlyList<SoundCue> music, string? title, IReadOnlyList<SoundCue> loops)
    {
        await ReadyAsync();
        if (await TracksAsync(loops) is not { } found) return;
        var wanted = new List<(long EntryId, PlayerTrack Track, double Volume)>();
        for (var i = 0; i < found.Length; i++)
        {
            if (found[i].Tracks is not { Count: > 0 } tracks) continue;
            var track = tracks[Math.Clamp(found[i].Start, 0, tracks.Count - 1)];
            if (wanted.TrueForAll(w => w.Track.DocumentId != track.DocumentId)) wanted.Add((found[i].EntryId, track, loops[i].Volume));
        }
        var change = _mix.Scene([.. wanted.Select(w => w.Track.DocumentId)]);
        foreach (var gone in change.Stop)
            if (Looping(gone) is { } loop) await EndLoopAsync(loop, Fade);
        foreach (var kept in change.Stay)
            if (Looping(kept) is { } loop && wanted.Find(w => w.Track.DocumentId == kept) is var scene && Math.Abs(loop.Volume - scene.Volume) >= 0.5)
                await SetLoopVolumeAsync(loop, scene.Volume, Fade);
        if (change.Stay.Count + change.Start.Count > 0) await ResumeLoopsAsync();
        var starting = change.Start.Select(id => wanted.Find(w => w.Track.DocumentId == id)).Select(w => StartLoopAsync(w.EntryId, w.Track, w.Volume)).ToList();
        if (music.Count > 0) await PlayAsync(music, title, 0);
        else await StopMusicAsync(Fade);
        await Task.WhenAll(starting);
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    public async Task PlayPauseAsync()
    {
        if (Current is null) return;
        var deck = Decks[_front];
        if (IsPlaying)
        {
            IsPlaying = false;
            if (_open[_front]) await CallAsync("fade", deck, 0, Touch, "pause");
        }
        // Still opening: it plays once it has opened.
        else if (_opening) IsPlaying = true;
        // The queue ended and waits at its first track, which isn't loaded.
        else if (!_open[_front])
        {
            await LoadAsync(play: true, byHand: true);
            return;
        }
        else IsPlaying = await AskAsync<bool>("play", deck, MusicLevel, Touch);
        await ShowNowPlayingAsync();
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    public Task NextAsync() => StepAsync(ended: false);

    public async Task PreviousAsync()
    {
        if (Current is null) return;
        if (await AskAsync<double>("where") > RestartAfterSeconds || _order.Previous() is null)
        {
            await CallAsync("restart");
            Position = 0;
            Changed?.Invoke();
            return;
        }
        await LoadAsync(play: true, byHand: true);
    }

    public async Task PlayTrackAsync(int index)
    {
        IsQueueOpen = false;
        _order.Jump(index);
        await LoadAsync(play: true, byHand: true);
    }

    public async Task SeekAsync(double seconds)
    {
        Position = seconds;
        await CallAsync("seek", seconds);
    }

    public void CycleRepeat()
    {
        _order.Repeat = Repeat switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off,
        };
        Changed?.Invoke();
    }

    public void ToggleShuffle()
    {
        _order.SetShuffle(!Shuffle);
        Changed?.Invoke();
    }

    public async Task SetVolumeAsync(double value)
    {
        Volume = Math.Clamp(value, 0, 100);
        // Part-way through a fade the volume joins it gently rather than jumping to where the fade was going.
        if (IsPlaying && _open[_front] && !_opening) await CallAsync("fade", Decks[_front], MusicLevel, DateTimeOffset.UtcNow < _fadeEnds ? Touch : 0.05, null);
    }

    /// <summary>
    /// Moves the track playing to the loops, to go round under whatever plays next, and the music goes on to the next
    /// track, if there is one.
    /// </summary>
    public async Task LoopCurrentAsAmbienceAsync()
    {
        if (Current is not { } track) return;
        var entry = EntryOf(_order.Current);
        if (_queue.Count > 1) await StepAsync(ended: false);
        else await StopMusicAsync(Touch);
        await LoopAsAmbienceAsync(entry, track);
    }

    /// <summary>
    /// Fade out everything: the music, every loop and any one-shot go to silence together. The queue stays where it
    /// is, so Play brings the music back.
    /// </summary>
    public async Task FadeOutEverythingAsync()
    {
        var over = Fade;
        if (IsPlaying && _open[_front]) await CallAsync("fade", Decks[_front], 0, over, "pause");
        IsPlaying = false;
        _mix.ClearLoops();
        foreach (var loop in _loops.ToList()) await EndLoopAsync(loop, over);
        IsLoopsOpen = false;
        for (var voice = 0; voice < SoundMix.MaxOneShots; voice++) await CallAsync("fade", OneShot(voice), 0, over, "close");
        _mix.FreeVoices();
        await ShowNowPlayingAsync();
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    /// <summary>Stops the music, the loops and any one-shot and puts the bar away.</summary>
    public async Task CloseAsync()
    {
        await StopMusicAsync(Touch);
        _mix.ClearLoops();
        foreach (var loop in _loops.ToList()) await EndLoopAsync(loop, Touch);
        IsLoopsOpen = false;
        for (var voice = 0; voice < SoundMix.MaxOneShots; voice++) await CallAsync("close", OneShot(voice));
        _mix.FreeVoices();
        Problem = null;
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    async Task StepAsync(bool ended)
    {
        if (Current is null) return;
        if (ended && Repeat == RepeatMode.One)
        {
            await CallAsync("restart");
            IsPlaying = await AskAsync<bool>("play", Decks[_front], MusicLevel, 0);
            return;
        }
        // The end of the queue: it waits at its first track, as the album was before it started.
        await LoadAsync(play: _order.Next(ended) is not null, byHand: !ended);
    }

    /// <summary>
    /// Opens the track the play order is at, and plays it unless <paramref name="play"/> is false. A change made
    /// <paramref name="byHand"/> while music sounds cross-fades: the track opens on the other layer while the one before
    /// plays on, and they change places as it starts. Otherwise the track before stops and this one starts.
    /// </summary>
    async Task LoadAsync(bool play, bool byHand, int skipped = 0)
    {
        if (Current is not { } track) return;
        var over = play ? _mix.MusicChange(byHand, IsPlaying && _open[_front]).TotalSeconds : 0;
        var crossing = over > 0;
        var load = ++_load;
        var leaving = _front;
        var onto = crossing ? 1 - _front : _front;
        // The layer the track goes on is emptied; without a cross-fade, so is the other.
        await CallAsync("close", Decks[onto]);
        _open[onto] = false;
        if (!crossing)
        {
            await CallAsync("close", Decks[1 - onto]);
            _open[1 - onto] = false;
        }
        Position = 0;
        Length = (track.DurationMs ?? 0) / 1000.0;
        IsPlaying = play;
        _opening = play;
        IsQueueOpen = IsQueueOpen && play;
        Changed?.Invoke();
        MixChanged?.Invoke();
        if (!play)
        {
            await ShowNowPlayingAsync();
            return;
        }
        var problem = track.Problem ?? await AskAsync<string?>("open", Decks[onto], Options(EntryOf(_order.Current), track), false);
        if (load != _load || problem == "moved on") return;
        if (problem is not null)
        {
            Problem = problem;
            // One track that won't play shouldn't stop an album; a queue where none will stops.
            if (skipped + 1 < _order.Count && _order.Next(ended: false) is not null) await LoadAsync(play: true, byHand, skipped + 1);
            else
            {
                foreach (var deck in Decks) await CallAsync("close", deck);
                _open[0] = _open[1] = false;
                IsPlaying = false;
                _opening = false;
                await ShowNowPlayingAsync();
                Changed?.Invoke();
                MixChanged?.Invoke();
            }
            return;
        }
        Problem = null;
        _open[onto] = true;
        if (crossing)
        {
            await CallAsync("fade", Decks[leaving], 0, over, "close");
            _open[leaving] = false;
        }
        _front = onto;
        await CallAsync("setFront", Decks[onto]);
        _opening = false;
        // Paused while it was opening: it waits, loaded, for Play.
        if (IsPlaying)
        {
            // A track that follows another by itself starts as it was recorded; one the user asked for fades in.
            var fadeIn = crossing ? over : byHand ? Touch : 0;
            _fadeEnds = DateTimeOffset.UtcNow.AddSeconds(fadeIn);
            IsPlaying = await AskAsync<bool>("play", Decks[onto], MusicLevel, fadeIn);
        }
        await ShowNowPlayingAsync();
        Changed?.Invoke();
        MixChanged?.Invoke();
    }

    /// <summary>Empties the queue, the music fading out over <paramref name="seconds"/>.</summary>
    async Task StopMusicAsync(double seconds)
    {
        ++_load;
        _opening = false;
        if (IsPlaying && _open[_front] && seconds > 0) await CallAsync("fade", Decks[_front], 0, seconds, "close");
        else await CallAsync("close", Decks[_front]);
        await CallAsync("close", Decks[1 - _front]);
        _open[0] = _open[1] = false;
        _queue = [];
        _entries = [];
        _levels = [];
        _order.Clear();
        QueueTitle = null;
        IsPlaying = false;
        Position = 0;
        Length = 0;
        await ShowNowPlayingAsync();
        MixChanged?.Invoke();
    }

    /// <summary>
    /// Starts a loop the mix has already counted in: on the list at once, sounding once its file opens. False when it
    /// couldn't be played, or was stopped before it could.
    /// </summary>
    async Task<bool> StartLoopAsync(long entryId, PlayerTrack track, double volume)
    {
        var loop = new PlayerLoop(track, entryId, _freeLoopLayers.Count > 0 ? _freeLoopLayers.Pop() : $"loop{_loopLayers++}", volume);
        _loops.Add(loop);
        Changed?.Invoke();
        MixChanged?.Invoke();
        var problem = track.Problem ?? await AskAsync<string?>("open", loop.Layer, Options(entryId, track), true);
        if (!_loops.Contains(loop)) return false;
        if (problem is not null)
        {
            _mix.RemoveLoop(track.DocumentId);
            await EndLoopAsync(loop, 0);
            if (problem != "moved on") Problem = problem;
            Changed?.Invoke();
            MixChanged?.Invoke();
            return false;
        }
        loop.IsOpen = true;
        // The browser wanted a click first: the loops wait, and the bar shows Play ambience.
        if (AreLoopsPlaying && !await AskAsync<bool>("play", loop.Layer, loop.Volume / 100, Fade)) AreLoopsPlaying = false;
        return true;
    }

    /// <summary>Takes a loop off the list and fades it out; its layer waits for the next loop once it is silent.</summary>
    async Task EndLoopAsync(PlayerLoop loop, double seconds)
    {
        _loops.Remove(loop);
        if (_loops.Count == 0)
        {
            AreLoopsPlaying = false;
            IsLoopsOpen = false;
        }
        if (seconds <= 0 || !loop.IsOpen)
        {
            await CallAsync("close", loop.Layer);
            _freeLoopLayers.Push(loop.Layer);
            return;
        }
        await CallAsync("fade", loop.Layer, 0, seconds, "close");
        _ = FreeLaterAsync(loop.Layer, seconds);
    }

    async Task FreeLaterAsync(string layer, double seconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds + 0.3));
        _freeLoopLayers.Push(layer);
    }

    async Task ResumeLoopsAsync()
    {
        if (AreLoopsPlaying) return;
        AreLoopsPlaying = true;
        foreach (var loop in _loops.Where(l => l.IsOpen).ToList())
            if (!await AskAsync<bool>("play", loop.Layer, loop.Volume / 100, Touch)) AreLoopsPlaying = false;
    }

    PlayerLoop? Looping(long documentId) => _loops.Find(l => l.Track.DocumentId == documentId);

    static string OneShot(int voice) => $"once{voice.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    async Task<PlayerTracks?> TracksAsync(long entryId, long? documentId)
    {
        try
        {
            return await api.TracksAsync(entryId, documentId);
        }
        catch (Exception e) when (e is ApiProblemException or HttpRequestException)
        {
            Problem = "That couldn't be played: your library didn't answer.";
            Changed?.Invoke();
            return null;
        }
    }

    async Task<PlayerTracks[]?> TracksAsync(IReadOnlyList<SoundCue> items)
    {
        try
        {
            return await Task.WhenAll(items.Select(i => api.TracksAsync(i.EntryId, i.DocumentId)));
        }
        catch (Exception e) when (e is ApiProblemException or HttpRequestException)
        {
            Problem = "That couldn't be played: your library didn't answer.";
            Changed?.Invoke();
            return null;
        }
    }

    long EntryOf(int? at) => at is { } i && i < _entries.Count ? _entries[i] : 0;

    static object Options(long entryId, PlayerTrack track) => new
    {
        key = track.ContentHash, size = track.Size, mediaType = track.MediaType, title = track.Title, entryId, documentId = track.DocumentId,
    };

    async Task ShowNowPlayingAsync()
    {
        if (Current is not { } track)
        {
            await CallAsync("nowPlaying", null, false);
            return;
        }
        var cover = track.Cover is { } name ? navigation.ToAbsoluteUri($"api/library/covers/{Uri.EscapeDataString(name)}").ToString() : null;
        await CallAsync("nowPlaying", new { title = track.Title, artist = track.Artist, album = QueueTitle, cover, canGoNext = CanGoNext }, IsPlaying);
    }

    async Task<IJSObjectReference?> ModuleAsync()
    {
        if (_module is not null) return _module;
        try
        {
            _module = await js.InvokeAsync<IJSObjectReference>("import", "./js/player.js");
            _self = DotNetObjectReference.Create(this);
            await _module.InvokeVoidAsync("init", _self);
        }
        catch (Exception e) when (e is JSException or JSDisconnectedException)
        {
            _module = null;
        }
        return _module;
    }

    /// <summary>The sound, told to do something; nothing when the page is going.</summary>
    async Task CallAsync(string name, params object?[] args)
    {
        if (await ModuleAsync() is not { } module) return;
        try
        {
            await module.InvokeVoidAsync(name, args);
        }
        catch (Exception e) when (e is JSException or JSDisconnectedException)
        {
            // The page went as the call was made; there's nothing left to tell.
        }
    }

    async Task<T?> AskAsync<T>(string name, params object?[] args)
    {
        if (await ModuleAsync() is not { } module) return default;
        try
        {
            return await module.InvokeAsync<T>(name, args);
        }
        catch (Exception e) when (e is JSException or JSDisconnectedException)
        {
            return default;
        }
    }

    [JSInvokable]
    public async Task Ended(string layer)
    {
        if (OneShotVoice(layer) is { } voice)
        {
            _mix.FreeVoice(voice);
            await CallAsync("close", layer);
        }
        // A track ending as the next is already coming in over it has nothing to step to.
        else if (layer == Decks[_front] && _open[_front] && !_opening) await StepAsync(ended: true);
    }

    [JSInvokable]
    public async Task Failed(string layer, string message)
    {
        if (OneShotVoice(layer) is { } voice)
        {
            _mix.FreeVoice(voice);
            await CallAsync("close", layer);
        }
        else if (_loops.Find(l => l.Layer == layer) is { } loop)
        {
            _mix.RemoveLoop(loop.Track.DocumentId);
            await EndLoopAsync(loop, 0);
            MixChanged?.Invoke();
        }
        else if (layer != Decks[_front] || _opening) return;
        else if (_order.HasNext)
        {
            Problem = message;
            await StepAsync(ended: false);
            return;
        }
        else
        {
            IsPlaying = false;
            MixChanged?.Invoke();
        }
        Problem = message;
        Changed?.Invoke();
    }

    static int? OneShotVoice(string layer) =>
        layer.StartsWith("once", StringComparison.Ordinal) && int.TryParse(layer.AsSpan(4), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var voice) ? voice : null;

    [JSInvokable]
    public void Tick(double position, double duration)
    {
        // While the next track opens the bar already shows it, at its start; the one fading out no longer says where it is.
        if (_opening) return;
        Position = position;
        if (duration > 0) Length = duration;
        Changed?.Invoke();
    }

    [JSInvokable]
    public Task Key(string key) => key switch
    {
        "play" when !IsPlaying => PlayPauseAsync(),
        "pause" when IsPlaying => PlayPauseAsync(),
        "next" => NextAsync(),
        "previous" => PreviousAsync(),
        "stop" => CloseAsync(),
        _ => Task.CompletedTask,
    };

    /// <summary>A track's link now, for the cache to read its bytes; asked for again whenever the last one has expired.</summary>
    [JSInvokable]
    public async Task<string?> Link(long documentId)
    {
        try
        {
            return (await api.ReaderLinkAsync(documentId)).Url;
        }
        catch (Exception e) when (e is ApiProblemException or HttpRequestException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is { } module)
        {
            await CallAsync("closeAll");
            try
            {
                await module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
                // The page is going.
            }
        }
        _self?.Dispose();
    }
}
