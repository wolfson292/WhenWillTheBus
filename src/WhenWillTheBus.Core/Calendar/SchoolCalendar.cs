// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Reflection;

namespace WhenWillTheBus.Core.Calendar;

/// <summary>
/// The weekdays a school district has told families there is no school.
/// </summary>
/// <remarks>
/// The usual time of day is a guess about a school day, and nothing else in
/// the app knows which days those are. In Thanksgiving week of 2026 the worker
/// said "5 minutes away" at 07:54 on all five mornings, Thanksgiving Day
/// included, and started a card on both phones each time: the five-minute
/// alert goes out on the usual time when no bus has been seen, so that a
/// morning without GPS still gets one, and no bus is seen on a holiday either.
///
/// Read from the district's published calendar, kept as a CSV beside this
/// file. Days outside what the calendar covers count as school days: the
/// cost of being wrong that way is the alert this replaces, and the other
/// way it is a school morning with no usual time at all.
/// </remarks>
public sealed class SchoolCalendar
{
    private readonly List<(DateOnly First, DateOnly Last)> _closed;
    private readonly List<(DateOnly First, DateOnly Last)> _early;

    private SchoolCalendar(List<(DateOnly, DateOnly)> closed, List<(DateOnly, DateOnly)> early)
    {
        _closed = closed;
        _early = early;
    }

    /// <summary>A calendar that knows of no days off: every day is a school day.</summary>
    public static SchoolCalendar None { get; } = new([], []);

    /// <summary>The School District of Lee County, Florida: 2026-2027 and 2027-2028.</summary>
    public static SchoolCalendar LeeCounty { get; } = FromResource("lee-county-fl.csv");

    /// <summary>Whether the district has no school for students that day.</summary>
    public bool IsClosed(DateOnly day) => _closed.Any(span => span.First <= day && day <= span.Last);

    /// <summary>Whether students are sent home early that day.</summary>
    public bool IsEarlyDismissal(DateOnly day) => _early.Any(span => span.First <= day && day <= span.Last);

    /// <summary>
    /// Read "first,last,kind,note" rows. Blank lines, the header and lines
    /// starting with # are skipped; a row that cannot be read is an error,
    /// because a calendar quietly missing its winter break is worse than none.
    /// </summary>
    public static SchoolCalendar Parse(string csv)
    {
        List<(DateOnly, DateOnly)> closed = [];
        List<(DateOnly, DateOnly)> early = [];

        foreach (string raw in csv.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line.StartsWith("first,", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] parts = line.Split(',', 4);
            if (parts.Length < 3
                || !DateOnly.TryParseExact(parts[0].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly first)
                || !DateOnly.TryParseExact(parts[1].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly last)
                || last < first)
            {
                throw new FormatException($"School calendar row not understood: {line}");
            }

            switch (parts[2].Trim().ToLowerInvariant())
            {
                case "closed":
                    closed.Add((first, last));
                    break;
                case "early":
                    early.Add((first, last));
                    break;
                case "first" or "last":
                    break;
                default:
                    throw new FormatException($"School calendar kind not understood: {line}");
            }
        }

        return new SchoolCalendar(closed, early);
    }

    private static SchoolCalendar FromResource(string file)
    {
        Assembly assembly = typeof(SchoolCalendar).Assembly;
        string name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith(file, StringComparison.Ordinal));
        using Stream stream = assembly.GetManifestResourceStream(name)!;
        using StreamReader reader = new(stream);
        return Parse(reader.ReadToEnd());
    }
}
