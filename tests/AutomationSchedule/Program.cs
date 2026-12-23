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
Check("interval skips missed runs", AutomationSchedule.NextAfter("Interval", friday, 90, friday.AddHours(5), zone), friday.AddHours(6));
var beforeDst = Local(2026, 3, 28, 2, 30);
Check("spring forward", AutomationSchedule.NextAfter("Daily", beforeDst, 60, beforeDst, zone), Local(2026, 3, 29, 3));
Console.WriteLine("Automation schedule checks passed.");
