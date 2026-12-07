using System.Collections.Generic;
using Games.Rebuilt.Components;
using Games.Rebuilt.Robots;
using MoSimCore.BaseClasses.GameManagement;
using MoSimCore.Enums;
using MoSimLib;
using RobotFramework.Components;
using RobotFramework.Controllers.PidSystems;
using RobotFramework.Enums;
using UnityEngine;

// FRC 16 Bomb Squad: pivoting over-the-bumper intake, roller-bed hopper, fixed shooter (no turret, no adjustable hood),
// no climber in the CAD. Same layout as the base game's Competitive Concept (1114-style): the drivetrain turns to aim.
//
// Rollers: InteractionRoller spins about its own +X (right-hand rule), so the sign of each rpm below decides which way
// fuel moves. The defaults were worked out from the CAD: intake and roller bed run negative to pull fuel in toward
// the shooter at the back. If a mechanism pushes fuel the wrong way in play mode, flip the sign of its rpm field.
//
// Shooting is pure roller physics: the flywheel spins at the rpm from the interpolation map, and once the robot is
// aimed and the flywheel is at speed the kickers feed fuel into it. Fuel is never moved or given a velocity by script.
public class BombSquad : RebuiltRobotBase
{
    [Header("Joints")]
    [SerializeField] private GenericJoint intakeJoint;          // "intake": GenericJoint (X axis), CAD pose = deployed
    [SerializeField] private GenericJoint hoodJoint;            // "Hood" (3 rods round the flywheel): pivots on the flywheel axle (X)

    [Header("Rollers")]
    [SerializeField] private RollerGroup intakeRollers;         // 2 intake rollers on the arm
    [SerializeField] private RollerGroup rollerBed;             // 4 roller-bed rollers (hopper floor)
    [SerializeField] private RollerGroup kicker;           // small roller at the front of the shooter throat
    [SerializeField] private RollerGroup flywheel;              // 4" shooter wheel

    [Header("PIDs")]
    [SerializeField] private PidConstants intakePid;
    [SerializeField] private PidConstants hoodPid;

    [Header("Interpolation")]
    [SerializeField] private RebuiltInterpolation flywheelInterpolation;   // distance (m) -> flywheel rpm
    // distance (m) -> hood angle (deg). 0 = CAD pose; the hood is driven flipped (see UpdateJoints), so positive swings
    // the rods up over the flywheel (flatter shot) and negative is steeper
    [SerializeField] private RebuiltInterpolation hoodInterpolation;

    [Header("Pass Interpolation")]
    // distance (m) to the closest pass target -> flywheel rpm / hood angle, used while passing. Leave both empty to
    // pass with the hub tables times passRpmMultiplier (the old behaviour)
    [SerializeField] private RebuiltInterpolation passFlywheelInterpolation;
    [SerializeField] private RebuiltInterpolation passHoodInterpolation;

    [Header("Hood")]
    [SerializeField] private float hoodMinAngle = 0f;           // hood travel (flipped sense): 0 = CAD pose, the steepest shot
    [SerializeField] private float hoodMaxAngle = 25f;          // flattest shot
    [SerializeField] private float manualHoodAngle = 10f;
  

    [Header("Shot Trims")]
    // Interpolation Adjustment trims (docs: Scripting > Snippets): applied on top of the map values while shooting
    // from the maps (not to the manual shot), so a whole map can be nudged without re-entering every point.
    [SerializeField, Min(0f)] private float flywheelScale = 1f;   // multiplies the map rpm
    [SerializeField] private float flywheelOffsetRpm = 0f;        // added after the scale
    [SerializeField] private float hoodOffsetDegrees = 0f;        // added to the map hood angle (still clamped to hoodMinAngle..hoodMaxAngle)

