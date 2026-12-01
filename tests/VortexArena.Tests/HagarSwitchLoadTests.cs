using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Issue #33: the Hagar's charged secondary must fire a salvo, not a stream of
/// uncharged rockets, and a weapon switch during WS_INUSE must not leave the
/// outgoing Hagar charging/shooting behind the next weapon's viewmodel.
/// </summary>
[Collection("GlobalState")]
public class HagarSwitchLoadTests : IDisposable
{
    public void Dispose() => MutatorActivation.DeactivateAll();

    private sealed class TestFacade : IEngineServices
    {
        public EngineServices Inner { get; } = new(new CollisionWorld());
        public MutableClock GameClock { get; } = new();
        public ITraceService Trace => Inner.Trace;
        public IEntityService Entities => Inner.Entities;
        public ICvarService Cvars => Inner.Cvars;
        public ISoundService Sound => Inner.Sound;
        public IModelService Models => Inner.Models;
        public IGameClock Clock => GameClock;
    }

    private static (TestFacade f, Entity p, Hagar hagar, Weapon mortar, WeaponSlotState st, List<string> sounds) Setup()
    {
        var f = new TestFacade();
        Api.Services = f;
        VehicleCommon.GameStopped = false;
        GameRegistries.Reset();
        StatusEffectsCatalog.RegisterAll();
        GameRegistries.Bootstrap();
        Combat.System = new DamageSystem();
        MutatorActivation.Apply();

        var hagar = (Hagar)Weapons.ByName("hagar")!;
        Weapon mortar = Weapons.ByName("mortar")!;
        Assert.True(hagar.SecondaryEnabled);
        Assert.True(hagar.SecondaryLoad);
        Assert.Equal(4f, hagar.Secondary.LoadMax);

        Entity p = f.Entities.Spawn();
        p.ClassName = "player";
        p.Flags = EntFlags.Client;
        p.Health = 100;
        p.SetResourceExplicit(ResourceType.Health, 100f);
        p.SetResourceExplicit(ResourceType.Rockets, 40f);
        Inventory.GiveWeapon(p, hagar);
        Inventory.GiveWeapon(p, mortar);
        Inventory.SwitchWeapon(p, hagar);

        var sounds = new List<string>();
        f.Inner.SoundImpl.Broadcast += e => { if (!e.Stop) sounds.Add(e.Sample); };
        return (f, p, hagar, mortar, p.WeaponState(new WeaponSlot(0)), sounds);
    }

    [Fact]
    public void HeldSecondaryLoadsFourRocketsAndReleasesOneSalvo()
    {
        var (f, p, hagar, _, st, sounds) = Setup();
        float now = 1f;
        void Tick(int frames, bool secondary)
        {
            for (int i = 0; i < frames; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput { ButtonAttack2 = secondary, FrameTime = 1f / 72f });
                now += 1f / 72f;
            }
        }

        Tick(72, secondary: false);  // wait for the initial raise
        Assert.Equal(WeaponFireState.Ready, st.State);
        Tick(120, secondary: true);  // stock 0.5 sec per rocket, max 4
        Assert.Equal(4, st.HagarLoad);
        Assert.Equal(36f, p.GetResource(ResourceType.Rockets));

        // Each loading tick reserves ONE rocket; nothing has fired while ATCK2 was held.
        Assert.Equal(4, sounds.Count(s => s == "weapons/hagar_load.wav"));
        Assert.DoesNotContain("weapons/hagar_fire.wav", sounds);

        Tick(1, secondary: false);
        Assert.Equal(0, st.HagarLoad);
        Assert.Equal(1, sounds.Count(s => s == "weapons/hagar_fire.wav"));
        Assert.Equal(4, f.Entities.FindByClass("missile").Count(m => m.NetName == "hagar" && m.Owner == p));
        Assert.Equal(36f, p.GetResource(ResourceType.Rockets)); // consumed at load, not again at release
        // QC weapon_thinkf(WFRAME_FIRE2, load_animtime): both the local host's
        // ATTACK_FINISHED edge and remote viewmodel's FIRE2 state must be visible.
        Assert.Equal(Weapon.WFrameFire2, st.FireAnimFrame);
        Assert.True(st.AttackFinished > f.GameClock.Time);
        Assert.Equal(WeaponFireState.InUse, st.State);
        Assert.Equal(0.2f, hagar.Secondary.LoadAnimtime);

