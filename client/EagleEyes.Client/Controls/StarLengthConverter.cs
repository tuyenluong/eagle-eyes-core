using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace EagleEyes.Client.Controls;

/// <summary>Turns a 0-1 fraction into a star GridLength so a bar can be sized relative to its container.</summary>
public sealed class StarLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        new GridLength(Math.Max(0, value is double d && double.IsFinite(d) ? d : 0), GridUnitType.Star);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