    [Header("Intake")]
    // angles are measured from the CAD (deployed) pose (0)
    [SerializeField] private float intakeDeployedAngle = 0f;
    [SerializeField] private float intakeStowedAngle = -106f;   // folded up and back inside the frame
    // the angle the arm is posed at in the prefab (the prefab holds it stowed, inside the frame). GenericJoint reads
    // the prefab pose as 0, so targets are sent relative to this; 0 = the prefab is in the CAD pose
    [SerializeField] private float intakePrefabAngle = 0f;
    [SerializeField] private bool agitateWhileShooting = true;
    [SerializeField] private float agitateDelay = 1.5f;         // s after shooting starts
    [SerializeField] private float agitateAngle = -65f;         // arm angle at the top of each swing
    [SerializeField] private float agitateHalfPeriod = 0.4f;    // s per swing direction
    // the raised arm is taller than the trench bar: no agitating within this many m of the trench
    [SerializeField] private float trenchClearDistance = 1f;
    [SerializeField] private float intakeMaxTorque = 400f;       // N*m cap so the intake stalls on trapped fuel instead of lifting the robot
    // N*m cap while folding in (stowing): enough to lift the 2 kg arm (~8 N*m of gravity), low enough that it stalls on
    // fuel in its way instead of crushing it, then finishes stowing once the fuel moves. 0 = no cap
    [SerializeField] private float intakeStowMaxTorque = 40f;

    [Header("Roller speeds (sign = direction)")]
    [SerializeField] private float intakeRpm = -3000f;          // the Fuel Deflector over the intake turns lifted fuel into the hopper
    [SerializeField] private float intakeHoldRpm = -600f;       // deployed but not intaking: keeps fuel from rolling out
    [SerializeField] private float rollerBedRpm = -2500f;       // toward the shooter
    [SerializeField] private float rollerBedReverseRpm = 50f;   // not shooting: gently nudges fuel away from the throat
    // Like 1678's hood rollers: while feeding, the kicker follows the flywheel, kicker rpm = sign * flywheel rpm /
    // reduction, kept between kickerMinRpm and kickerMaxRpm, so a faster (longer) shot also feeds faster.
    // Passing skips kickerMaxRpm (min still applies). 1.5 = 2000 rpm at a 3000 rpm shot; higher = slower kicker
    [SerializeField] private float kickerSign = -1f;
    [SerializeField, Min(0.01f)] private float kickerRpmReduction = 1.5f;
    [SerializeField, Min(0f)] private float kickerMinRpm = 1750f;   // magnitudes; kickerSign sets the direction
    [SerializeField, Min(0f)] private float kickerMaxRpm = 2500f;   // hub shots only, not passes
    [SerializeField] private float kickerIdleRpm = 500f;        // not shooting: kickers keep turning slowly
    [SerializeField] private float flywheelSign = -1f;          // flywheel rpm = sign * interpolated rpm
    [SerializeField] private float manualShooterRpm = 3000f;
    [SerializeField] private float passRpmMultiplier = 1.2f;

    [Header("Aiming")]
    [SerializeField] private float shooterYawOffset = 180f;     // 0 = shooter faces the robot's front, 180 = back
    [SerializeField] private float aimTolerance = 3f;           // degrees of drivetrain error allowed while feeding
    // fuel knocks the hood rods off their angle; hold the kicker until the hood is back within this many degrees
    [SerializeField] private float hoodFeedTolerance = 1.5f;

    [Header("Shoot On The Move")]
    // A ball leaves with the robot's velocity added, so 16 aims (and picks range from the maps) at a virtual target:
    // the real target minus the robot's velocity times the ball's time of flight. Time of flight = distance / speed.
    [SerializeField] private bool shootOnTheMove = true;
    [SerializeField] private float sotmBallSpeed = 6f;           // m/s, average horizontal ball speed (lower = more lead)
    [SerializeField, Range(0.01f, 1f)] private float sotmVelocitySmoothing = 0.2f;  // per physics step

    [Header("Debug")]
    [SerializeField] private bool debugShooting = true;         // logs state twice a second while intake / shoot is held

    private float _intakeTarget;
    private float _hoodTarget;
    private bool _intakeDeployed;
    private bool _wasShooting;
    private float _shootStart;
    private bool _agitating;
    private bool _passing;
    private bool _wasEnabled;
    private Vector3 _smoothedVelocity;
    private Vector3 _virtualTarget;

    private RebuiltAutoAimController _aim;
    private Rigidbody _body;
    private ConfigurableJoint _intakeCfg;
    private BoxCollider _intakeEntranceBlocker;
    private Collider[] _robotColliders;
    private float _nextDebug;

