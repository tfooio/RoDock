using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RoDock;

/// A corner radius of half the element's height: a true capsule. (CornerRadius="999" squashes the ends into ellipses.)
public class HalfRadius : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => new CornerRadius((double)value / 2);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
