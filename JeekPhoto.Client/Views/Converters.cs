using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using JeekPhoto.Client.Controls;

namespace JeekPhoto.Client.Views;

/// <summary>True when an enum value's name equals the parameter (tab buttons).</summary>
public sealed class EnumEquals : IValueConverter
{
    public static readonly EnumEquals Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString() == parameter?.ToString();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>A filled star when set, an outline otherwise.</summary>
public sealed class FavoriteIcon : IValueConverter
{
    public static readonly FavoriteIcon Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Icons.Star : Icons.StarOutline;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Amber for a set star, grey otherwise.</summary>
public sealed class FavoriteBrush : IValueConverter
{
    public static readonly FavoriteBrush Instance = new();

    private static readonly IBrush Off = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? MediaGrid.FavoriteBrush : Off;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
