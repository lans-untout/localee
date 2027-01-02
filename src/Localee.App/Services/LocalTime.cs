using System;
using System.Globalization;

namespace Localee.App.Services;

public static class LocalTime
{
    public static string Format(DateTimeOffset value, string format = "yyyy-MM-dd HH:mm") =>
        value.ToLocalTime().ToString(format, CultureInfo.CurrentCulture);

    public static string Format(DateTimeOffset? value, string format = "yyyy-MM-dd HH:mm") =>
        value.HasValue ? Format(value.Value, format) : string.Empty;
}
