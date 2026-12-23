namespace CodeBadger.Services;

/// <summary>Calculates scheduled occurrences using local wall time for calendar schedules.</summary>
public static class AutomationSchedule
{
    public static bool IsSupported(string? schedule) => schedule is "Once" or "Daily" or "Weekdays" or "Weekly" or "Interval";

    public static DateTimeOffset? NextAfter(string schedule, DateTimeOffset firstRun, int intervalMinutes,
        DateTimeOffset after, TimeZoneInfo? timeZone = null)
    {
        if (!IsSupported(schedule)) throw new ArgumentException("Unsupported automation schedule.", nameof(schedule));
        if (schedule == "Once") return null;
        if (schedule == "Interval")
        {
            if (intervalMinutes < 1 || intervalMinutes > 10080) throw new ArgumentOutOfRangeException(nameof(intervalMinutes));
            var period = TimeSpan.FromMinutes(intervalMinutes).Ticks;
            var elapsed = after.UtcTicks - firstRun.UtcTicks;
            var steps = elapsed < 0 ? 0 : elapsed / period + 1;
            return firstRun.AddTicks(checked(steps * period));
        }

        var zone = timeZone ?? TimeZoneInfo.Local;
        var startLocal = TimeZoneInfo.ConvertTime(firstRun, zone).DateTime;
        var afterLocal = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var date = afterLocal.Date < startLocal.Date ? startLocal.Date : afterLocal.Date;
        for (var i = 0; i < 9; i++, date = date.AddDays(1))
        {
            if (schedule == "Weekdays" && (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)) continue;
            if (schedule == "Weekly" && date.DayOfWeek != startLocal.DayOfWeek) continue;
            var local = DateTime.SpecifyKind(date.Add(startLocal.TimeOfDay), DateTimeKind.Unspecified);
            // On spring-forward days, run at the first valid wall-clock minute.
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
            var candidate = new DateTimeOffset(local, zone.GetUtcOffset(local));
            if (candidate >= firstRun && candidate > after) return candidate;
        }
        throw new InvalidOperationException("Could not calculate the next automation run.");
    }
}
