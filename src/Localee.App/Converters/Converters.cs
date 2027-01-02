using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Localee.Core.Models;

namespace Localee.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is Visibility v && v == Visibility.Visible;
    }
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var exists = value is not null;
        if (Invert)
        {
            exists = !exists;
        }

        return exists ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush HealthyBrush = new(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush WarningBrush = new(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush DangerBrush = new(Color.FromRgb(0xEF, 0x44, 0x44));
    private static readonly SolidColorBrush NeutralBrush = new(Color.FromRgb(0x94, 0xA3, 0xB8));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var text = value?.ToString() ?? string.Empty;
        if (text.Contains("Fail", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Expired", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Critical", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Drift", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unhealthy", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("exited", StringComparison.OrdinalIgnoreCase))
        {
            return DangerBrush;
        }

        if (text.Contains("Warn", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Stale", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("ON", StringComparison.OrdinalIgnoreCase))
        {
            return WarningBrush;
        }

        if (text.Contains("Pass", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Healthy", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Succeeded", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("running", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("OK", StringComparison.OrdinalIgnoreCase))
        {
            return HealthyBrush;
        }

        return NeutralBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var format = parameter as string ?? "yyyy-MM-dd HH:mm:ss";
        var targetCulture = culture ?? CultureInfo.CurrentCulture;
        return value switch
        {
            DateTimeOffset dto => dto.ToLocalTime().ToString(format, targetCulture),
            DateTime dt => (dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt).ToString(format, targetCulture),
            null => string.Empty,
            _ => value
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public sealed class NavEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var current = value as string;
        var expected = parameter as string;
        return !string.IsNullOrWhiteSpace(current) &&
               !string.IsNullOrWhiteSpace(expected) &&
               string.Equals(current, expected, StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public sealed class SeverityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush InfoBrush = new(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush SuccessBrush = new(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush WarningBrush = new(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromRgb(0xEF, 0x44, 0x44));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is NotificationSeverity severity)
        {
            return severity switch
            {
                NotificationSeverity.Success => SuccessBrush,
                NotificationSeverity.Warning => WarningBrush,
                NotificationSeverity.Error => ErrorBrush,
                _ => InfoBrush
            };
        }

        return InfoBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}
