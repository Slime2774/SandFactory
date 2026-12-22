using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SandFactory.UI;

public class PercentToGridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool isInverse = parameter is string s && s.Equals("Inverse", StringComparison.OrdinalIgnoreCase);
        double percent = value is double d ? Math.Clamp(d, 0, 100) : 0.0;
        return new GridLength(isInverse ? 100.0 - percent : percent, GridUnitType.Star);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}