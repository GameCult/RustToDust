namespace RustToDust.Core.Bots
{
    public readonly record struct BotDecision(
        float Throttle,
        float Steer,
        float AimWorldX,
        float AimWorldZ,
        bool Fire,
        bool Brake = false,
        float AimWorldY = float.NaN,
        float VerticalThrottle = 0f,
        bool InteractPickup = false,
        int? PreferredSwapDropId = null,
        int? EquipCargoIndex = null,
        string? EquipHardpointId = null,
        float ExtraSpreadRad = 0f,
        int? DiagnosticTargetContenderId = null,
        byte FireGroupMask = 0,
        bool HoldChassisSwap = false,
        bool UseRepairPatch = false,
        bool UseNanokit = false);
}
