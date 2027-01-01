using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FullHouseAudio;

public sealed class InverseBoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToCollapsed : IValueConverter
{
    // ConverterParameter="inv" flips it: visible only when the value is null.
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => (value == null) != (parameter as string == "inv") ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
