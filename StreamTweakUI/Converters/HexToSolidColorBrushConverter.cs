using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace StreamTweak.Converters
{
    /// <summary>
    /// Converts an ARGB hex string ("#AARRGGBB" or "#RRGGBB") to a SolidColorBrush.
    /// </summary>
    public sealed class HexToSolidColorBrushConverter : IValueConverter
    {
        private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));
        private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            if (value is string hex)
            {
                hex = hex.TrimStart('#');
                if (Cache.TryGetValue(hex, out var cached))
                    return cached;
                try
                {
                    SolidColorBrush? brush = null;
                    if (hex.Length == 8)
                        brush = new SolidColorBrush(Color.FromArgb(
                            System.Convert.ToByte(hex[..2], 16),
                            System.Convert.ToByte(hex[2..4], 16),
                            System.Convert.ToByte(hex[4..6], 16),
                            System.Convert.ToByte(hex[6..8], 16)));
                    else if (hex.Length == 6)
                        brush = new SolidColorBrush(Color.FromArgb(
                            0xFF,
                            System.Convert.ToByte(hex[..2], 16),
                            System.Convert.ToByte(hex[2..4], 16),
                            System.Convert.ToByte(hex[4..6], 16)));

                    if (brush != null)
                    {
                        Cache[hex] = brush;
                        return brush;
                    }
                }
                catch { }
            }
            return TransparentBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language)
            => throw new NotSupportedException();
    }
}