    private bool ShootHeld => OuttakeAction || ManualShoot || AutoPass;
    // Same mappings as 5454 Obsidian: Robot Special is the outtake (the intake rollers reverse, and when not shooting
    // the roller bed too, with the kicker stopped); Robot Special 2 brings the intake in, like Stow.
    private bool OuttakeHeld => RobotSpecial;

    protected override void Init()
    {
        intakeJoint.SetPid(intakePid);
        hoodJoint.SetPid(hoodPid);
        flywheelInterpolation.Initialize(this);
        hoodInterpolation.Initialize(this);
        foreach (var pass in new[] { passFlywheelInterpolation, passHoodInterpolation })
        {
            if (pass == null) continue;
            if (pass.interpolationMap == null) pass.interpolationMap = new DistanceValue[0];
            if (pass.transformOverride == null) pass.transformOverride = flywheelInterpolation.transformOverride;
            pass.Initialize(this);
        }

        _aim = GetComponent<RebuiltAutoAimController>();
        _body = GetComponent<Rigidbody>();
        _intakeCfg = intakeJoint ? intakeJoint.GetComponent<ConfigurableJoint>() : null;    
        _robotColliders = GetComponentsInChildren<Collider>(true);

        _intakeDeployed = false;
        _intakeTarget = intakeStowedAngle;
        IgnoreSelfCollisions();

        Scheduler.AddSubsystems(Intake, Hopper, HandleAutoAim, Shooter);
        Scheduler.AddProtectedSystem(UpdateJoints);
        Scheduler.AddLateRecursive(UpdatePids);
    }

    // The robot's own colliders collide with each other and a joint only ignores its two bodies, so the intake arm
    // and hood would hit the frame / shooter while moving. Fuel is unaffected (game-piece layers).
    private void IgnoreSelfCollisions()
    {
        Transform[] moving = { intakeJoint ? intakeJoint.transform : null, hoodJoint ? hoodJoint.transform : null };
        foreach (var a in _robotColliders)
        {
            Transform part = System.Array.Find(moving, m => m != null && a.transform.IsChildOf(m));
            if (part == null) continue;
            foreach (var b in _robotColliders)
                if (!b.transform.IsChildOf(part)) Physics.IgnoreCollision(a, b, true);
        }
    }

    private void UpdatePids()
    {
        intakeJoint.UpdatePid(intakePid);
        hoodJoint.UpdatePid(hoodPid);
    }

    private bool NearTrench() => UnderTrench(null, trenchClearDistance);

    private void Intake()
    {
        if (IntakeAction) _intakeDeployed = true;
        if (StowAction || RobotSpecial2) _intakeDeployed = false;

        bool shoot = ShootHeld;
        if (shoot && !_wasShooting) _shootStart = Time.time;
        _wasShooting = shoot;

        _agitating = agitateWhileShooting && shoot && !IntakeAction && _intakeDeployed &&
                     Time.time - _shootStart >= agitateDelay && !NearTrench();
        if (_agitating)
        {
            WobbleIntake();
        }
        else
        {
            _intakeTarget = _intakeDeployed ? intakeDeployedAngle : intakeStowedAngle;
        }

        // outtake wins over intake
        if (OuttakeHeld) intakeRollers.SetRpm(-intakeRpm);
        else if (IntakeAction || (_intakeDeployed && (_agitating || shoot))) intakeRollers.SetRpm(intakeRpm);
        // deployed, folding in or folded: keep turning in slowly so fuel at the mouth is swept in rather than pinched
        else intakeRollers.SetRpm(intakeHoldRpm);

        if (_intakeEntranceBlocker != null) _intakeEntranceBlocker.enabled = _agitating;
    }

    private void Hopper()
    {
        // the bed runs toward the shooter while intaking or shooting, otherwise backs fuel off the throat slightly.
        // Outtaking while not shooting runs it backward so fuel goes out the front; while shooting it keeps feeding.
        if (OuttakeHeld && !ShootHeld) rollerBed.SetRpm(-rollerBedRpm);
        else if (ShootHeld && Aligned()) rollerBed.SetRpm(rollerBedRpm);
        else if (IntakeAction) rollerBed.SetRpm(rollerBedRpm);
        else rollerBed.SetRpm(ShootHeld ? 0f : rollerBedReverseRpm);
    }

