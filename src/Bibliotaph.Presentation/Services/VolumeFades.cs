namespace Bibliotaph.Presentation.Services;

/// <summary>
/// Fades channels' volumes on the UI thread: each to a level over a time, a few dozen steps a second, which is as
/// smooth as the ear asks of a fade. The level at any moment comes from the clock, not from counting steps, so a busy
/// UI thread makes a fade coarser but never longer. A new fade of a channel takes the place of the one before, whose
/// ending is then not run.
/// </summary>
public sealed class VolumeFades
{
    static readonly TimeSpan Step = TimeSpan.FromMilliseconds(30);

    readonly TimeProvider _time;
    readonly UiTimer _timer;
    readonly List<Fade> _fades = [];

    public VolumeFades(IUiThread ui, TimeProvider time)
    {
        _time = time;
        _timer = new UiTimer(ui, time, Step, repeat: true, Tick, UiPriority.Normal);
    }

    /// <summary>
    /// Takes the channel from the volume it has to <paramref name="volume"/> over <paramref name="over"/>, then runs
    /// <paramref name="then"/>: at once, with no time to take.
    /// </summary>
    public void To(IAudioChannel channel, double volume, TimeSpan over, Action? then = null)
    {
        Cancel(channel);
        if (over <= TimeSpan.Zero)
        {
            channel.Volume = volume;
            then?.Invoke();
            return;
        }
        _fades.Add(new Fade(channel, channel.Volume, volume, _time.GetUtcNow(), over, then));
        _timer.Start();
    }

    /// <summary>Stops the channel's fade where it is; what was to follow it isn't run.</summary>
    public void Cancel(IAudioChannel channel) => _fades.RemoveAll(f => ReferenceEquals(f.Channel, channel));

    public bool IsFading(IAudioChannel channel) => _fades.Exists(f => ReferenceEquals(f.Channel, channel));

    public void Stop()
    {
        _fades.Clear();
        _timer.Stop();
    }

    void Tick()
    {
        var now = _time.GetUtcNow();
        // An ending may start another fade, so the list is walked as it was when the tick came.
        foreach (var fade in _fades.ToArray())
        {
            if (!_fades.Contains(fade)) continue;
            var done = (now - fade.Started) / fade.Over;
            if (done < 1)
            {
                fade.Channel.Volume = fade.From + (fade.To - fade.From) * done;
                continue;
            }
            _fades.Remove(fade);
            fade.Channel.Volume = fade.To;
            fade.Then?.Invoke();
        }
        if (_fades.Count == 0) _timer.Stop();
    }

    sealed record Fade(IAudioChannel Channel, double From, double To, DateTimeOffset Started, TimeSpan Over, Action? Then);
}
