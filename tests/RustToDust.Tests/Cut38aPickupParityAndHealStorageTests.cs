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

            // 4th Nanokit when full (3/3) AND damaged auto-consumes into 12s Nanokit HoT
            var overflowNano = state.SpawnRepairDrop(p.X + 1.5f, p.Z, FieldRepairKind.InstantCoreKit);
            state.StepDriveOverRepairs();
            Assert.True(overflowNano.PickedUp);
            Assert.Equal(MatchState.MaxStoredNanokits, p.StoredNanokits);
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.ActiveHoTKind);
            Assert.InRange(p.ActiveHoTRemainingSec, 11.9f, 12.1f);
            for (int t = 0; t < 120; t++)
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.True(p.Grid.CoreHp > injuredCoreBefore + 10f);
            p.ActiveHoTKind = FieldRepairKind.None;
            p.ActiveHoTRemainingSec = 0f;
            p.ActiveHoTPauseSec = 0f;

            // 6 SlowPatches within 4.5m store into stack
            for (int k = 0; k < MatchState.MaxStoredRepairPatches; k++)
            {
                var d = state.SpawnRepairDrop(p.X - 1.5f, p.Z, FieldRepairKind.SlowPatch);
                state.StepDriveOverRepairs();
                Assert.True(d.PickedUp);
                Assert.Equal((byte)(k + 1), p.StoredRepairPatches);
                Assert.Equal(0f, p.ActiveHoTRemainingSec);
            }

            // 7th SlowPatch when full (6/6) AND damaged auto-consumes HoT (4s)
            var overflowPatch1 = state.SpawnRepairDrop(p.X - 1.5f, p.Z, FieldRepairKind.SlowPatch);
            state.StepDriveOverRepairs();
            Assert.True(overflowPatch1.PickedUp);
            Assert.InRange(p.ActiveHoTRemainingSec, 3.9f, 4.1f);
            Assert.Equal(FieldRepairKind.SlowPatch, p.ActiveHoTKind);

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
        public void SplitDualHoT_PatchMobile4sNeverPauses_NanokitStationary2s12sPausesOnDamage_AndInteractionRules()
        {
            using var session = new ArenaSession(seed: 3802, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var p = state.Contenders[0];
            p.StoredNanokits = 1;
            p.StoredRepairPatches = 2;

            // 1. Q (SlowPatch) starts while MOVING (throttle + speed > 1.2 m/s), completes in 0.5s, NOT cancelled by move or damage
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.50f);
            p.ThrottleCmd = 1.0f;
            p.VelX = 8.0f;
            Assert.True(state.TryStartStoredRepairChannel(p.Id, FieldRepairKind.SlowPatch));
            Assert.Equal(FieldRepairKind.SlowPatch, p.RepairChannelKind);

            for (int t = 0; t < 31; t++)
            {
                p.X += 0.2f;
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.Equal(FieldRepairKind.None, p.RepairChannelKind);
            Assert.Equal((byte)1, p.StoredRepairPatches);
            Assert.Equal(FieldRepairKind.SlowPatch, p.ActiveHoTKind);
            Assert.InRange(p.ActiveHoTRemainingSec, 3.9f, 4.1f);

            // Damage during Patch HoT does NOT pause or cancel it
            float coreAfterPatchStart = p.Grid.CoreHp;
            p.NotifyRepairDamage(armorDamage: 5f, coreDamage: 1f);
            Assert.Equal(0f, p.ActiveHoTPauseSec);
            for (int t = 0; t < 60; t++)
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.InRange(p.ActiveHoTRemainingSec, 2.9f, 3.1f);
            Assert.True(p.Grid.CoreHp > coreAfterPatchStart);

            // 2. H (Nanokit) requires stationary apply (rejects moving, cancels on move without consuming charge)
            Assert.False(state.TryStartStoredRepairChannel(p.Id, FieldRepairKind.InstantCoreKit));
            p.ThrottleCmd = 0f;
            p.VelX = 0f;
            p.Grid.Temperature[0, 0] = 120f;
            // H upgrades active Q HoT!
            Assert.True(state.TryStartStoredRepairChannel(p.Id, FieldRepairKind.InstantCoreKit));
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.RepairChannelKind);

            // Move at 1.0s -> cancels cleanly, keeps Nanokit charge
            for (int t = 0; t < 60; t++)
            {
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.InRange(p.RepairChannelElapsedSec, 0.99f, 1.01f);
            p.ThrottleCmd = 1.0f;
            state.StepRepairChannels(ArenaSession.FixedDt);
            Assert.Equal(FieldRepairKind.None, p.RepairChannelKind);
            Assert.Equal((byte)1, p.StoredNanokits);
            Assert.Equal(FieldRepairKind.SlowPatch, p.ActiveHoTKind);

            // Restart stationary H and complete 2.0s -> upgrades active Q to 12s Nanokit + -25C cooling
            p.ThrottleCmd = 0f;
            Assert.True(state.TryStartStoredRepairChannel(p.Id, FieldRepairKind.InstantCoreKit));
            for (int t = 0; t < 120; t++)
            {
                state.StepRepairChannels(ArenaSession.FixedDt);
            }
            Assert.Equal(FieldRepairKind.None, p.RepairChannelKind);
            Assert.Equal((byte)0, p.StoredNanokits);
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.ActiveHoTKind);
            Assert.InRange(p.ActiveHoTRemainingSec, 11.9f, 12.1f);
            Assert.InRange(p.Grid.Temperature[0, 0], 94.9f, 95.1f);

            // 3. Q does NOT downgrade active H (and keeps Patch charge)
            Assert.False(state.TryStartStoredRepairChannel(p.Id, FieldRepairKind.SlowPatch));
            Assert.Equal((byte)1, p.StoredRepairPatches);
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.ActiveHoTKind);
            state.ApplyFieldRepair(p, FieldRepairKind.SlowPatch);
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.ActiveHoTKind);
            Assert.InRange(p.ActiveHoTRemainingSec, 11.9f, 12.1f);

            // 4. Damage during Nanokit HoT pauses it for 2.0s, then resumes after
            p.NotifyRepairDamage(armorDamage: 2f, coreDamage: 0f);
            Assert.InRange(p.ActiveHoTPauseSec, 1.99f, 2.01f);
            float coreWhilePaused = p.Grid.CoreHp;
            float remWhilePaused = p.ActiveHoTRemainingSec;
            for (int t = 0; t < 60; t++) // 1.0s paused
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.InRange(p.ActiveHoTPauseSec, 0.99f, 1.01f);
            Assert.Equal(coreWhilePaused, p.Grid.CoreHp);
            Assert.Equal(remWhilePaused, p.ActiveHoTRemainingSec);

            for (int t = 0; t < 90; t++) // 1.5s more (1.0s left of pause + 0.5s resumed healing)
            {
                state.StepFieldRepairs(ArenaSession.FixedDt);
            }
            Assert.Equal(0f, p.ActiveHoTPauseSec);
            Assert.True(p.ActiveHoTRemainingSec < remWhilePaused - 0.45f);
            Assert.True(p.Grid.CoreHp > coreWhilePaused);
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
        public void SnapshotCodecV13_RoundTripsSplitHealInputFlagsAndCorePvsHoTState()
        {
            Assert.Equal((ushort)13, ServerMatchHost.ProtocolVersion);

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
                    UseRepairPatch: true,
                    ExplicitDropId: 777,
                    UseRepairSeq: 19,
                    UseNanokit: true),
                InteractSeq: 33);

            byte[] encodedInput = SnapshotCodec.EncodeClientInput(pkt);
            Assert.Equal(41, encodedInput.Length);
            Assert.Equal((byte)16, (byte)(encodedInput[31] & 16));
            Assert.Equal((byte)32, (byte)(encodedInput[31] & 32));
            Assert.True(SnapshotCodec.TryDecodeClientInput(encodedInput, out var decodedInput));
            Assert.True(decodedInput.Input.InteractHold);
            Assert.True(decodedInput.Input.UseRepairPatch);
            Assert.True(decodedInput.Input.UseNanokit);
            Assert.Equal((ushort)777, decodedInput.Input.ExplicitDropId);
            Assert.Equal((byte)19, decodedInput.Input.UseRepairSeq);

            var state = new MatchState(seed: 3806, ArenaMapKind.Desert, skipInitialDrop: true);
            var c = state.Contenders[0];
            c.StoredNanokits = 2;
            c.StoredRepairPatches = 5;
            c.ChassisSwapChannelSec = 0.21f;
            c.RepairChannelKind = FieldRepairKind.InstantCoreKit;
            c.RepairChannelElapsedSec = 1.0f;
            c.ActiveHoTKind = FieldRepairKind.InstantCoreKit;
            c.ActiveHoTRemainingSec = 10.5f;
            c.ActiveHoTPauseSec = 1.65f;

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
            Assert.InRange(decodedRepFrac, 0.48f, 0.52f); // 1.0 / 2.0 = 0.50
            Assert.Equal(FieldRepairKind.InstantCoreKit, (FieldRepairKind)((decodedPvs.LocalHoTStatePacked >> 6) & 0x03));
            float decodedPause = (decodedPvs.LocalHoTStatePacked & 0x3F) * 0.05f;
            Assert.InRange(decodedPause, 1.60f, 1.70f);
            Assert.InRange(decodedPvs.LocalHoTRemainingSec, 10.4f, 10.6f);
        }

        [Fact]
        public void SplitDualHoT_NegativeChecks_ZeroDamageAndOverheatNoPause_SameTickFallback_AndSeqOverwrite()
        {
            using var session = new ArenaSession(seed: 3807, ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var p = state.Contenders[0];
            for (int i = 1; i < state.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -620f + i * 8f, -620f);
                session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
            }

            // 1. Zero-damage hit and overheat do NOT pause an active Nanokit HoT
            p.Grid.ApplyReplicatedCoreHp(p.Grid.MaxCoreHp * 0.50f);
            state.ApplyFieldRepair(p, FieldRepairKind.InstantCoreKit);
            Assert.Equal(FieldRepairKind.InstantCoreKit, p.ActiveHoTKind);
            Assert.Equal(0f, p.ActiveHoTPauseSec);

            var zeroHit = p.Grid.ApplyHit(0f, 0f, 0.5f, damage: 0f, heatTransfer: 10f);
            p.NotifyRepairDamage(zeroHit.ArmorDamage, zeroHit.CoreDamage);
            Assert.Equal(0f, p.ActiveHoTPauseSec);

            for (int y = 0; y < p.Grid.Spec.Height; y++)
            {
                for (int x = 0; x < p.Grid.Spec.Width; x++)
                {
                    if (p.Grid.Spec.IsActive(x, y))
                    {
                        p.Grid.Temperature[x, y] = 160f;
                    }
                }
            }
            p.Grid.StepHeat(0.1f);
            Assert.Equal(0f, p.ActiveHoTPauseSec);
            p.ActiveHoTKind = FieldRepairKind.None;
            p.ActiveHoTRemainingSec = 0f;

            // 2. H (failing precondition on moving) + Q on same tick still fires Q
            p.StoredNanokits = 1;
            p.StoredRepairPatches = 1;
            p.ThrottleCmd = 1.0f;
            p.VelX = 8.0f;
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                Throttle: 1.0f, Steer: 0f, AimWorldX: p.X, AimWorldZ: p.Z + 10f,
                Fire: false, InteractPickup: false, Brake: false,
                UseRepairPatch: true, UseNanokit: true, UseRepairSeq: 1));
            Assert.Equal(FieldRepairKind.SlowPatch, p.RepairChannelKind);

            // Reset & test H (0 Nanokits) + Q on same tick while stationary still fires Q
            p.RepairChannelKind = FieldRepairKind.None;
            p.RepairChannelElapsedSec = 0f;
            p.StoredNanokits = 0;
            p.StoredRepairPatches = 1;
            p.ThrottleCmd = 0f;
            p.VelX = 0f;
            MatchRules.ApplyHumanInput(state, 0, new PlayerInput(
                Throttle: 0f, Steer: 0f, AimWorldX: p.X, AimWorldZ: p.Z + 10f,
                Fire: false, InteractPickup: false, Brake: true,
                UseRepairPatch: true, UseNanokit: true, UseRepairSeq: 2));
            Assert.Equal(FieldRepairKind.SlowPatch, p.RepairChannelKind);

            // 3. SetHumanInput with H seq=1 then Q seq=2 before Step() fires Q (never leaks H)
            p.RepairChannelKind = FieldRepairKind.None;
            p.RepairChannelElapsedSec = 0f;
            p.LastAppliedUseRepairSeq = 0;
            p.StoredNanokits = 1;
            p.StoredRepairPatches = 1;
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f, Steer: 0f, AimWorldX: 0f, AimWorldZ: 10f,
                Fire: false, InteractPickup: false, Brake: true,
                UseRepairPatch: false, UseNanokit: true, UseRepairSeq: 1));
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f, Steer: 0f, AimWorldX: 0f, AimWorldZ: 10f,
                Fire: false, InteractPickup: false, Brake: true,
                UseRepairPatch: true, UseNanokit: false, UseRepairSeq: 2));
            session.Step();
            Assert.Equal(FieldRepairKind.SlowPatch, p.RepairChannelKind);
        }
    }
}
