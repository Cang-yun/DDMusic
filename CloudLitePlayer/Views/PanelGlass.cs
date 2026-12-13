using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Helpers;

namespace CloudLitePlayer.Views;

/// <summary>Only the glass layer. Content and the cached shadow stay outside the clip.</summary>
public sealed class PanelGlass : Grid
{
    private readonly RectangleGeometry _clip = new()
    {
        RadiusX = UiMetrics.PanelInsetRadius,
        RadiusY = UiMetrics.PanelInsetRadius
    };
    internal readonly ImageBrush PreviousBrush = new() { Stretch = Stretch.Fill };
    internal readonly ImageBrush CurrentBrush = new() { Stretch = Stretch.Fill };
    internal readonly Border Previous = new();
    internal readonly Border Current = new();
    internal readonly Border Tint = new();
    private MainWindow? _owner;

    public PanelGlass()
    {
        Clip = _clip;
        IsHitTestVisible = false;
        Previous.Background = PreviousBrush;
        Current.Background = CurrentBrush;
        Tint.SetResourceReference(Border.BackgroundProperty, "SettingsTintOff");
        Children.Add(Previous);
        Children.Add(Current);
        Children.Add(Tint);
        Loaded += (_, _) => UpdateOwner();
        Unloaded += (_, _) => Disconnect();
        IsVisibleChanged += (_, _) => UpdateOwner();
    }

    private void UpdateOwner()
    {
        if (!IsVisible || !IsLoaded)
        {
            Disconnect();
            return;
        }

        // Popups have their own presentation source. Nested dialogs inherit the player's theme.
        Window? window = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        while (window is PlayerDialog) window = window.Owner;
        if (window is MainWindow owner) Connect(owner);
    }

    internal void Connect(MainWindow owner)
    {
        if (_owner != owner)
        {
            Disconnect();
            _owner = owner;
            owner.RegisterGlassPanel(this);
        }
        SyncViewbox();
    }

    internal void Disconnect()
    {
        if (_owner == null) return;
        _owner.UnregisterGlassPanel(this);
        _owner = null;
        ClearImages();
        Tint.SetResourceReference(Border.BackgroundProperty, "SettingsTintOff");
    }

    internal void ClearImages()
    {
        Previous.BeginAnimation(OpacityProperty, null);
        Current.BeginAnimation(OpacityProperty, null);
        PreviousBrush.ImageSource = CurrentBrush.ImageSource = null;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _clip.Rect = new Rect(sizeInfo.NewSize);
        SyncViewbox();
    }

    internal void SyncViewbox()
    {
        if (_owner?.RootGrid is not { ActualWidth: > 1, ActualHeight: > 1 } root ||
            ActualWidth <= 1 || ActualHeight <= 1) return;

        var size = RenderSize;
        var origin = new Point((root.ActualWidth - size.Width) / 2, (root.ActualHeight - size.Height) / 2);
        if (root.IsAncestorOf(this))
        {
            origin = TranslatePoint(default, root);
        }
        else if (PresentationSource.FromVisual(this) != null && PresentationSource.FromVisual(root) != null)
        {
            // Convert both corners across HWNDs, including displays with different DPI.
            origin = root.PointFromScreen(PointToScreen(default));
            var end = root.PointFromScreen(PointToScreen(new Point(size.Width, size.Height)));
            size = new Rect(origin, end).Size;
        }

        double width = Math.Clamp(size.Width / root.ActualWidth, 0.01, 1);
        double height = Math.Clamp(size.Height / root.ActualHeight, 0.01, 1);
        var viewbox = new Rect(Math.Clamp(origin.X / root.ActualWidth, 0, 1 - width),
            Math.Clamp(origin.Y / root.ActualHeight, 0, 1 - height), width, height);
        if (PreviousBrush.Viewbox != viewbox)
            PreviousBrush.Viewbox = CurrentBrush.Viewbox = viewbox;
    }
}
