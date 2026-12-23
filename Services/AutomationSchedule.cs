namespace CodeBadger.Services;

/// <summary>Calculates scheduled occurrences using local wall time for calendar schedules.</summary>
public static class AutomationSchedule
{
    public static readonly TimeSpan MaximumStartDelay = TimeSpan.FromMinutes(2);

    public static bool IsSupported(string? schedule) => schedule is "Once" or "Daily" or "Weekdays" or "Weekly" or "Monthly" or "Interval";

    // A due occurrence outside the polling tolerance is recorded, never run late.
    public static bool IsMissed(DateTimeOffset due, DateTimeOffset now, bool startup = false) =>
        due <= now && (startup || now - due > MaximumStartDelay);

    public static DateTimeOffset NextOnResume(string schedule, DateTimeOffset firstRun, int intervalMinutes,
        DateTimeOffset? nextRun, DateTimeOffset now) =>
        nextRun is { } next && next > now ? next :
        NextAfter(schedule, firstRun, intervalMinutes, now) ?? now.AddMinutes(1);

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
        if (schedule == "Monthly")
        {
            var month = new DateTime(afterLocal.Year, afterLocal.Month, 1);
            for (var i = 0; i < 2; i++, month = month.AddMonths(1))
            {
                var dateInMonth = month.AddDays(Math.Min(startLocal.Day, DateTime.DaysInMonth(month.Year, month.Month)) - 1);
                var localTime = DateTime.SpecifyKind(dateInMonth.Add(startLocal.TimeOfDay), DateTimeKind.Unspecified);
                while (zone.IsInvalidTime(localTime)) localTime = localTime.AddMinutes(1);
                var result = new DateTimeOffset(localTime, zone.GetUtcOffset(localTime));
                if (result >= firstRun && result > after) return result;
            }
            throw new InvalidOperationException("Could not calculate the next automation run.");
        }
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
