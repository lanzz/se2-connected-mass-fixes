using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.GameSystems.Movement;
using Keen.Game2.Simulation.GameSystems.RangedAffectGenerators.Gravity;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Movement;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Data;
using Keen.VRage.Physics.Utils;
using SE2Core;

namespace SE2ConnectedMassFix.Game;

/// <summary>
/// The game computes dampeners, hover and gyro torque from the mass of the one grid that has the
/// thrusters, and applies the result to that grid only. Everything joined to it hangs off the joints:
/// the ship sags (nobody cancels the subgrids' weight) and pistons stretch and rebound (the joint
/// alone has to accelerate what's on the end). This makes the calculation use the whole ship:
///
///  1. Thrust: spare thrust also brakes and holds up the grids without thrusters. Dampeners brake the motion
///     of everything together, not the swing of the thrusting grid while the whole turns.
///  2. Gravity: that lift is taken off the carried grids' gravity, like the game does for the main grid.
///  3. Gyros: torque is planned for the whole ship's inertia.
///  4. Every push from thrusters or gyros moves all grids together instead of only the pushing one.
///
/// Forces never exceed what the thrusters and gyros can give, and total momentum is unchanged by (4).
/// </summary>
internal static class MassFix
{
    private const float Dt = 1f / 60f;
    /// <summary>A bigger velocity change in one tick is a teleport or a velocity being set, not a push.</summary>
    private const float MaxPush = 20f;

    private delegate Thrust6Directions MaxThrustsFn(in MaxThrustData thrustData, Vector3 linearVelocityLocal,
        in Vector3 gravityLocal, MovementDefinition movement, bool superDampeners, IVelocityLimitProvider limitProvider);
    private delegate Vector3 InertiaDampeningFn(in RigidBodyMassProperties massData, Vector3 linearVelocityLocal,
        float dampenerMinSpeedFactor, float dampenerMaxSpeedFactor, float dampenerMinSpeed);
    private delegate ref VelocityPair PairRef(Scene scene, DEntity entity);
    private delegate ref Vector3 VectorRef(Scene scene, DEntity entity);

    [StructLayout(LayoutKind.Sequential)]
    private struct VelocityPair { public Vector3 Linear, Angular; }

    private static MaxThrustsFn _maxThrusts = null!;
    private static InertiaDampeningFn _inertiaDampening = null!;
    private static PairRef _accumulated = null!, _lastStep = null!;
    private static VectorRef _gyroImpulse = null!;
    private static Func<object, Scene> _boxedScene = null!;
    private static FieldInfo? _contextComponent, _stockEnabled;

    private static volatile Scene? _scene;       // the server scene, while the fix applies to it
    private static volatile bool _stockChecked, _stockSharesImpulses;
    private static IVelocityLimitProvider _limits = null!;
    private static long _tick;

