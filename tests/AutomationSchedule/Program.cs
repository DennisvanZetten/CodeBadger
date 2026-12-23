using CodeBadger.Services;

var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");
DateTimeOffset Local(int year, int month, int day, int hour, int minute = 0)
{
    var time = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
    return new DateTimeOffset(time, zone.GetUtcOffset(time));
}
void Check(string name, DateTimeOffset? actual, DateTimeOffset? expected)
{
    if (actual != expected) throw new Exception($"{name}: expected {expected}, got {actual}");
}

var friday = Local(2026, 12, 18, 9);
Check("once", AutomationSchedule.NextAfter("Once", friday, 60, friday, zone), null);
Check("daily", AutomationSchedule.NextAfter("Daily", friday, 60, friday, zone), Local(2026, 12, 19, 9));
Check("weekdays", AutomationSchedule.NextAfter("Weekdays", friday, 60, friday, zone), Local(2026, 12, 21, 9));
Check("weekly", AutomationSchedule.NextAfter("Weekly", friday, 60, friday, zone), Local(2026, 12, 25, 9));
Check("monthly end of month", AutomationSchedule.NextAfter("Monthly", Local(2026, 1, 31, 9), 60, Local(2026, 1, 31, 9), zone), Local(2026, 2, 28, 9));
Check("interval skips missed runs", AutomationSchedule.NextAfter("Interval", friday, 90, friday.AddHours(5), zone), friday.AddHours(6));
if (!AutomationSchedule.IsMissed(friday, friday.AddSeconds(1), startup: true)) throw new Exception("Startup must mark overdue runs missed.");
if (AutomationSchedule.IsMissed(friday, friday.AddSeconds(90))) throw new Exception("Normal polling delay must not be missed.");
if (!AutomationSchedule.IsMissed(friday, friday.AddMinutes(3))) throw new Exception("Sleep or extended delay must be missed.");
if (AutomationSchedule.IsMissed(friday, friday.AddSeconds(-1), startup: true)) throw new Exception("Future runs cannot be missed.");
Check("resume future", AutomationSchedule.NextOnResume("Daily", friday, 60, friday.AddDays(2), friday.AddDays(1)), friday.AddDays(2));
Check("resume skips paused occurrences", AutomationSchedule.NextOnResume("Interval", friday, 60, friday, friday.AddDays(2)), friday.AddDays(2).AddHours(1));
Check("resume one-time", AutomationSchedule.NextOnResume("Once", friday, 60, null, friday), friday.AddMinutes(1));
var beforeDst = Local(2026, 3, 28, 2, 30);
Check("spring forward", AutomationSchedule.NextAfter("Daily", beforeDst, 60, beforeDst, zone), Local(2026, 3, 29, 3));
Console.WriteLine("Automation schedule checks passed.");
