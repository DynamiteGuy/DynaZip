namespace DynaZip.Formats.Zip;

/// <summary>Conversions for the MS-DOS date and time fields (APPNOTE 4.4.6). They hold local time with 2-second precision.</summary>
internal static class DosDateTime
{
    private static readonly DateTime Min = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);
    private static readonly DateTime Max = new(2107, 12, 31, 23, 59, 58, DateTimeKind.Local);

    public static DateTimeOffset? ToDateTime(ushort date, ushort time)
    {
        int year = 1980 + (date >> 9);
        int month = (date >> 5) & 0x0F;
        int day = date & 0x1F;
        int hour = time >> 11;
        int minute = (time >> 5) & 0x3F;
        int second = (time & 0x1F) * 2;

        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) ||
            hour > 23 || minute > 59 || second > 59)
        {
            return null;
        }

        var local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
        return new DateTimeOffset(local);
    }

    public static (ushort Date, ushort Time) FromDateTime(DateTimeOffset value)
    {
        DateTime local = value.LocalDateTime;
        if (local < Min) local = Min;
        if (local > Max) local = Max;

        ushort date = (ushort)(((local.Year - 1980) << 9) | (local.Month << 5) | local.Day);
        ushort time = (ushort)((local.Hour << 11) | (local.Minute << 5) | (local.Second / 2));
        return (date, time);
    }
}
