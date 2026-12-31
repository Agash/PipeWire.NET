using System.Globalization;

// Reads the times of a log that names no date. The lines are in order, so one much earlier than the last is a new day.
sealed class TimeOfDay
{
    private TimeSpan _day;
    private TimeSpan _last;

    public TimeSpan Read(string time)
    {
        TimeSpan now = TimeSpan.Parse(time, CultureInfo.InvariantCulture);
        if (now < _last - TimeSpan.FromHours(12))
        {
            _day += TimeSpan.FromDays(1);
        }

        _last = now;
        return _day + now;
    }
}