    private void HandleAutoAim()
    {
        if (BaseGameManager.Instance == null || BaseGameManager.Instance.RobotState != RobotState.Enabled) return;
        // keep the velocity estimate warm so it is settled the moment shooting starts
        Vector3 v = _body != null ? _body.velocity : Vector3.zero;
        v.y = 0f;
        _smoothedVelocity = Vector3.Lerp(_smoothedVelocity, v, sotmVelocitySmoothing);

        if (!ShootHeld) return;
        SetTargets();
        if (ManualShoot) return;   // manual shot: the driver aims

        Vector3 target = _aim.GetCurrentTarget();
        _virtualTarget = target;
        if (shootOnTheMove && sotmBallSpeed > 0.1f)
        {
            // iterate: time of flight depends on the distance to the virtual target
            for (int i = 0; i < 3; i++)
            {
                Vector3 d = _virtualTarget - transform.position;
                d.y = 0f;
                float tof = d.magnitude / sotmBallSpeed;
                _virtualTarget = target - _smoothedVelocity * tof;
            }
            // the maps read range to the virtual target, so the shot is lengthened / shortened for the motion too
            flywheelInterpolation.SetCustomTarget(_virtualTarget);
            hoodInterpolation.SetCustomTarget(_virtualTarget);
            if (passFlywheelInterpolation != null) passFlywheelInterpolation.SetCustomTarget(_virtualTarget);
            if (passHoodInterpolation != null) passHoodInterpolation.SetCustomTarget(_virtualTarget);
        }

        float theta = Mathf.Atan2(_virtualTarget.x - transform.position.x, _virtualTarget.z - transform.position.z) * Mathf.Rad2Deg;
        _aim.Aim(theta + shooterYawOffset, 0f);
    }

    private void SetTargets()
    {
        _passing = (OuttakeAction && !InAllianceZone()) || AutoPass;
        if (_passing)
        {
            _aim.SetPassMapClosest();
            flywheelInterpolation.SetPassMapClosest();
            hoodInterpolation.SetPassMapClosest();
            if (passFlywheelInterpolation != null) passFlywheelInterpolation.SetPassMapClosest();
            if (passHoodInterpolation != null) passHoodInterpolation.SetPassMapClosest();
        }
        else
        {
            _aim.SetDefaultMap(DefaultMap.Hub);
            flywheelInterpolation.SetDefaultMap(DefaultMap.Hub);
            hoodInterpolation.SetDefaultMap(DefaultMap.Hub);
        }
    }

    // The hood is driven with flipDirection(), which negates the target sent to the joint, but GetAngle() still reads
    // the raw joint angle. Negate it so the hood angle is compared in the same (flipped) sense as _hoodTarget.
    private float HoodAngle() => -(float)hoodJoint.GetAngle();

    private static bool HasTable(RebuiltInterpolation i) => i != null && i.interpolationMap != null && i.interpolationMap.Length > 0;

    private bool Aligned()
    {
        if (ManualShoot) return true;
        if (Mathf.Abs(_aim.GetRotationError()) > aimTolerance) return false;
        if (Mathf.Abs(Mathf.DeltaAngle(HoodAngle(), _hoodTarget)) > hoodFeedTolerance) return false;
        return flywheel.AtSpeed();
    }

