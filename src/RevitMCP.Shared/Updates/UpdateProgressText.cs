using System;
using System.Globalization;

namespace RevitMCP.Shared.Updates
{
    /// <summary>Pure formatting helpers for the download progress panel.</summary>
    public static class UpdateProgressText
    {
        public static int Percent(long received, long total)
        {
            if (total <= 0)
                return 0;

            double percent = received * 100.0 / total;
            if (percent <= 0)
                return 0;
            if (percent >= 100)
                return 100;
            return (int)Math.Round(percent, MidpointRounding.AwayFromZero);
        }

        public static string FormatSize(long bytes, string megaByteUnit, CultureInfo culture)
        {
            if (bytes < 0)
                bytes = 0;

            double megabytes = bytes / (1024.0 * 1024.0);
            if (megabytes >= 1)
            {
                return $"{megabytes.ToString("0.0", culture)} {megaByteUnit}";
            }

            double kilobytes = bytes / 1024.0;
            return $"{kilobytes.ToString("0.0", culture)} KB";
        }

        public static string FormatDetail(
            long received,
            long total,
            string megaByteUnit,
            string ofText,
            CultureInfo culture)
        {
            string receivedText = FormatSize(received, megaByteUnit, culture);
            if (total <= 0)
                return receivedText;

            string totalText = FormatSize(total, megaByteUnit, culture);
            return $"{Percent(received, total).ToString(culture)}% · {receivedText} {ofText} {totalText}";
        }
    }
}
