using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The one HTTP-date parser (RFC 9110 Section 5.6.7) shared by Cache (Expires, Date,
    /// Last-Modified), Retry (Retry-After, Date) and Files (Last-Modified, Date) (#460).
    /// <list type="bullet">
    /// <item>Accepts exactly the three formats a recipient MUST accept: IMF-fixdate
    /// (<c>Sun, 06 Nov 1994 08:49:37 GMT</c>), the obsolete RFC 850 form
    /// (<c>Sunday, 06-Nov-94 08:49:37 GMT</c>) and the obsolete asctime form
    /// (<c>Sun Nov  6 08:49:37 1994</c>), surrounded by optional SP/HTAB only.</item>
    /// <item>Everything else is rejected, so a caller can apply the RFC's rule for an invalid
    /// value (for example RFC 9111 Section 5.3: an invalid Expires is already expired). Day
    /// names, month names and <c>GMT</c> are case-sensitive (<c>%s</c> in the ABNF).</item>
    /// <item>Hand-parsed with ordinal comparisons: no culture, no lenient
    /// <see cref="DateTime.TryParse(string, out DateTime)"/>, so Mono and IL2CPP class libraries
    /// cannot disagree.</item>
    /// <item>The day name is checked against the grammar but not against the date, and the leap
    /// second <c>60</c> the grammar allows is read as <c>59</c> (<see cref="DateTime"/> has no
    /// leap seconds).</item>
    /// </list>
    /// </summary>
    internal static class HttpDate
    {
        private const int ImfFixdateLength = 29;   // "Sun, 06 Nov 1994 08:49:37 GMT"
        private const int AsctimeLength = 24;      // "Sun Nov  6 08:49:37 1994"
        private const int Rfc850TailLength = 24;   // ", 06-Nov-94 08:49:37 GMT" after the day name

        private static readonly string[] ShortDayNames = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

        private static readonly string[] LongDayNames =
        {
            "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"
        };

        private static readonly string[] MonthNames =
        {
            "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
        };

        /// <summary>
        /// Parses an HTTP-date; an RFC 850 two-digit year is resolved against the current UTC year.
        /// </summary>
        internal static bool TryParse(string value, out DateTimeOffset result)
        {
            return TryParse(value, DateTime.UtcNow.Year, out result);
        }

        /// <summary>
        /// Parses an HTTP-date into a <see cref="DateTimeKind.Utc"/> <see cref="DateTime"/>.
        /// </summary>
        internal static bool TryParseUtc(string value, out DateTime utc)
        {
            if (TryParse(value, out var parsed))
            {
                utc = parsed.UtcDateTime;
                return true;
            }

            utc = default;
            return false;
        }

        /// <summary>
        /// Parses an HTTP-date. An RFC 850 two-digit year is the year with those last two digits in
        /// (<paramref name="referenceYear"/> - 50, <paramref name="referenceYear"/> + 50]: RFC 9110
        /// Section 5.6.7 reads a year more than 50 years in the future as the most recent past year
        /// with the same last two digits.
        /// </summary>
        internal static bool TryParse(string value, int referenceYear, out DateTimeOffset result)
        {
            result = default;
            if (value == null)
                return false;

            int start = 0;
            int end = value.Length;
            while (start < end && HttpFieldSyntax.IsOws(value[start]))
                start++;
            while (end > start && HttpFieldSyntax.IsOws(value[end - 1]))
                end--;

            var s = value.AsSpan(start, end - start);
            if (s.Length < AsctimeLength)
                return false;

            if (s[3] == ',')
                return TryParseImfFixdate(s, out result);
            if (s[3] == ' ')
                return TryParseAsctime(s, out result);
            return TryParseRfc850(s, referenceYear, out result);
        }

        // IMF-fixdate = day-name "," SP day SP month SP year SP time-of-day SP GMT
        private static bool TryParseImfFixdate(ReadOnlySpan<char> s, out DateTimeOffset result)
        {
            result = default;
            if (s.Length != ImfFixdateLength ||
                IndexOfName(s.Slice(0, 3), ShortDayNames) < 0 ||
                s[4] != ' ' || s[7] != ' ' || s[11] != ' ' || s[16] != ' ' || s[25] != ' ' ||
                !TryTwoDigits(s, 5, out int day) ||
                !TryMonth(s.Slice(8, 3), out int month) ||
                !TryFourDigits(s, 12, out int year) ||
                !TryTimeOfDay(s, 17, out int hour, out int minute, out int second) ||
                !IsGmt(s.Slice(26, 3)))
            {
                return false;
            }

            return TryCreate(year, month, day, hour, minute, second, out result);
        }

        // rfc850-date = day-name-l "," SP day "-" month "-" 2DIGIT SP time-of-day SP GMT
        private static bool TryParseRfc850(ReadOnlySpan<char> s, int referenceYear, out DateTimeOffset result)
        {
            result = default;
            int comma = s.IndexOf(',');
            if (comma < 0 || s.Length != comma + Rfc850TailLength ||
                IndexOfName(s.Slice(0, comma), LongDayNames) < 0)
            {
                return false;
            }

            int p = comma + 1;
            if (s[p] != ' ' || s[p + 3] != '-' || s[p + 7] != '-' || s[p + 10] != ' ' || s[p + 19] != ' ' ||
                !TryTwoDigits(s, p + 1, out int day) ||
                !TryMonth(s.Slice(p + 4, 3), out int month) ||
                !TryTwoDigits(s, p + 8, out int twoDigitYear) ||
                !TryTimeOfDay(s, p + 11, out int hour, out int minute, out int second) ||
                !IsGmt(s.Slice(p + 20, 3)))
            {
                return false;
            }

            int year = referenceYear - (referenceYear % 100) + twoDigitYear;
            if (year > referenceYear + 50)
                year -= 100;
            else if (year <= referenceYear - 50)
                year += 100;

            return TryCreate(year, month, day, hour, minute, second, out result);
        }

        // asctime-date = day-name SP month SP ( 2DIGIT / ( SP DIGIT ) ) SP time-of-day SP year
        private static bool TryParseAsctime(ReadOnlySpan<char> s, out DateTimeOffset result)
        {
            result = default;
            if (s.Length != AsctimeLength ||
                IndexOfName(s.Slice(0, 3), ShortDayNames) < 0 ||
                s[7] != ' ' || s[10] != ' ' || s[19] != ' ' ||
                !TryMonth(s.Slice(4, 3), out int month) ||
                !TryAsctimeDay(s, out int day) ||
                !TryTimeOfDay(s, 11, out int hour, out int minute, out int second) ||
                !TryFourDigits(s, 20, out int year))
            {
                return false;
            }

            return TryCreate(year, month, day, hour, minute, second, out result);
        }

        private static bool TryAsctimeDay(ReadOnlySpan<char> s, out int day)
        {
            if (s[8] == ' ')
            {
                day = s[9] - '0';
                return IsDigit(s[9]);
            }

            return TryTwoDigits(s, 8, out day);
        }

        // time-of-day = hour ":" minute ":" second ; 00:00:00 - 23:59:60 (leap second)
        private static bool TryTimeOfDay(ReadOnlySpan<char> s, int offset, out int hour, out int minute, out int second)
        {
            minute = 0;
            second = 0;
            if (!TryTwoDigits(s, offset, out hour) || s[offset + 2] != ':' ||
                !TryTwoDigits(s, offset + 3, out minute) || s[offset + 5] != ':' ||
                !TryTwoDigits(s, offset + 6, out second))
            {
                return false;
            }

            if (hour > 23 || minute > 59 || second > 60)
                return false;

            if (second == 60)
                second = 59;
            return true;
        }

        private static bool TryCreate(
            int year,
            int month,
            int day,
            int hour,
            int minute,
            int second,
            out DateTimeOffset result)
        {
            if (year < 1 || year > 9999 || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                result = default;
                return false;
            }

            result = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
            return true;
        }

        private static bool TryMonth(ReadOnlySpan<char> s, out int month)
        {
            month = IndexOfName(s, MonthNames) + 1;
            return month > 0;
        }

        private static int IndexOfName(ReadOnlySpan<char> s, string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (s.SequenceEqual(names[i].AsSpan()))
                    return i;
            }

            return -1;
        }

        private static bool IsGmt(ReadOnlySpan<char> s)
        {
            return s[0] == 'G' && s[1] == 'M' && s[2] == 'T';
        }

        private static bool TryTwoDigits(ReadOnlySpan<char> s, int offset, out int value)
        {
            char a = s[offset];
            char b = s[offset + 1];
            if (!IsDigit(a) || !IsDigit(b))
            {
                value = 0;
                return false;
            }

            value = ((a - '0') * 10) + (b - '0');
            return true;
        }

        private static bool TryFourDigits(ReadOnlySpan<char> s, int offset, out int value)
        {
            if (!TryTwoDigits(s, offset, out int high) || !TryTwoDigits(s, offset + 2, out int low))
            {
                value = 0;
                return false;
            }

            value = (high * 100) + low;
            return true;
        }

        private static bool IsDigit(char c) => c >= '0' && c <= '9';
    }
}
