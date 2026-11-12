using System;
using System.Globalization;

using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using Symbol = FluentIcons.Common.Symbol;

namespace Mirror.Controls.Icons;

// Skia's macOS color-font backend can paint Fluent's monochrome glyphs black
// regardless of Foreground. Use the outlines from the same pinned fonts instead.
// This preserves the existing glyphs and lets hover, disabled, and status brushes
// work through Avalonia's ordinary geometry renderer on both desktop platforms.
public abstract class GeometryIcon : TemplatedControl
{
    private Geometry? geometry;

    // The original icon controls use a non-inherited 20px size. Sharing the
    // text FontSize property lets navigation labels resize the icon unexpectedly.
    public new static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<GeometryIcon, double>(nameof(FontSize), 20);

    public new double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    static GeometryIcon() => AffectsRender<GeometryIcon>(ForegroundProperty);

    protected abstract FontIconSource CreateGlyphSource();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!IconGeometry.IsGlyphProperty(change.Property)) return;
        geometry = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Min(FontSize, availableSize.Width), Math.Min(FontSize, availableSize.Height));

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(FontSize, Math.Min(Bounds.Width, Bounds.Height));
        if (size <= 0 || !double.IsFinite(size)) return;

        geometry ??= IconGeometry.Create(CreateGlyphSource(), FontSize);
        var viewBox = new Rect(0, 0, FontSize, FontSize).Union(geometry.Bounds);
        var scale = size / Math.Max(viewBox.Width, viewBox.Height);
        var transform = new Matrix(scale, 0, 0, scale,
            (Bounds.Width - viewBox.Width * scale) / 2 - viewBox.X * scale,
            (Bounds.Height - viewBox.Height * scale) / 2 - viewBox.Y * scale);
        using (context.PushTransform(transform))
            context.DrawGeometry(Foreground, null, geometry);
    }
}

public sealed class FluentIcon : GeometryIcon
{
    public static readonly StyledProperty<Icon> IconProperty = AvaloniaProperty.Register<FluentIcon, Icon>(nameof(Icon));
    public static readonly StyledProperty<IconSize> IconSizeProperty = AvaloniaProperty.Register<FluentIcon, IconSize>(nameof(IconSize), IconSize.Resizable);
    public static readonly StyledProperty<IconVariant> IconVariantProperty = AvaloniaProperty.Register<FluentIcon, IconVariant>(nameof(IconVariant));

    public Icon Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public IconSize IconSize { get => GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }
    public IconVariant IconVariant { get => GetValue(IconVariantProperty); set => SetValue(IconVariantProperty, value); }

    protected override FontIconSource CreateGlyphSource() => new FluentIcons.Avalonia.Fluent.FluentIconSource
    {
        Icon = Icon, IconSize = IconSize, IconVariant = IconVariant, FontSize = FontSize, FlowDirection = FlowDirection
    };
}

public sealed class SymbolIcon : GeometryIcon
{
    public static readonly StyledProperty<Symbol> SymbolProperty = AvaloniaProperty.Register<SymbolIcon, Symbol>(nameof(Symbol));
    public static readonly StyledProperty<IconVariant> IconVariantProperty = AvaloniaProperty.Register<SymbolIcon, IconVariant>(nameof(IconVariant));

    public Symbol Symbol { get => GetValue(SymbolProperty); set => SetValue(SymbolProperty, value); }
    public IconVariant IconVariant { get => GetValue(IconVariantProperty); set => SetValue(IconVariantProperty, value); }

    protected override FontIconSource CreateGlyphSource() => new FluentIcons.Avalonia.Fluent.SymbolIconSource
    {
        Symbol = Symbol, IconVariant = IconVariant, FontSize = FontSize, FlowDirection = FlowDirection
    };
}

public sealed class FluentIconSource : PathIconSource
{
    public static readonly StyledProperty<Icon> IconProperty = FluentIcon.IconProperty.AddOwner<FluentIconSource>();
    public static readonly StyledProperty<IconSize> IconSizeProperty = FluentIcon.IconSizeProperty.AddOwner<FluentIconSource>();
    public static readonly StyledProperty<IconVariant> IconVariantProperty = FluentIcon.IconVariantProperty.AddOwner<FluentIconSource>();
    public static readonly StyledProperty<double> FontSizeProperty = AvaloniaProperty.Register<FluentIconSource, double>(nameof(FontSize), 20);

    public Icon Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public IconSize IconSize { get => GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }
    public IconVariant IconVariant { get => GetValue(IconVariantProperty); set => SetValue(IconVariantProperty, value); }
    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }

    public FluentIconSource() => UpdateGeometry();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (IconGeometry.IsGlyphProperty(change.Property)) UpdateGeometry();
    }

    private void UpdateGeometry() => Data = IconGeometry.Create(new FluentIcons.Avalonia.Fluent.FluentIconSource
    {
        Icon = Icon, IconSize = IconSize, IconVariant = IconVariant, FontSize = FontSize
    }, FontSize);
}

internal static class IconGeometry
{
    internal static bool IsGlyphProperty(AvaloniaProperty property) => property.Name is
        "Icon" or "Symbol" or "IconSize" or "IconVariant" or "FontSize" or "FlowDirection";

    internal static Geometry Create(FontIconSource source, double fontSize)
    {
        var outline = new FormattedText(source.Glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(source.FontFamily), fontSize, Brushes.White).BuildGeometry(default);
        // A zero-area line preserves the font's em square when IconSourceElement
        // stretches a path. It adds no painted pixels or stroke.
        var geometry = new GeometryGroup();
        if (outline is not null) geometry.Children.Add(outline);
        geometry.Children.Add(new LineGeometry(default, new Point(fontSize, fontSize)));
        return geometry;
    }
}