    private void Shooter()
    {
        if (!ShootHeld)
        {
            flywheel.SetRpm(0f);
            kicker.SetRpm(OuttakeHeld ? 0f : kickerIdleRpm);
            _hoodTarget = 0f;   // CAD pose: lowest, fits under the trench
            DebugState();
            return;
        }

        // passing uses its own tables once they are filled in; until then the hub tables times passRpmMultiplier
        bool passTables = _passing && HasTable(passFlywheelInterpolation) && HasTable(passHoodInterpolation);
        var fwTable = passTables ? passFlywheelInterpolation : flywheelInterpolation;
        var hoodTable = passTables ? passHoodInterpolation : hoodInterpolation;
        float rpm = ManualShoot
            ? manualShooterRpm
            : Mathf.Max(0f, (float)fwTable.Interpolate() * flywheelScale + flywheelOffsetRpm);
        if (_passing && !passTables && !ManualShoot) rpm *= passRpmMultiplier;
        flywheel.SetRpm(flywheelSign * rpm);

        float hood = ManualShoot ? manualHoodAngle : (float)hoodTable.Interpolate() + hoodOffsetDegrees;
        _hoodTarget = NearTrench() ? hoodMinAngle : Mathf.Clamp(hood, hoodMinAngle, hoodMaxAngle);

        bool feed = Aligned();
        kicker.SetRpm(feed ? GetKickerRpm(rpm) : 0f);
        DebugState();
    }

    // same shape as 1678's GetHoodRpm: the kicker scales with the (unsigned) flywheel rpm, at least kickerMinRpm;
    // hub shots are also capped at kickerMaxRpm, passes are not
    private float GetKickerRpm(float shooterRpm)
    {
        float k = Mathf.Max(kickerMinRpm, shooterRpm / kickerRpmReduction);
        if (!_passing) k = Mathf.Min(k, Mathf.Max(kickerMinRpm, kickerMaxRpm));
        return kickerSign * k;
    }

    private void UpdateJoints()
    {
        bool enabled = BaseGameManager.Instance != null && BaseGameManager.Instance.RobotState == RobotState.Enabled;
        if (!enabled)
        {
            if (_wasEnabled && _body != null)
            {
                _body.angularVelocity = Vector3.zero;
            }
            else if (_body != null && _body.angularVelocity.sqrMagnitude > 1e-4f)
            {
                _body.angularVelocity *= Mathf.Exp(-10f * Time.fixedDeltaTime);
            }
        }
        _wasEnabled = enabled;

        // the prefab pose reads as 0 and sits at intakePrefabAngle (stowed), so the target is relative to it
        intakeJoint.SetTargetAngle(_intakeTarget - intakePrefabAngle).withAxis(JointAxis.X).useCustomStartingOffset(0f);
        if (_intakeCfg != null && enabled)
        {
            var drive = _intakeCfg.angularXDrive;
            float cap = Mathf.Infinity;
            if (_agitating && intakeMaxTorque > 0f) cap = intakeMaxTorque;
            else if (!_intakeDeployed && intakeStowMaxTorque > 0f) cap = intakeStowMaxTorque;
            drive.maximumForce = cap;
            _intakeCfg.angularXDrive = drive;
        }
        hoodJoint.SetTargetAngle(_hoodTarget).withAxis(JointAxis.X).useCustomStartingOffset(0f).flipDirection();
    }

    private void WobbleIntake()
    {
        float elapsed = Mathf.Max(0f, Time.time - (_shootStart + agitateDelay));
        float phase = elapsed / Mathf.Max(0.05f, agitateHalfPeriod);
        float t = 0.5f - 0.5f * Mathf.Cos(phase * Mathf.PI);
        _intakeTarget = Mathf.Lerp(intakeDeployedAngle, agitateAngle, t);
    }

    private void DebugState()
    {
        if (!debugShooting || !(ShootHeld || IntakeAction) || Time.time < _nextDebug) return;
        _nextDebug = Time.time + 0.5f;
        Debug.Log($"[BombSquad] intake={(bool)IntakeAction} deployed={_intakeDeployed} " +
                  $"arm={Mathf.DeltaAngle(0f, (float)intakeJoint.GetAngle() + intakePrefabAngle):F0}/{_intakeTarget:F0} agitating={_agitating} | " +
                  $"outtake={(bool)OuttakeAction} manual={(bool)ManualShoot} pass={(bool)AutoPass} passing={_passing} " +
                  $"aimErr={_aim.GetRotationError():F1} aligned={Aligned()} " +
                  $"hood={Mathf.DeltaAngle(0f, HoodAngle()):F1}/{_hoodTarget:F1} nearTrench={NearTrench()} " +
                  $"speed={_smoothedVelocity.magnitude:F1}m/s lead={(_virtualTarget - _aim.GetCurrentTarget()).magnitude:F2}m");
    }
}
