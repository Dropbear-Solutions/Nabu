using System.Globalization;
using Microsoft.Extensions.Localization;

namespace Nabu.Web.Localization;

/// <summary>Sizes in the culture's numbers: bytes are rounded to the largest unit that keeps the number at least 1.</summary>
public static class FileSizes
{
    public static string Format(long bytes, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        string[] units = [l["{0} B"], l["{0} KB"], l["{0} MB"], l["{0} GB"], l["{0} TB"]];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Format(CultureInfo.CurrentCulture, units[unit], value.ToString(unit == 0 ? "N0" : "N1", CultureInfo.CurrentCulture));
    }
}
