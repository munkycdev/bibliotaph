namespace Bibliotaph.Core.Tests;

public sealed class SoundMixTests
{
    [Theory]
    [InlineData("Music", 8, SoundRole.Music)]
    [InlineData("Ambience", 8, SoundRole.Ambience)]
    [InlineData("ambience", 600, SoundRole.Ambience)]
    [InlineData("Sound effect", 600, SoundRole.OneShot)]
    [InlineData(null, 8, SoundRole.OneShot)]
    [InlineData(null, 30, SoundRole.Music)]
    [InlineData("Adventure", 240, SoundRole.Music)]
    public void A_role_comes_from_the_type_then_from_the_length(string? type, int seconds, SoundRole expected) =>
        Assert.Equal(expected, SoundRoles.For(type, TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void A_track_of_unknown_length_and_type_is_music() => Assert.Equal(SoundRole.Music, SoundRoles.For(null, null));

    [Fact]
    public void A_chosen_role_wins_over_the_type() =>
        Assert.Equal(SoundRole.OneShot, SoundRoles.For("Ambience", TimeSpan.FromMinutes(5), SoundRole.OneShot));

    [Theory]
    [InlineData(null, 1.0)]
    [InlineData(40, 0.4)]
    [InlineData(250, 1.0)]
    [InlineData(-5, 0.0)]
    public void A_stored_volume_is_a_level_and_none_is_full(int? volume, double expected) => Assert.Equal(expected, SoundRoles.Level(volume));

    [Fact]
    public void Music_cross_fades_only_when_changed_by_hand_while_it_sounds()
    {
        var mix = new SoundMix();
        Assert.Equal(TimeSpan.FromSeconds(3), mix.MusicChange(byHand: true, sounding: true));
        Assert.Equal(TimeSpan.Zero, mix.MusicChange(byHand: false, sounding: true));
        Assert.Equal(TimeSpan.Zero, mix.MusicChange(byHand: true, sounding: false));
    }

    [Fact]
    public void The_cross_fade_stays_between_a_cut_and_ten_seconds()
    {
        var mix = new SoundMix { CrossFade = TimeSpan.FromSeconds(45) };
        Assert.Equal(TimeSpan.FromSeconds(10), mix.CrossFade);
        mix.CrossFade = TimeSpan.FromSeconds(-1);
        Assert.Equal(TimeSpan.Zero, mix.CrossFade);
        Assert.Equal(TimeSpan.Zero, mix.MusicChange(byHand: true, sounding: true));
    }

    [Theory]
    [InlineData("5", 5)]
    [InlineData("0", 0)]
    [InlineData("99", 10)]
    [InlineData("soon", 3)]
    [InlineData(null, 3)]
    public void A_saved_cross_fade_reads_as_seconds_or_the_default(string? saved, int expected) =>
        Assert.Equal(TimeSpan.FromSeconds(expected), SoundMix.CrossFadeFrom(saved));

    [Fact]
    public void A_fourth_loop_takes_the_place_of_the_one_playing_longest()
    {
        var mix = new SoundMix();
        Assert.Equal(new LoopChange(true, null), mix.AddLoop(1));
        mix.AddLoop(2);
        mix.AddLoop(3);
        Assert.Equal(new LoopChange(true, 1), mix.AddLoop(4));
        Assert.Equal([2, 3, 4], mix.Loops);
    }

    [Fact]
    public void A_loop_already_playing_isnt_started_again()
    {
        var mix = new SoundMix();
        mix.AddLoop(1);
        Assert.Equal(new LoopChange(false, null), mix.AddLoop(1));
        Assert.Equal([1], mix.Loops);
        Assert.True(mix.RemoveLoop(1));
        Assert.False(mix.IsLooping(1));
    }

    [Fact]
    public void A_change_of_scene_keeps_the_loops_in_both_and_swaps_the_rest()
    {
        var mix = new SoundMix();
        mix.AddLoop(10);
        mix.AddLoop(20);
        var change = mix.Scene([20, 30]);
        Assert.Equal([20], change.Stay);
        Assert.Equal([10], change.Stop);
        Assert.Equal([30], change.Start);
        Assert.Equal([20, 30], mix.Loops);
    }

    [Fact]
    public void A_scene_with_more_loops_than_play_at_once_takes_its_first_few()
    {
        var mix = new SoundMix();
        var change = mix.Scene([1, 2, 2, 3, 4]);
        Assert.Equal([1, 2, 3], change.Start);
        Assert.Equal([1, 2, 3], mix.Loops);
    }

    [Fact]
    public void A_scene_with_no_loops_stops_them_all()
    {
        var mix = new SoundMix();
        mix.AddLoop(1);
        Assert.Equal([1], mix.Scene([]).Stop);
        Assert.Empty(mix.Loops);
    }

    [Fact]
    public void A_third_one_shot_cuts_the_oldest_short()
    {
        var mix = new SoundMix();
        Assert.Equal(0, mix.TakeVoice());
        Assert.Equal(1, mix.TakeVoice());
        Assert.Equal(0, mix.TakeVoice());
        Assert.Equal(1, mix.TakeVoice());
    }

    [Fact]
    public void A_one_shot_that_ended_frees_its_voice()
    {
        var mix = new SoundMix();
        mix.TakeVoice();
        mix.TakeVoice();
        mix.FreeVoice(1);
        Assert.Equal(1, mix.TakeVoice());
    }
}
