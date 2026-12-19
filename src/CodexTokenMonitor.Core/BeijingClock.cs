namespace CodexTokenMonitor;

internal static class BeijingClock
{
    public static DateTimeOffset Now => DateTimeOffset.UtcNow.ToOffset(CodexUsageReader.BeijingOffset);

    public static DateTime DateTimeNow => Now.DateTime;

    public static DateTime Today => Now.Date;

    public static DateTimeOffset StartOfDay(DateTimeOffset value) =>
        new(value.ToOffset(CodexUsageReader.BeijingOffset).Date, CodexUsageReader.BeijingOffset);
}