        // Fire2 lasts only load_animtime (0.2s), while the reload/refire gate is 0.5s.
        Tick(16, secondary: false);
        Assert.Equal(WeaponFireState.Ready, st.State);
        Assert.True(st.AttackFinished > f.GameClock.Time);
        Assert.Equal(1, sounds.Count(s => s == "weapons/hagar_fire.wav"));
    }

    [Fact]
    public void PartialChargeReleasesExactlyItsLoadedRocketCount()
    {
        var (f, p, _, _, st, sounds) = Setup();
        float now = 1f;
        void Tick(int frames, bool primary, bool secondary)
        {
            for (int i = 0; i < frames; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput
                {
                    ButtonAttack1 = primary, ButtonAttack2 = secondary, FrameTime = 1f / 72f,
                });
                now += 1f / 72f;
            }
        }

        Tick(72, false, false);
        Tick(43, false, true); // two charge ticks (at time 2.0 and 2.5), not four
        Assert.Equal(2, st.HagarLoad);
        Assert.Equal(38f, p.GetResource(ResourceType.Rockets));
        Assert.DoesNotContain("weapons/hagar_fire.wav", sounds);
        Tick(1, false, false);
        Assert.Equal(0, st.HagarLoad);
        Assert.Equal(2, f.Entities.FindByClass("missile").Count(m => m.NetName == "hagar" && m.Owner == p));
        Assert.Equal(1, sounds.Count(s => s == "weapons/hagar_fire.wav"));
        Assert.Equal(Weapon.WFrameFire2, st.FireAnimFrame);
    }

    [Fact]
    public void PrimaryWhileChargingAbortsAndRefundsInsteadOfFiring()
    {
        var (f, p, _, _, st, sounds) = Setup();
        float now = 1f;
        void Tick(int frames, bool primary, bool secondary)
        {
            for (int i = 0; i < frames; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput
                {
                    ButtonAttack1 = primary, ButtonAttack2 = secondary, FrameTime = 1f / 72f,
                });
                now += 1f / 72f;
            }
        }

        Tick(72, false, false);
        Tick(43, false, true);
        Assert.Equal(2, st.HagarLoad);
        Tick(1, true, true);
        Assert.Equal(0, st.HagarLoad);
        Assert.True(st.HagarLoadBlock); // must release alt fire to start a new charge
        Assert.Equal(40f, p.GetResource(ResourceType.Rockets));
        Assert.DoesNotContain("weapons/hagar_fire.wav", sounds);
        Assert.Empty(f.Entities.FindByClass("missile").Where(m => m.NetName == "hagar"));
        Tick(1, false, false);
        Assert.False(st.HagarLoadBlock);
    }

    [Fact]
    public void SwitchingWhileHoldingLoadedSecondaryReleasesOnceAndStopsCharging()
    {
        var (f, p, hagar, mortar, st, sounds) = Setup();
        float now = 1f;
        void Tick(int frames, bool secondary)
        {
            for (int i = 0; i < frames; i++)
            {
                f.GameClock.Time = now;
                WeaponFireDriver.Frame(p, new MovementInput { ButtonAttack2 = secondary, FrameTime = 1f / 72f });
                now += 1f / 72f;
            }
        }

        Tick(72, secondary: false);
        Tick(55, secondary: true); // load at least two rockets; slot becomes WS_INUSE
        Assert.True(st.HagarLoad >= 2);
        Assert.Equal(WeaponFireState.InUse, st.State);
        Assert.Equal(hagar.RegistryId, st.CurrentWeaponId);

        Inventory.SwitchWeapon(p, mortar);
        Tick(1, secondary: true); // the button is STILL held while the switch is requested

        // Stock Hagar drop delay can be zero; the scheduled drop think may already
        // advance from Drop to Clear in this SAME tick. Both prove WS_INUSE is gone.
        Assert.True(st.State is WeaponFireState.Drop or WeaponFireState.Clear,
            $"Expected dropping/clear after Hagar discharge, got {st.State}");
        Assert.Equal(0, st.HagarLoad);                // wr_gonethink fired the loaded salvo
        Assert.Equal(1, sounds.Count(s => s == "weapons/hagar_fire.wav"));
        Assert.Equal(Weapon.WFrameFire2, st.FireAnimFrame);
        Assert.True(st.AttackFinished > f.GameClock.Time);

        Tick(12, secondary: true); // still held during the outgoing weapon's drop
        Assert.Equal(0, st.HagarLoad); // no new Hagar rockets accumulate behind the new model
        Assert.Equal(1, sounds.Count(s => s == "weapons/hagar_fire.wav"));

        Tick(110, secondary: false);
        Assert.Equal(mortar.RegistryId, st.CurrentWeaponId);
        Assert.Equal(WeaponFireState.Ready, st.State);
        Assert.Equal(1, sounds.Count(s => s == "weapons/hagar_fire.wav"));
    }
}
