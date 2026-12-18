using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut38aPickupParityAndHealStorageTests
    {
        [Fact]
        public void DriveOverRepair_StoresFirstUpToCaps_AutoConsumesOnlyWhenFullAndDamaged_AndLeavesAtFullHp()
        {
            using var session = new ArenaSession(seed: 3801, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            state.GroundDrops.Clear();
            var p = state.Contenders[0];
            for (int i = 1; i < state.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -620f + i * 8f, -620f);
                session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // Injure player right away to prove store-first stores even while damaged!
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.40f);
            float injuredCoreBefore = p.Grid.CoreHp;

            // Outside 4.5m (e.g. 5.2m) is NOT driven over
            var farNano = state.SpawnRepairDrop(p.X + 5.2f, p.Z, FieldRepairKind.InstantCoreKit);
            state.StepDriveOverRepairs();
            Assert.False(farNano.PickedUp);
            Assert.Equal((byte)0, p.StoredNanokits);

            // 3 Nanokits within 4.5m store into stack (core HP stays injured, not consumed!)
            for (int k = 0; k < MatchState.MaxStoredNanokits; k++)
            {
                var d = state.SpawnRepairDrop(p.X + 1.5f, p.Z, FieldRepairKind.InstantCoreKit);
                state.StepDriveOverRepairs();
                Assert.True(d.PickedUp);
                Assert.Equal((byte)(k + 1), p.StoredNanokits);
                Assert.Equal(injuredCoreBefore, p.Grid.CoreHp);
            }

            // 4th Nanokit when full (3/3) AND damaged auto-consumes!
            var overflowNano = state.SpawnRepairDrop(p.X + 1.5f, p.Z, FieldRepairKind.InstantCoreKit);
            state.StepDriveOverRepairs();
            Assert.True(overflowNano.PickedUp);
            Assert.Equal(MatchState.MaxStoredNanokits, p.StoredNanokits);
            Assert.True(p.Grid.CoreHp > injuredCoreBefore + 10f);

            // 6 SlowPatches within 4.5m store into stack
            for (int k = 0; k < MatchState.MaxStoredRepairPatches; k++)
            {
                var d = state.SpawnRepairDrop(p.X - 1.5f, p.Z, FieldRepairKind.SlowPatch);
                state.StepDriveOverRepairs();
                Assert.True(d.PickedUp);
                Assert.Equal((byte)(k + 1), p.StoredRepairPatches);
                Assert.Equal(0f, p.ActiveHoTRemainingSec);
            }

            // 7th SlowPatch when full (6/6) AND damaged auto-consumes HoT
            var overflowPatch1 = state.SpawnRepairDrop(p.X - 1.5f, p.Z, FieldRepairKind.SlowPatch);
            state.StepDriveOverRepairs();
            Assert.True(overflowPatch1.PickedUp);
            Assert.True(p.ActiveHoTRemainingSec > 9.5f);

            // 8th SlowPatch while HoT is ALREADY active does NOT overwrite active HoT
            var overflowPatch2 = state.SpawnRepairDrop(p.X - 1.5f, p.Z, FieldRepairKind.SlowPatch);
            state.StepDriveOverRepairs();
            Assert.False(overflowPatch2.PickedUp);

            // Full HP + Full stacks -> leaves drops on ground
            p.ActiveHoTRemainingSec = 0f;
            p.Grid.ApplyProportionalRepair(1f, 1f);
            Assert.False(MatchState.CanConsumeFieldRepair(p.Grid));
            var fullHpNano = state.SpawnRepairDrop(p.X + 1.2f, p.Z, FieldRepairKind.InstantCoreKit);
            var fullHpPatch = state.SpawnRepairDrop(p.X - 1.2f, p.Z, FieldRepairKind.SlowPatch);
            state.StepDriveOverRepairs();
            Assert.False(fullHpNano.PickedUp);
            Assert.False(fullHpPatch.PickedUp);
        }

        [Fact]
        public void StationaryRepairChannel_4sNanokitAnd2sPatch_CancelOnMoveWithoutConsumingCharge()
        {
            using var session = new ArenaSession(seed: 3802, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var p = state.Contenders[0];
            p.StoredNanokits = 1;
            p.StoredRepairPatches = 1;

            // Damage moderately (65% Core) so SlowPatch (2.0s) is prioritized when HoT == 0
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.65f);
            Assert.True(state.TryStartStoredRepairChannel(p.Id));
            Assert.Equal(FieldRepairKind.SlowPatch, p.RepairChannelKind);

            // Channel 1.0s stationary, then move (ThrottleCmd > 0.1) -> cancels cleanly, keeps charge!
            for (int t = 0; t < 60; t++)
            {
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.Equal(FieldRepairKind.SlowPatch, p.RepairChannelKind);
            Assert.InRange(p.RepairChannelElapsedSec, 0.99f, 1.01f);

            p.ThrottleCmd = 1.0f;
            state.StepRepairChannels(ArenaSession.FixedDt);
            Assert.Equal(FieldRepairKind.None, p.RepairChannelKind);
            Assert.Equal(0f, p.RepairChannelElapsedSec);
            Assert.Equal((byte)1, p.StoredRepairPatches);
            Assert.Equal(0f, p.ActiveHoTRemainingSec);

            // Restart stationary SlowPatch channel and complete full 2.0s
            p.ThrottleCmd = 0f;
            Assert.True(state.TryStartStoredRepairChannel(p.Id));
            for (int t = 0; t < 120; t++)
            {
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.Equal(FieldRepairKind.None, p.RepairChannelKind);
            Assert.Equal((byte)0, p.StoredRepairPatches);
            Assert.True(p.ActiveHoTRemainingSec > 9.5f);

            // Critical damage (< 55% Core) selects InstantCoreKit (4.0s channel)
            p.ActiveHoTRemainingSec = 0f;
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.30f);
            float coreBeforeNano = p.Grid.CoreHp;
            Assert.True(state.TryStartStoredRepairChannel(p.Id));
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.RepairChannelKind);

            // Still channeling at 3.8s (228 ticks)
            for (int t = 0; t < 228; t++)
            {
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.RepairChannelKind);
            Assert.Equal((byte)1, p.StoredNanokits);
            Assert.Equal(coreBeforeNano, p.Grid.CoreHp);

            // Complete remaining 0.2s (12 ticks) -> consumes 1 Nanokit and heals +45% Core
            for (int t = 0; t < 13; t++)
            {
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.Equal(FieldRepairKind.None, p.RepairChannelKind);
            Assert.Equal((byte)0, p.StoredNanokits);
            Assert.True(p.Grid.CoreHp > coreBeforeNano + p.Grid.MaxCoreHp * 0.40f);
        }

        [Fact]
        public void EliminatedContender_DropsExactStoredHealsInRingAroundWreck_AndZeroesCounts()
        {
            using var session = new ArenaSession(seed: 3803, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            state.GroundDrops.Clear();
            for (int i = 2; i < state.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -620f + i * 8f, -620f);
                session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            var killer = state.Contenders[0];
            var victim = state.Contenders[1];
            session.SetContenderPose(0, 0f, -20f, 0f);
            session.SetContenderPose(1, 0f, 0f, 0f);
            victim.StoredNanokits = 2;
            victim.StoredRepairPatches = 3;

            // Kill victim directly via damage and step once
            for (int y = 0; y < victim.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < victim.Grid.Spec.Width; x++)
                {
                    if (victim.Grid.Spec.IsActive(x, y))
                    {
                        victim.Grid.Armor[x, y] = 0f;
                    }
                }
            }
            // Let HandleContenderEliminated run via lethal weapon hit or direct elimination check:
            // Trigger lethal hit through public ArenaSession Step using a small follow-up or Damage test:
            // Reset CoreHp to 1 and let killer fire on victim
            victim.Grid.ApplyReplicatedCoreHp(1f);
            killer.AimX = victim.X;
            killer.AimY = victim.Y;
            killer.AimZ = victim.Z;
            session.SetHumanInput(0, new PlayerInput(0f, 0f, victim.X, victim.Z, Fire: true, InteractPickup: false, Brake: true, AimWorldY: victim.Y, FireGroupMask: 1));
            for (int t = 0; t < 180 && victim.Alive; t++)
            {
                session.Step();
            }

            Assert.False(victim.Alive);
            Assert.Equal((byte)0, victim.StoredNanokits);
            Assert.Equal((byte)0, victim.StoredRepairPatches);

            // Base kill payout spawns 1 InstantCoreKit + 1 SlowPatch; stored stockpile adds 2 InstantCoreKits + 3 SlowPatches = 3 Nano + 4 Patch
            var nanoDrops = state.GroundDrops.Where(d => !d.PickedUp && d.RepairKind == FieldRepairKind.InstantCoreKit).ToList();
            var patchDrops = state.GroundDrops.Where(d => !d.PickedUp && d.RepairKind == FieldRepairKind.SlowPatch).ToList();
            Assert.Equal(3, nanoDrops.Count);
            Assert.Equal(4, patchDrops.Count);

            // Verify the extra stored-heal drops sit in a 2.6m-3.2m ring around the wreck
            int ringCount = nanoDrops.Concat(patchDrops).Count(d =>
            {
                float r = MathF.Sqrt((d.X - victim.X) * (d.X - victim.X) + (d.Z - victim.Z) * (d.Z - victim.Z));
                return r >= 2.55f && r <= 3.25f;
            });
            Assert.Equal(5, ringCount);
        }

        [Fact]
        public void TapInteract_NeverSwapsChassis_AndReticleExplicitDropIdTargetsAimedModule()
        {
            using var session = new ArenaSession(seed: 3804, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            state.GroundDrops.Clear();
            var p = state.Contenders[0];
            p.Grid.Cargo.Clear();
            string initialChassisId = p.Grid.Spec.Id;

            // Wreck cluster with closer chassis + closer regular module + farther Imperial/explicit module
            var wreckChassis = state.SpawnChassisDrop(p.X + 0.5f, p.Z, Catalog.Paladin, isSalvagedWreck: true);
            var closerJunk = state.SpawnModuleDrop(p.X + 1.0f, p.Z, Catalog.Mg762, isSalvagedWreck: true);
            var targetMod = state.SpawnModuleDrop(p.X + 3.5f, p.Z, Catalog.Autocannon, isSalvagedWreck: false);

            // Tap [E] targeting ExplicitDropId = targetMod.Id loots targetMod, NOT closerJunk and NEVER swaps chassis
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                0f, 0f, p.X, p.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false,
                InteractHold: false,
                ExplicitDropId: (ushort)targetMod.Id));

            Assert.True(targetMod.PickedUp);
            Assert.False(closerJunk.PickedUp);
            Assert.False(wreckChassis.PickedUp);
            Assert.Equal(initialChassisId, p.Grid.Spec.Id);

            // Loot closerJunk via tap [E]
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                0f, 0f, p.X, p.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false,
                InteractHold: false,
                ExplicitDropId: 0));
            Assert.True(closerJunk.PickedUp);

            // Tap [E] again with ONLY wreckChassis remaining -> MUST NOT swap chassis!
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                0f, 0f, p.X, p.Z + 10f,
                Fire: false,
                InteractPickup: true,
                Brake: false,
                InteractHold: false,
                ExplicitDropId: (ushort)wreckChassis.Id));
            Assert.False(wreckChassis.PickedUp);
            Assert.Equal(initialChassisId, p.Grid.Spec.Id);
            Assert.False(state.TryInteractNearestDrop(0));
            Assert.Equal(initialChassisId, p.Grid.Spec.Id);
        }

        [Fact]
        public void SharedChassisSwapChannel_Requires035sHoldForHumansAndBots_ResetsOnRelease()
        {
            using var session = new ArenaSession(seed: 3805, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            state.GroundDrops.Clear();
            for (int i = 2; i < state.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -620f + i * 8f, -620f);
                session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // A. Human Hold [E] 0.35s
            var human = state.Contenders[0];
            session.SetContenderPose(0, 0f, 0f, 0f);
            var paladinDrop = state.SpawnChassisDrop(human.X + 2.0f, human.Z, Catalog.Paladin);

            // Hold for 12 ticks (0.20s) -> not swapped yet, progress > 0
            for (int t = 0; t < 12; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f, human.X, human.Z + 10f,
                    Fire: false, InteractPickup: t == 0, Brake: true,
                    InteractHold: true, ExplicitDropId: (ushort)paladinDrop.Id));
                session.Step();
            }
            Assert.NotEqual(Catalog.Paladin.Id, human.Grid.Spec.Id);
            Assert.InRange(human.ChassisSwapChannelSec, 0.19f, 0.21f);

            // Release for 1 tick -> resets channel cleanly
            session.SetHumanInput(0, new PlayerInput(
                0f, 0f, human.X, human.Z + 10f,
                Fire: false, InteractPickup: false, Brake: true,
                InteractHold: false));
            session.Step();
            Assert.Equal(0f, human.ChassisSwapChannelSec);
            Assert.NotEqual(Catalog.Paladin.Id, human.Grid.Spec.Id);

            // Hold continuously for 21 ticks (0.35s) -> completes swap!
            for (int t = 0; t < 22 && !paladinDrop.PickedUp; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    0f, 0f, human.X, human.Z + 10f,
                    Fire: false, InteractPickup: false, Brake: true,
                    InteractHold: true, ExplicitDropId: (ushort)paladinDrop.Id));
                session.Step();
            }
            Assert.True(paladinDrop.PickedUp);
            Assert.Equal(Catalog.Paladin.Id, human.Grid.Spec.Id);

            // B. Bot single-tick InteractPickup NEVER swaps chassis; HoldChassisSwap requires 0.35s
            var bot = state.Contenders[1];
            session.SetContenderPose(1, 30f, 0f, 0f);
            string botInitialChassis = bot.Grid.Spec.Id;
            var bastionDrop = state.SpawnChassisDrop(bot.X + 2.0f, bot.Z, Catalog.Bastion);

            MatchRules.ApplyBotDecision(state, 1, new BotDecision(
                0f, 0f, bot.X, bot.Z + 10f, Fire: false, Brake: true,
                InteractPickup: true, PreferredSwapDropId: bastionDrop.Id, HoldChassisSwap: false));
            state.StepChassisSwapChannels(ArenaSession.FixedDt);
            Assert.False(bastionDrop.PickedUp);
            Assert.Equal(botInitialChassis, bot.Grid.Spec.Id);

            for (int t = 0; t < 21; t++)
            {
                MatchRules.ApplyBotDecision(state, 1, new BotDecision(
                    0f, 0f, bot.X, bot.Z + 10f, Fire: false, Brake: true,
                    InteractPickup: false, PreferredSwapDropId: bastionDrop.Id, HoldChassisSwap: true));
                state.StepChassisSwapChannels(ArenaSession.FixedDt);
            }
            Assert.True(bastionDrop.PickedUp);
            Assert.Equal(Catalog.Bastion.Id, bot.Grid.Spec.Id);
        }

        [Fact]
        public void SnapshotCodecV11_RoundTripsNewInputAndCorePvsHealChannelFields()
        {
            Assert.Equal((ushort)11, ServerMatchHost.ProtocolVersion);

            var pkt = new ClientInputPacket(
                MatchGeneration: 9,
                InputSeq: 42,
                ClientSendMs: 9999,
                Input: new PlayerInput(
                    Throttle: 0.5f,
                    Steer: -0.25f,
                    AimWorldX: 12f,
                    AimWorldZ: 34f,
                    Fire: true,
                    InteractPickup: true,
                    Brake: false,
                    AimWorldY: 3f,
                    VerticalThrottle: 0.5f,
                    FireGroupMask: 0x05,
                    TargetOp: TargetSelectionOp.SelectNearest,
                    TargetOpSeq: 7,
                    ExplicitTargetStableId: 123,
                    InteractHold: true,
                    UseRepairKit: true,
                    ExplicitDropId: 777,
                    UseRepairSeq: 19),
                InteractSeq: 33);

            byte[] encodedInput = SnapshotCodec.EncodeClientInput(pkt);
            Assert.Equal(41, encodedInput.Length);
            Assert.True(SnapshotCodec.TryDecodeClientInput(encodedInput, out var decodedInput));
            Assert.True(decodedInput.Input.InteractHold);
            Assert.True(decodedInput.Input.UseRepairKit);
            Assert.Equal((ushort)777, decodedInput.Input.ExplicitDropId);
            Assert.Equal((byte)19, decodedInput.Input.UseRepairSeq);

            var state = new MatchState(seed: 3806, ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.StoredNanokits = 2;
            c.StoredRepairPatches = 5;
            c.ChassisSwapChannelSec = 0.21f;
            c.RepairChannelKind = FieldRepairKind.InstantCoreKit;
            c.RepairChannelElapsedSec = 2.0f;

            byte[] encodedPvs = SnapshotCodec.EncodeCorePvs(
                1, 10, 20, 1.5f, 5, 50, 450f, MatchPhase.Active, null, 0, 0xFFF,
                c, Vector3.Zero, Array.Empty<NetContenderState>(), Array.Empty<NetWalkerEntry>(), Array.Empty<NetSpectatorState>());
            Assert.True(encodedPvs.Length <= SnapshotCodec.MaxLatestPayloadBytes);
            Assert.True(SnapshotCodec.TryDecodeCorePvs(encodedPvs, out var decodedPvs));

            Assert.Equal((byte)2, (decodedPvs.LocalStoredRepairPacked >> 4) & 0x0F);
            Assert.Equal((byte)5, decodedPvs.LocalStoredRepairPacked & 0x0F);
            float decodedSwapFrac = decodedPvs.LocalChassisSwapProgressByte / 255f;
            Assert.InRange(decodedSwapFrac, 0.58f, 0.62f); // 0.21 / 0.35 = 0.60
            Assert.Equal(FieldRepairKind.InstantCoreKit, (FieldRepairKind)((decodedPvs.LocalRepairChannelPacked >> 6) & 0x03));
            float decodedRepFrac = (decodedPvs.LocalRepairChannelPacked & 0x3F) / 63f;
            Assert.InRange(decodedRepFrac, 0.48f, 0.52f); // 2.0 / 4.0 = 0.50
        }
    }
}
