namespace Bibliotaph.Core;

/// <summary>How a sound plays: in the music's queue, as a loop under it, or once over everything.</summary>
public enum SoundRole { Music, Ambience, OneShot }

/// <summary>The role a track plays in when nobody has chosen one, and the roles' names.</summary>
public static class SoundRoles
{
    /// <summary>A track with no type that is shorter than this is taken for a sound effect.</summary>
    public static readonly TimeSpan ShortSound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The role chosen for it, else the one its type gives it ("Ambience" loops, "Sound effect" plays once), else by
    /// its length: a few seconds is an effect, anything longer music.
    /// </summary>
    public static SoundRole For(string? type, TimeSpan? length, SoundRole? chosen = null)
    {
        if (chosen is { } role) return role;
        var named = type?.Trim() ?? "";
        if (named.Equals("Ambience", StringComparison.OrdinalIgnoreCase)) return SoundRole.Ambience;
        if (named.Equals("Sound effect", StringComparison.OrdinalIgnoreCase)) return SoundRole.OneShot;
        if (named.Equals("Music", StringComparison.OrdinalIgnoreCase)) return SoundRole.Music;
        return length is { } known && known > TimeSpan.Zero && known < ShortSound ? SoundRole.OneShot : SoundRole.Music;
    }

    public static string Name(SoundRole role) => role switch
    {
        SoundRole.Ambience => "Ambience",
        SoundRole.OneShot => "One-shot",
        _ => "Music",
    };

    /// <summary>What an item's own button does, for its tooltip.</summary>
    public static string Action(SoundRole role, bool playing) => role switch
    {
        SoundRole.Ambience => playing ? "Fade out this loop" : "Loop as ambience",
        SoundRole.OneShot => "Play once over everything",
        _ => playing ? "Pause the music" : "Play as music",
    };

    /// <summary>A stored volume as a level from 0 to 1; none stored is as loud as the file is.</summary>
    public static double Level(int? volume) => Math.Clamp(volume ?? 100, 0, 100) / 100.0;
}

/// <summary>What starting a loop did: nothing if it was already playing, and the loop it took the place of at the limit.</summary>
public readonly record struct LoopChange(bool Started, long? Replaced);

/// <summary>A change of scene for the loops: those in both scenes stay, the rest stop, and the new ones start.</summary>
public sealed record SceneChange(IReadOnlyList<long> Stay, IReadOnlyList<long> Stop, IReadOnlyList<long> Start);

/// <summary>
/// The rules of the player's mix, with no sound in them, so the Windows, Mac and web players fade and layer alike: how
/// long a change of music takes, which loops play (a few at once, the one playing longest making way for a new one),
/// what a change of scene keeps, and which voice a one-shot gets. Loops are known by their track.
/// </summary>
public sealed class SoundMix
{
    /// <summary>How many ambience loops play at once.</summary>
    public const int MaxLoops = 3;

    /// <summary>How many one-shots play over each other.</summary>
    public const int MaxOneShots = 2;

    /// <summary>The choices Settings offers for the cross-fade, in seconds; 0 is a cut.</summary>
    public static readonly IReadOnlyList<int> CrossFadeChoices = [0, 1, 3, 5, 10];

    /// <summary>Play, pause and stop fade this long, so nothing clicks or cuts.</summary>
    public static readonly TimeSpan Touch = TimeSpan.FromMilliseconds(300);

    public static readonly TimeSpan DefaultCrossFade = TimeSpan.FromSeconds(3);

    static readonly TimeSpan LongestCrossFade = TimeSpan.FromSeconds(10);

    readonly List<long> _loops = [];
    readonly long[] _voices = new long[MaxOneShots];
    long _fired;

    /// <summary>How long one sound takes to give way to the next when the user changes it; zero cuts.</summary>
    public TimeSpan CrossFade
    {
        get;
        set => field = value < TimeSpan.Zero ? TimeSpan.Zero : value > LongestCrossFade ? LongestCrossFade : value;
    } = DefaultCrossFade;

    /// <summary>A cross-fade length from a saved setting; the default for one that isn't a number.</summary>
    public static TimeSpan CrossFadeFrom(string? seconds) =>
        int.TryParse(seconds, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? TimeSpan.FromSeconds(Math.Clamp(value, 0, (int)LongestCrossFade.TotalSeconds)) : DefaultCrossFade;

    /// <summary>
    /// How long the music takes to change. A change the user made while music is sounding cross-fades; a track that
    /// ended by itself goes straight into the next, as its album was recorded, and with nothing sounding there is
    /// nothing to fade from.
    /// </summary>
    public TimeSpan MusicChange(bool byHand, bool sounding) => byHand && sounding ? CrossFade : TimeSpan.Zero;

    /// <summary>The loops playing, the one that has played longest first.</summary>
    public IReadOnlyList<long> Loops => _loops;

    public bool IsLooping(long track) => _loops.Contains(track);

    /// <summary>Starts a loop. At the limit the one that has played longest makes way for it.</summary>
    public LoopChange AddLoop(long track)
    {
        if (_loops.Contains(track)) return new LoopChange(false, null);
        long? replaced = null;
        if (_loops.Count >= MaxLoops)
        {
            replaced = _loops[0];
            _loops.RemoveAt(0);
        }
        _loops.Add(track);
        return new LoopChange(true, replaced);
    }

    public bool RemoveLoop(long track) => _loops.Remove(track);

    /// <summary>
    /// The loops become a scene's: a loop in both keeps playing, without a break, and only a scene's first few are
    /// taken when it lists more than play at once.
    /// </summary>
    public SceneChange Scene(IReadOnlyList<long> tracks)
    {
        var wanted = tracks.Distinct().Take(MaxLoops).ToList();
        var stay = _loops.Where(wanted.Contains).ToList();
        var stop = _loops.Where(l => !wanted.Contains(l)).ToList();
        var start = wanted.Where(w => !_loops.Contains(w)).ToList();
        _loops.Clear();
        _loops.AddRange(stay);
        _loops.AddRange(start);
        return new SceneChange(stay, stop, start);
    }

    public void ClearLoops() => _loops.Clear();

    /// <summary>The voice a one-shot plays on: a free one, else the one that started longest ago, which it cuts short.</summary>
    public int TakeVoice()
    {
        var voice = 0;
        for (var i = 1; i < _voices.Length; i++)
            if (_voices[i] < _voices[voice]) voice = i;
        _voices[voice] = ++_fired;
        return voice;
    }

    /// <summary>A one-shot played to its end, or was stopped: its voice is free again.</summary>
    public void FreeVoice(int voice)
    {
        if (voice >= 0 && voice < _voices.Length) _voices[voice] = 0;
    }

    public void FreeVoices() => Array.Clear(_voices);
}
