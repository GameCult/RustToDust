using RustToDust.Core;

namespace RustToDust.ArenaBench
{
    public static class BenchClock
    {
        public const float FinalRingSec = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
        public const float PostFinalRingGraceSec = 120f;
        public const float MaxSeconds = FinalRingSec + PostFinalRingGraceSec;
    }
}
