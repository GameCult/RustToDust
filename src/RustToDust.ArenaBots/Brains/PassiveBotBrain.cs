using System;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBots.Brains
{
    [BotMetadata(IsCalibration = true, Architecture = "calibration", Strategy = "idle", IsFrozenAnchor = true)]
    public sealed class PassiveBotBrain : IBotBrain
    {
        public string Id => "passive_idle";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
        }

        public BotDecision Decide(in BotObservation obs)
        {
            if (obs.Self.InDropPod)
            {
                return new BotDecision(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: obs.Self.PodPosition.X,
                    AimWorldZ: obs.Self.PodPosition.Z,
                    Fire: false);
            }

            return new BotDecision(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: obs.Self.Position.X + MathF.Sin(obs.Self.Yaw) * 20f,
                AimWorldZ: obs.Self.Position.Z + MathF.Cos(obs.Self.Yaw) * 20f,
                Fire: false,
                Brake: true);
        }
    }
}
