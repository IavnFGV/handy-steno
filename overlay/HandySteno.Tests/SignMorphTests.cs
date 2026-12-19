using HandySteno.Overlay;
using Xunit;

namespace HandySteno.Tests;

public class SignMorphTests
{
    [Fact]
    public void ButtonHoverEntersLeavesAndReverses()
    {
        var hovering = SignMorph.Icon.Hover(true, true);
        Assert.Equal(SignMorph.Daisy, hovering.Advance(.6));
        var halfway = hovering.Advance(.3);
        var leaving = halfway.Hover(false, true);
        Assert.Equal(halfway.Value, leaving.Value);
        Assert.Equal(SignMorph.Icon, leaving.Advance(.3));
        Assert.Equal(SignMorph.Icon, SignMorph.Daisy.Hover(false, true).Advance(.6));
    }

    [Fact]
    public void ButtonHoverWithAnimationDisabledKeepsIcon()
    {
        Assert.Equal(SignMorph.Icon, SignMorph.Icon.Hover(true, false));
        Assert.Equal(SignMorph.Icon, SignMorph.Daisy.Hover(true, false));
        Assert.Equal(SignMorph.Icon, SignMorph.Icon.Hover(true, true).Advance(.3).Hover(false, false));
    }

    [Fact]
    public void EachHoverTogglesTheTarget()
    {
        var gear = SignMorph.Daisy.Toggle(true).Advance(SignMorph.Duration);
        Assert.Equal(0, gear.Value);
        Assert.False(gear.Moving);
        var daisy = gear.Toggle(true).Advance(SignMorph.Duration);
        Assert.Equal(SignMorph.Daisy, daisy);
    }

    [Fact]
    public void ReverseContinuesFromTheCurrentFrame()
    {
        var halfway = SignMorph.Daisy.Toggle(true).Advance(SignMorph.Duration / 2);
        Assert.Equal(.5, halfway.Value);
        var reverse = halfway.Toggle(true);
        Assert.Equal(halfway.Value, reverse.Value);
        Assert.True(reverse.Moving);
        Assert.Equal(.75, reverse.Advance(SignMorph.Duration / 4).Value);
        Assert.Equal(SignMorph.Daisy, reverse.Advance(SignMorph.Duration / 2));
    }

    [Fact]
    public void DisabledAnimationKeepsTheDaisy()
    {
        Assert.Equal(SignMorph.Daisy, SignMorph.Daisy.Toggle(false));
        var moving = SignMorph.Daisy.Toggle(true).Advance(.1);
        Assert.Equal(SignMorph.Daisy, moving.Toggle(false));
    }

    [Fact]
    public void LateFrameStopsAtTheTarget()
    {
        var gear = SignMorph.Daisy.Toggle(true).Advance(2);
        Assert.Equal(0, gear.Value);
        Assert.False(gear.Moving);
        Assert.Equal(SignMorph.Daisy, gear.Toggle(true).Advance(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LifeStartsAtTheTargetAndFadesOnLeave(bool daisy)
    {
        var rest = daisy ? SignMorph.Icon : SignMorph.Daisy;
        var morph = rest.Toggle(true);
        var life = new SignLife();
        Assert.Equal(default, life.Advance(.3, morph, true, true));
        morph = morph.Advance(.6);
        life = life.Advance(.2, morph, true, true);
        life = life.Advance(.6, morph, true, true);
        Assert.Equal(.25, life.Phase, 8);
        Assert.Equal(1, life.Strength);
        Assert.Equal(life.Phase, life.Advance(SignLife.Lap, morph, true, true).Phase, 8);
        var fading = life.Advance(.1, morph.Toggle(true), false, true);
        Assert.Equal(.5, fading.Strength, 8);
        Assert.Equal(life.Phase, fading.Phase);
        Assert.Equal(default, fading.Advance(.1, morph, false, true));
        Assert.Equal(default, life.Advance(0, morph, true, false));
    }
}
