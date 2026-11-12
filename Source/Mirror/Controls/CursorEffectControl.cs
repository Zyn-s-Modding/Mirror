using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Mirror.Controls;

public partial class CursorEffectControl : UserControl
{
    private TopLevel? inputRoot;
    private Visual? effectArea;
    private readonly DispatcherTimer fadeTimer;
    private double targetOpacity;
    private double currentOpacity;
    private const double FadeSpeed = 0.075;

    public CursorEffectControl()
    {
        InitializeComponent();
        fadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000.0 / 60) };
        fadeTimer.Tick += OnFadeTick;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        effectArea = this.GetVisualParent();
        inputRoot = TopLevel.GetTopLevel(this);
        if (inputRoot is null) return;

        // Observe input at the window before child controls handle it. Empty grids
        // and native macOS pointer-enter ordering must not prevent the glow tracking.
        inputRoot.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        inputRoot.PointerExited += OnPointerExited;
        if (inputRoot is Avalonia.Controls.Window window) window.Deactivated += OnPointerExited;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (effectArea is null || !IsEffectivelyVisible ||
            !new Rect(effectArea.Bounds.Size).Contains(e.GetPosition(effectArea)))
        {
            FadeTo(0);
            return;
        }

        var position = e.GetPosition(this);
        Canvas.SetLeft(CursorCircle, position.X - CursorCircle.Width / 2);
        Canvas.SetTop(CursorCircle, position.Y - CursorCircle.Height / 2);
        CursorCircle.IsVisible = true;
        FadeTo(1);
    }

    private void OnPointerExited(object? sender, EventArgs e) => FadeTo(0);

    private void FadeTo(double opacity)
    {
        targetOpacity = opacity;
        if (Math.Abs(targetOpacity - currentOpacity) > 0.001) fadeTimer.Start();
    }

    private void OnFadeTick(object? sender, EventArgs e)
    {
        var difference = targetOpacity - currentOpacity;
        currentOpacity = Math.Abs(difference) < 0.01
            ? targetOpacity
            : currentOpacity + difference * FadeSpeed;
        CursorCircle.Opacity = currentOpacity;

        if (currentOpacity != targetOpacity) return;
        CursorCircle.IsVisible = currentOpacity > 0;
        fadeTimer.Stop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (inputRoot is not null)
        {
            inputRoot.RemoveHandler(PointerMovedEvent, OnPointerMoved);
            inputRoot.PointerExited -= OnPointerExited;
            if (inputRoot is Avalonia.Controls.Window window) window.Deactivated -= OnPointerExited;
        }
        inputRoot = null;
        effectArea = null;
        fadeTimer.Stop();
        targetOpacity = currentOpacity = 0;
        CursorCircle.Opacity = 0;
        CursorCircle.IsVisible = false;
        base.OnDetachedFromVisualTree(e);
    }
}