    public static void Declare(Feature f)
    {
        const string propagation = "Keen.VRage.Physics.Components.ImpulsePropagationSystemSessionComponent";
        var gyros = typeof(GridGyroscopesComponent);
        var gravity = typeof(GravityGeneratorComponent);

        var maxThrusts = f.NeedMethod(typeof(ThrustComponent), "ComputeMaxThrusts") as MethodInfo;
        var dampening = f.NeedMethod(typeof(ThrustComponent), "ComputeInertiaDampening") as MethodInfo;
        var accumulated = f.NeedType("Keen.VRage.Physics.Components.AccumulatedVelocityData");
        var lastStep = f.NeedType("Keen.VRage.Physics.Components.LastStepVelocityData");
        var gyroData = f.NeedType(gyros.FullName + "+ActiveGridGyroscopeData");
        var context = f.NeedType(propagation + "+Context");
        _contextComponent = f.NeedField(context, "Component");
        _stockEnabled = f.NeedField(propagation, "_enabled");

        f.Need("thrust helper signatures", () =>
        {
            _maxThrusts = maxThrusts!.CreateDelegate<MaxThrustsFn>();
            _inertiaDampening = dampening!.CreateDelegate<InertiaDampeningFn>();
            return true;
        });
        // These are read through a struct of our own with the same layout, so check the layout.
        f.Need("velocity data layout", () => HasFields(accumulated, "LinearVelocity", "AngularVelocity")
                                          && HasFields(lastStep, "LinearVelocity", "AngularVelocity"));
        f.Need("gyroscope data layout", () => HasFields(gyroData, "ComputedGyroscopePerFrame"));
        f.Need("EntityData layout", () => typeof(EntityData<RigidBodyData>)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is [{ } only] && only.FieldType == typeof(Scene));
        f.Need("internal data access", () =>
        {
            _accumulated = Access<PairRef>(accumulated!, nameof(DataAccess<int>.Pair));
            _lastStep = Access<PairRef>(lastStep!, nameof(DataAccess<int>.PairRead));
            _boxedScene = Access<Func<object, Scene>>(gyroData!, nameof(DataAccess<int>.BoxedScene));
            _gyroImpulse = Access<VectorRef>(gyroData!, nameof(DataAccess<int>.Vector));
            return true;
        });

        f.Prefix(typeof(Scene), "Tick", typeof(MassFix), nameof(TickPrefix));
        f.Prefix(typeof(ThrustComponent), "ComputeThrust", typeof(MassFix), nameof(ThrustPrefix));
        f.Postfix(typeof(ThrustComponent), "ComputeThrust", typeof(MassFix), nameof(ThrustPostfix));
        f.Postfix(gravity, "UpdateCustomGravity", typeof(MassFix), nameof(GravityPostfix));
        // UpdateCustomGravity is small enough to be inlined into its caller in the shipped (ReadyToRun)
        // DLL, and then the patch above would never run. Patching the caller too makes the runtime
        // compile it again, now with a real call. Must stay after the line above.
        f.Postfix(gravity, "UpdateCustomGravity_InvocationStub", typeof(MassFix), nameof(Recompile));
        f.Postfix(gyros, "ComputeTorqueAngular", typeof(MassFix), nameof(GyroAngularPostfix));
        f.Prefix(gyros, "ComputeTorqueTarget", typeof(MassFix), nameof(GyroTargetPrefix), pick: IsGyroJob);
        f.Postfix(gyros, "ComputeTorqueTarget", typeof(MassFix), nameof(GyroTargetPostfix), pick: IsGyroJob);
        f.Postfix(propagation, "CollectAndAccumulateGameInputs", typeof(MassFix), nameof(SharePushPostfix));
    }

    private static bool IsGyroJob(MethodBase m) => m.GetParameters().Any(p => p.Name == "targetData");

    // ------------------------------------------------------------------ session and tick

