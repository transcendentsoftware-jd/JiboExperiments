using System.Globalization;

namespace Jibo.Cloud.Infrastructure.Calendar;

internal static class CalendarLocalTime
{
    internal static TimeZoneInfo ResolveZone(string? zoneId)
    {
        if (!string.IsNullOrWhiteSpace(zoneId))
        {
            var id = zoneId.Trim();
            if (id.Length == 6 && (id[0] is '+' or '-') &&
                TimeSpan.TryParseExact(id[1..], @"hh\:mm", CultureInfo.InvariantCulture, out var offset) &&
                offset <= TimeSpan.FromHours(14))
                return TimeZoneInfo.CreateCustomTimeZone(id, id[0] == '-' ? -offset : offset, id, id);
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Local;
    }
}
