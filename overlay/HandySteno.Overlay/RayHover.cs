using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace HandySteno.Overlay;

internal sealed class RayHover
{
    private readonly MenuIconView icon;
    private readonly FrameworkElement? owner;
    private readonly Stopwatch clock = new();
    private readonly RayTicker ticker;
    private SignMorph morph;
    private SignLife life;
    private bool hovered;
    private bool WaveAllowed => Allowed && RayMotion.Current.Allows(RayRole.Wave);
    private bool Allowed => RayMotion.Current.Allows(RayRole.Morph);

    internal RayHover(MenuIconView icon, FrameworkElement? owner = null)
    {
        this.icon = icon;
        this.owner = owner;
        morph = Rest;
        ticker = new RayTicker(() => CompositionTarget.Rendering += Frame,
            () => CompositionTarget.Rendering -= Frame);
        icon.IsVisibleChanged += (_, _) => VisibleChanged();
        if (owner != null)
        {
            owner.MouseEnter += (_, _) => Refresh();
            owner.MouseLeave += (_, _) => Refresh();
            owner.IsKeyboardFocusWithinChanged += (_, _) => Refresh();
            owner.IsEnabledChanged += (_, _) => Refresh();
        }
        VisibleChanged();
    }

    private SignMorph Rest => owner == null ? SignMorph.Daisy : SignMorph.Icon;

    private void VisibleChanged()
    {
        RayMotion.Current.Changed -= Refresh;
        if (icon.IsVisible)
        {
            RayMotion.Current.Changed += Refresh;
            Refresh();
        }
        else Reset();
    }

    private void Refresh()
    {
        if (!icon.IsVisible || !Allowed) Reset();
        else
        {
            if (owner != null)
                SetHovered(owner.IsEnabled && owner.IsMouseOver, owner.IsEnabled && owner.IsKeyboardFocusWithin);
            Draw();
        }
    }

    internal void SetHovered(bool mouse, bool focused = false)
    {
        hovered = mouse;
        Start(morph.Hover(mouse || focused, Allowed));
    }

    internal void Toggle()
    {
        hovered = true;
        Start(morph.Toggle(Allowed));
    }

    internal void Leave()
    {
        hovered = false;
        Draw();
    }

    internal void Reset()
    {
        hovered = false;
        life = default;
        Start(Rest);
    }

    private void Start(SignMorph next)
    {
        morph = next;
        clock.Restart();
        Draw();
    }

    private void Frame(object? sender, EventArgs e)
    {
        var seconds = clock.Elapsed.TotalSeconds;
        clock.Restart();
        if (!Allowed)
        {
            Reset();
            return;
        }

        life = life.Advance(seconds, morph, hovered, WaveAllowed);
        morph = morph.Advance(seconds);
        Draw();
    }

    private void Draw()
    {
        if (!WaveAllowed) life = default;
        icon.Morph = morph.Value;
        icon.Live = life;
        if (!ticker.Running) clock.Restart();
        ticker.Want(morph.Moving || WaveAllowed && (hovered || life.Strength > 0));
    }
}
