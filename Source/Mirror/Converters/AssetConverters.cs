using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Mirror.Converters;

public static class AssetConverters
{
    /* The export that is the asset itself reads heavier than what it holds */
    public static readonly IValueConverter MainWeight =
        new FuncValueConverter<bool, FontWeight>(isMain => isMain ? FontWeight.SemiBold : FontWeight.Normal);
}
