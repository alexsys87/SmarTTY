using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using SmarTTY.TextEditing;
using VisualTTY;

namespace SmarTTY.GUI;

/// <summary>
/// Turns a <see cref="TerminalColorPreset"/> into one of its colours (the converter parameter is "Background",
/// "Foreground" or "BoldForeground"), so the terminal colour scheme list can show a small "Aa" preview of every scheme.
/// </summary>
public class TerminalColorSwatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is TerminalColorPreset preset)
        {
            RgbColor color;
            switch (parameter as string)
            {
                case "Foreground":
                    color = preset.Foreground;
                    break;
                case "BoldForeground":
                    color = preset.BoldForeground;
                    break;
                default:
                    color = preset.Background;
                    break;
            }
            SolidColorBrush brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
            brush.Freeze();
            return brush;
        }
        return Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
