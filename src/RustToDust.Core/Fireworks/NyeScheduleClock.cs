using System;

namespace RustToDust.Core.Fireworks
{
    /// <summary>
    /// Deterministic local-time New Year's Eve fireworks schedule evaluator.
    /// Active window: Dec 31 23:55:00 through Jan 1 00:30:00 inclusive.
    /// </summary>
    public static class NyeScheduleClock
    {
        public static readonly TimeSpan PreMidnightStart = new TimeSpan(23, 55, 0);
        public static readonly TimeSpan PostMidnightEnd = new TimeSpan(0, 30, 0);

        public static bool IsNewYearsEveWindow(DateTime localTime)
        {
            if (localTime.Month == 12 && localTime.Day == 31)
            {
                return localTime.TimeOfDay >= PreMidnightStart;
            }

            if (localTime.Month == 1 && localTime.Day == 1)
            {
                return localTime.TimeOfDay <= PostMidnightEnd;
            }

            return false;
        }

        /// <summary>
        /// Signed seconds until the nearest New Year's midnight:
        /// positive before Jan 1 00:00:00 (e.g. +300s at Dec 31 23:55:00),
        /// 0 at Jan 1 00:00:00, and negative during the post-midnight NYE window
        /// (e.g. -60s at Jan 1 00:01:00, -1800s at Jan 1 00:30:00).
        /// </summary>
        public static double SecondsUntilMidnight(DateTime localTime)
        {
            if (localTime.Month == 1 && localTime.Day == 1 && localTime.TimeOfDay <= PostMidnightEnd)
            {
                return -localTime.TimeOfDay.TotalSeconds;
            }

            var nextNewYear = new DateTime(localTime.Year + 1, 1, 1, 0, 0, 0, localTime.Kind);
            return (nextNewYear - localTime).TotalSeconds;
        }
    }
}