    /// <summary>Server thread (its own thread in single player), before the scene's jobs.</summary>
    private static void TickPrefix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(server.Scene, __instance))
            return;

        // Changes how ships fly for everyone, so single player only.
        if (GameFeatureConfig.MultiplayerEnabled)
        {
            _scene = null;
            return;
        }

        if (!ReferenceEquals(_attached, server))
        {
            _scene = null;
            _limits = server.Get<IVelocityLimitProvider>();
            Assemblies.Attach(server.Get<IPhysics>());
            _attached = server;
        }

        _tick++;
        Assemblies.Update(server);
        _scene = __instance;
        Assemblies.ShareGyros(__instance);
        Assemblies.FindSwing(__instance);

        // The game only recomputes a grid's gravity when the planet's pull changes. Ask for it every
        // tick on carried grids, so the lift follows the thrusters (and is gone when they stop).
        foreach (var ship in Assemblies.Ships)
            foreach (var m in ship.Members)
                if (m.Carried)
                    Assemblies.RefreshGravity(__instance, m.Entity);
    }

    private static Session? _attached;

    public static void DeclareRestore(Feature f)
        => f.Prefix(typeof(Scene), "Tick", typeof(MassFix), nameof(RestorePrefix));

    /// <summary>If an error switches the fix off mid-flight, its own hooks are gone. This separate
    /// feature then gives the carried grids their normal gravity back, on the server's thread.</summary>
    private static void RestorePrefix(Scene __instance)
    {
        if (Hooks.Fix.On || !ReferenceEquals(_scene, __instance))
            return;
        _scene = null;
        foreach (var ship in Assemblies.Ships)
            foreach (var m in ship.Members)
                if (m.Carried)
                    Assemblies.RefreshGravity(__instance, m.Entity);
        Log.Write("The fix is off after an error - normal gravity restored on attached grids.");
    }

    /// <summary>1 Hz tick: let go of a world that was closed.</summary>
    public static void Detach()
    {
        if (Sessions.Server != null || _attached == null)
            return;
        _scene = null;
        _attached = null;
        Assemblies.Attach(null);
    }

    // ------------------------------------------------------------------ 1. thrust

    /// <summary>
    /// Also keeps a docked ship from braking while someone flies the ship it's docked to. Only what this
    /// calculation is given changes; the ship's dampener setting, which the HUD shows, stays as it is.
    /// With the pilot's dampeners on, it "matches the speed" of itself: nothing to brake, but it still
    /// holds up its own weight. With them off, it doesn't dampen at all.
    /// </summary>
    private static void ThrustPrefix(DEntity entity, EntityData<ActiveThrustData> activeThrustData, Optional<CustomGravity> gravityData,
        ref Optional<DampeningData> dampeningData, ref Optional<RelativeDampeningData> relativeData, out Vector3 __state)
    {
        __state = gravityData.HasValue ? gravityData.Value.Value : Vector3.Zero;
        if (!dampeningData.HasValue || !Applies(activeThrustData, entity, out var member) || !member.QuietThrust)
            return;
        if (member.Ship.PilotDampens)
            relativeData = new Optional<RelativeDampeningData>(in member.Self);
        else
            dampeningData = default;
    }

    private static void ThrustPostfix(DEntity entity, in MaxThrustData thrustData, in WorldTransform worldTransform,
        in RigidBodyData rigidBodyData, in ControlData controlData, in RigidBodyMassProperties massData,
        Optional<OverriddenThrustData> overrideThrustData, Optional<DampeningData> dampeningData,
        Optional<RelativeDampeningData> relativeData, EntityData<ActiveThrustData> activeThrustData,
        Writable<VoluntaryThrustData> voluntaryThrustData, EntityData<RigidBodyData> targetBodies,
        Optional<CustomGravity> gravityData, in MovementData movementData, Vector3 __state)
    {
        if (!Applies(activeThrustData, entity, out var member))
            return;
        // Not for a quiet docked ship: it doesn't brake at all. Nor when matching the speed of a grid that's joined
        // to this one: they swing together.
        bool rebrake = dampeningData.HasValue && !member.QuietThrust && member.Swing != Vector3.Zero
            && !(relativeData.HasValue && Assemblies.TryGet(relativeData.Value.Target, out var matched) && ReferenceEquals(matched.Ship, member.Ship));
        if (member.ExtraMass <= 0f && member.DampMass <= 0f && !rebrake)
            return;

        MovementDefinition movement = movementData.Definition.Value;
        Vector3 velocity = rigidBodyData.LinearVelocity;
        if (dampeningData.HasValue && relativeData.HasValue && targetBodies.TryReadFrom(relativeData.Value.Target, out var target))
            velocity -= target.LinearVelocity;
        velocity = WorldTransform.TransformDirectionInv(velocity, worldTransform);
        Vector3 gravity = WorldTransform.TransformDirectionInv(__state, worldTransform);

        // What the game just did for this grid alone.
        Thrust6Directions available = _maxThrusts(in thrustData, velocity, in gravity, movement, movementData.SuperDampeners, _limits);
        Vector3 liftAcceleration = gravityData.HasValue ? gravityData.Value.Value - __state : Vector3.Zero;
        Vector3 ownLift = WorldTransform.TransformDirectionInv(liftAcceleration, worldTransform) * massData.Mass;
        Vector3 ownForce = activeThrustData.TryReadFrom(entity, out var applied) ? applied.ComputedThrustPerFrame / Dt : Vector3.Zero;

        // Braking, for this grid and the carried mass; like the game, not on axes the pilot or an override pushes.
        float ratio = member.ExtraMass / massData.Mass;
        Vector3 damp = Vector3.Zero, keptForce = ownForce;
        Vector3 forced = overrideThrustData.HasValue ? overrideThrustData.Value.DirectionalThrust : Vector3.Zero;
        if (dampeningData.HasValue)
        {
            Vector3 input = controlData.Movement;
            bool busyX = Busy(input.X, forced.X), busyY = Busy(input.Y, forced.Y), busyZ = Busy(input.Z, forced.Z);
            Vector3 brake = Braking(in massData, velocity, movement);
            if (rebrake)
            {
                // The game has just braked this grid's own motion. Brake what all of it does together instead.
                var before = available;
                Vector3 gamesBrake = brake;
                velocity -= WorldTransform.TransformDirectionInv(member.Swing, worldTransform);
                available = _maxThrusts(in thrustData, velocity, in gravity, movement, movementData.SuperDampeners, _limits);
                brake = Braking(in massData, velocity, movement);
                if (!busyX)
                    ownForce.X = ShareMath.Rebrake(ownForce.X, ownLift.X, gamesBrake.X, brake.X,
                        before.Positive.X, before.Negative.X, available.Positive.X, available.Negative.X);
                if (!busyY)
                    ownForce.Y = ShareMath.Rebrake(ownForce.Y, ownLift.Y, gamesBrake.Y, brake.Y,
                        before.Positive.Y, before.Negative.Y, available.Positive.Y, available.Negative.Y);
                if (!busyZ)
                    ownForce.Z = ShareMath.Rebrake(ownForce.Z, ownLift.Z, gamesBrake.Z, brake.Z,
                        before.Positive.Z, before.Negative.Z, available.Positive.Z, available.Negative.Z);
            }
            damp = brake * (member.DampMass / massData.Mass);
            if (busyX) damp.X = 0f;
            if (busyY) damp.Y = 0f;
            if (busyZ) damp.Z = 0f;
        }

        var share = ShareMath.Share(ownLift, ownForce, damp, available.Positive, available.Negative, ratio);
        Vector3 force = share.OwnForce + share.Damp;
        if (!force.IsValid() || !share.Lift.IsValid())
            return;

        if (force != keptForce)
            activeThrustData[entity].ComputedThrustPerFrame = force * Dt;
        member.LiftWorld = WorldTransform.TransformDirection(share.Lift, worldTransform);
        member.LiftTick = _tick;

        // Flames and fuel follow this value (a fraction of max thrust), so carrying is not free.
        if (rebrake)
        {
            // Without thruster override, which the game shows separately.
            Vector3 all = ownLift + force + share.Lift - forced, most = thrustData.Regular.SignSelectAbs(in all);
            voluntaryThrustData.WritableValue.VoluntaryThrust = new(Fraction(all.X, most.X), Fraction(all.Y, most.Y), Fraction(all.Z, most.Z));
            return;
        }
        Vector3 added = force - ownForce + share.Lift;
        Vector3 max = thrustData.Regular.SignSelectAbs(in added);
        Vector3 fraction = new(Fraction(added.X, max.X), Fraction(added.Y, max.Y), Fraction(added.Z, max.Z));
        if (fraction != Vector3.Zero)
            voluntaryThrustData.WritableValue.VoluntaryThrust += fraction;

        static Vector3 Braking(in RigidBodyMassProperties mass, Vector3 velocity, MovementDefinition movement) =>
            _inertiaDampening(in mass, velocity, movement.ThrusterDampenerMinSpeedFactor,
                movement.ThrusterDampenerMaxSpeedFactor, movement.ThrusterDampenerCurveMinSpeed);
        static bool Busy(float input, float forced) => MathF.Abs(input) > 0.001f || MathF.Abs(forced) > 0.001f;
        static float Fraction(float value, float max) => max > 0f ? value / max : 0f;
    }

    // ------------------------------------------------------------------ 2. gravity of carried grids

    private static void GravityPostfix(DEntity affectedEntity, Optional<GravityEffectData> gravityEffect,
        ref CustomGravity customGravity, EntityData<CustomGravity> customGravities)
    {
        // With no gravity the game has just removed the data that customGravity points to.
        if (!gravityEffect.HasValue || gravityEffect.Value.GravitySum == Vector3.Zero)
            return;
        if (!Applies(customGravities, affectedEntity, out var member) || !member.Carried)
            return;
        Vector3 lift = member.Ship.CarriedLift(_tick);
        if (lift.IsValid())
            customGravity.Value += lift;
    }

    private static void Recompile() { }

    // ------------------------------------------------------------------ 3. gyros

    // The gyro jobs' own data type is private, so the job's accessor arrives boxed ("object gridGyros")
    // and is only used to learn which world the job runs for.

    /// <summary>Rotation by speed (keys, or stopping). The game's result turns this grid alone at the
    /// wanted rate; raise it to turn the whole ship at that rate, as far as the gyros' torque goes.</summary>
    private static void GyroAngularPostfix(DEntity grid, WorldTransform transform, AngularControlData angularData,
        in RigidBodyData rigidBodyData, in MaxTorqueData maxTorqueData, in MovementData movementData, object gridGyros)
    {
        if (!Applies(gridGyros, grid, out var scene, out var member))
            return;
        ref Vector3 impulse = ref _gyroImpulse(scene, grid);
        if (Unsafe.IsNullRef(ref impulse))
            return;

        Vector3 current = WorldTransform.TransformDirectionInv(rigidBodyData.AngularVelocity, transform);
        Vector3 target = angularData.TargetAngularVelocity;
        float braking = movementData.Definition.Value.AngularGyroRotation.TorqueDampenerPowerMultiplier;
        Vector3 limit = new Vector3(
            ShareMath.IsReturningToZero(current.X, target.X) ? braking : 1f,
            ShareMath.IsReturningToZero(current.Y, target.Y) ? braking : 1f,
            ShareMath.IsReturningToZero(current.Z, target.Z) ? braking : 1f) * (maxTorqueData.MaxTorque * Dt);
        Vector3 whole = ShareMath.LimitEvenly(impulse / member.InertiaRatio * member.GyroShare, limit);
        if (whole.IsValid())
            impulse = whole;
    }

    /// <summary>Rotation towards a direction (mouse). The game plans when to start braking from how fast
    /// this grid alone can turn. Lowering the planned torque by own/whole inertia gives it the real
    /// acceleration of the ship; the postfix then turns the planned motion back into real torque, which
    /// never ends up above the original limit.</summary>
    private static void GyroTargetPrefix(DEntity grid, ref TargetControlData targetData, object gridGyros, out Vector3 __state)
    {
        __state = Vector3.Zero;
        if (!Applies(gridGyros, grid, out var scene, out var member))
            return;
        targetData.PerAxisDampeningMultiplier *= member.InertiaRatio * MathF.Max(member.GyroShare, 0.01f);
        ref Vector3 before = ref _gyroImpulse(scene, grid);
        if (!Unsafe.IsNullRef(ref before))
            __state = before;
    }

    private static void GyroTargetPostfix(DEntity grid, object gridGyros, Vector3 __state)
    {
        if (!Applies(gridGyros, grid, out var scene, out var member))
            return;
        ref Vector3 impulse = ref _gyroImpulse(scene, grid);
        if (member.QuietGyros && !Unsafe.IsNullRef(ref impulse))
        {
            impulse = Vector3.Zero;
            return;
        }
        // Unchanged = the game bailed out without computing; scaling the old value again would grow it.
        if (Unsafe.IsNullRef(ref impulse) || impulse == __state)
            return;
        Vector3 whole = impulse / member.InertiaRatio;
        if (whole.IsValid())
            impulse = whole;
    }

    // ------------------------------------------------------------------ 4. move all grids together

    /// <summary>
    /// The game has a job for this ("impulse propagation"), but ships it switched off, and it ignores
    /// pushes under 0.1 m/s per tick. While it's off the job still runs for every changed grid and does
    /// nothing, and a second job applies whatever was added to the accumulators. So the work is done
    /// here, in the job that is allowed to write them.
    /// </summary>
    private static void SharePushPostfix(DEntity mainEntity, RigidBodyData rbData,
        EntityData<RigidBodyMassProperties> masses, EntityData<WorldTransform> transforms, object context)
    {
        if (!Applies(masses, mainEntity, out var member))
            return;
        if (!_stockChecked)
        {
            // If a game update switches its own version on, leave this part to it.
            _stockSharesImpulses = _stockEnabled!.GetValue(_contextComponent!.GetValue(context)) is true;
            _stockChecked = true;
        }
        if (_stockSharesImpulses)
            return;

        var scene = SceneOf(masses);
        ref VelocityPair last = ref _lastStep(scene, mainEntity);
        if (Unsafe.IsNullRef(ref last))
            return;
        Vector3 linear = rbData.LinearVelocity - last.Linear;
        Vector3 angular = rbData.AngularVelocity - last.Angular;
        if (linear == Vector3.Zero && angular == Vector3.Zero)
            return;
        // The job that applies the accumulators overwrites the velocity, so every grid of the ship has
        // to put its own change in, even when that change isn't shared (a gun's recoil, a wheel's spin).
        if (!member.Pusher || linear.LengthSquared() > MaxPush * MaxPush || !linear.IsValid() || !angular.IsValid())
        {
            Add(scene, mainEntity, linear, angular);
            return;
        }

        WorldTransform transform = transforms.ReadFrom(mainEntity);
        RigidBodyMassProperties own = masses.ReadFrom(mainEntity);
        Vector3 shipAngular = PhysicsUtils.RescaleAngularVelocity(in transform, in own, in member.Combined, angular);
        Vector3 shipLinear = linear * (member.Mass / member.Ship.TotalMass);
        if (!shipAngular.IsValid() || !shipLinear.IsValid())
        {
            Add(scene, mainEntity, linear, angular);
            return;
        }

        // Rigid motion about the ship's centre of mass.
        Vector3D centre = WorldTransform.Transform((Vector3D)member.Combined.CenterOfMass, in transform);
        foreach (var other in member.Ship.Members)
        {
            if (!scene.IsEntityAlive(other.Entity) || !masses.TryReadFrom(other.Entity, out var mass) || !transforms.TryReadFrom(other.Entity, out var at))
                continue;
            Vector3 arm = (Vector3)(WorldTransform.Transform((Vector3D)mass.CenterOfMass, in at) - centre);
            Add(scene, other.Entity, shipLinear + shipAngular.Cross(arm), shipAngular);
        }
    }

    private static void Add(Scene scene, DEntity entity, Vector3 linear, Vector3 angular)
    {
        ref VelocityPair sum = ref _accumulated(scene, entity);
        if (Unsafe.IsNullRef(ref sum))
            return;
        sum.Linear += linear;
        sum.Angular += angular;
    }

    // ------------------------------------------------------------------ helpers

    private static bool Applies<T>(EntityData<T> data, DEntity entity, out Member member) where T : unmanaged
    {
        member = null!;
        var scene = _scene;
        return scene != null && ReferenceEquals(SceneOf(data), scene) && Assemblies.TryGet(entity, out member);
    }

    /// <summary>EntityData is a struct holding just its scene (checked in Declare). Entity ids repeat
    /// between the client and server worlds, so hooks must know which one they run for.</summary>
    private static Scene SceneOf<T>(EntityData<T> data) where T : unmanaged => Unsafe.As<EntityData<T>, Scene>(ref data);

    private static bool Applies(object jobAccessor, DEntity entity, out Scene scene, out Member member)
    {
        member = null!;
        scene = _scene!;
        return scene != null && ReferenceEquals(_boxedScene(jobAccessor), scene) && Assemblies.TryGet(entity, out member);
    }

    private static bool HasFields(Type? type, params string[] names)
    {
        var fields = type?.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return fields != null && fields.OrderBy(x => x.MetadataToken).Select(x => x.Name).SequenceEqual(names)
            && fields.All(x => x.FieldType == typeof(Vector3));
    }

    private static TDelegate Access<TDelegate>(Type data, string method) where TDelegate : Delegate
        => typeof(DataAccess<>).MakeGenericType(data)
            .GetMethod(method, BindingFlags.Static | BindingFlags.Public)!.CreateDelegate<TDelegate>();

    /// <summary>Access to the game's internal per-entity data, instantiated over the internal type.</summary>
    private static class DataAccess<T> where T : unmanaged
    {
        public static Scene BoxedScene(object accessor) => SceneOf((EntityData<T>)accessor);

        public static ref VelocityPair Pair(Scene scene, DEntity entity)
            => ref Unsafe.As<T, VelocityPair>(ref new EntityData<T>(scene).TryGetWritePtr(entity));

        public static ref VelocityPair PairRead(Scene scene, DEntity entity)
            => ref Unsafe.As<T, VelocityPair>(ref Unsafe.AsRef(in new EntityData<T>(scene).TryGetReadPtr(entity)));

        public static ref Vector3 Vector(Scene scene, DEntity entity)
            => ref Unsafe.As<T, Vector3>(ref new EntityData<T>(scene).TryGetWritePtr(entity));
    }
}
