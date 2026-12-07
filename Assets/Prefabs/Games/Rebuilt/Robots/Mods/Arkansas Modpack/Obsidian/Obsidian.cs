using System.Collections.Generic;
using Games.Rebuilt.Components;
using Games.Rebuilt.Robots;
using MoSimCore.BaseClasses.GameManagement;
using MoSimCore.Enums;
using MoSimLib;
using RobotFramework.Components;
using RobotFramework.Controllers.Drivetrain;
using RobotFramework.Controllers.PidSystems;
using RobotFramework.Enums;
using RobotFramework.Interfaces;
using UnityEngine;

// FRC 5454 Obsidian: turret shooter with an adjustable hood, pivoting over-the-bumper intake (3937-style deploy,
// entrance blocker, and shooting agitation), spindexer (stages one fuel at the kicker when not feeding), kicker, and
// elevator climber. DriveController is configured on the prefab root and scaled here while shooting/passing.
public class Obsidian : RebuiltTurretRobot
{
    [Header("Joints")]
    [SerializeField] private GenericTurret turret;
    [SerializeField] private GenericJoint hoodJoint;
    [SerializeField] private GenericJoint intakeJoint;
    [SerializeField] private GenericJoint climberJoint;
    [Tooltip("The sprung intake ramp: a Rigidbody + HingeJoint (spring) on the intake arm in the prefab, moved only by " +
             "physics. Referenced here so it can collide with the chassis (the bumper folds it as the intake stows) " +
             "while ignoring the intake arm it hangs from.")]
    [SerializeField] private Transform intakeRampPivot;
    [Tooltip("Chassis colliders (each entry and its children) the sprung ramp passes through, e.g. the smooth hopper " +
             "wall its side arms slide beside as the intake retracts. Everything else on the chassis, the bumpers " +
             "included, stays solid to the ramp.")]
    [SerializeField] private Transform[] rampIgnoreParts;

    [Header("Rollers")]
    [SerializeField] private RollerGroup intakeRollers;
    [SerializeField] private RollerGroup spindexerRollers;
    [SerializeField] private RollerGroup kickerRollers;
    [SerializeField] private RollerGroup shooterWheels;

    [Header("PIDs")]
    [SerializeField] private PidConstants turretPid;
    [SerializeField] private PidConstants hoodPid;
    [SerializeField] private PidConstants intakePid;
    [SerializeField] private PidConstants climberPid;

    [Header("Interpolation")]
    [SerializeField] private RebuiltInterpolation flywheelInterpolation;
    [SerializeField] private RebuiltInterpolation hoodInterpolation;

    [Header("Pass Interpolation")]
    [Tooltip("Flywheel rpm vs distance to the closest pass target, used while passing (outside the alliance zone, " +
             "where the turret aims at the pass target). Leave empty to pass with the hub tables.")]
    [SerializeField] private RebuiltInterpolation passFlywheelInterpolation;
    [Tooltip("Hood angle vs distance to the closest pass target, used while passing. Leave empty to pass with the hub tables.")]
    [SerializeField] private RebuiltInterpolation passHoodInterpolation;

    [Header("Intake Values")]
    [SerializeField] private float intakeDeployedDistance = 0f;
    [SerializeField] private float intakeStowedDistance = -9.5f;
    [Tooltip("Where the prefab holds the intake slide, in the same inches as intakeDeployedDistance / intakeStowedDistance " +
             "(the prefab holds it stowed). The GenericJoint reads the prefab pose as 0, so targets are sent relative to this.")]
    [SerializeField] private float intakePrefabDistance = 0f;
    [SerializeField] private float intakeMaxForce = 150f;
     
    [Header("Hopper Agitation")]
    [Tooltip("While shooting, the intake strokes in and out, each in-stroke going deeper than the last, until it " +
             "reaches the stowed position and holds there.")]
    [SerializeField] private bool agitateWhileShooting = true;
    [SerializeField] private float agitateDelay = 1.5f;
    [Tooltip("Inches each in-stroke goes deeper than the previous one (same sign as intakeStowedDistance).")]
    [SerializeField] private float agitateStepDistance = -1.5f;
    [Tooltip("Inches each out-stroke backs off from the in-stroke before it.")]
    [SerializeField] private float agitateBackoffDistance = 1.5f;
    [SerializeField] private float agitateHalfPeriod = 0.4f;
    [Tooltip("Agitation starts from wherever the arm is; if it's within this many inches of stowed, it doesn't agitate.")]
    [SerializeField] private float agitateStowedTolerance = 1f;
    [Tooltip("Divides the top intake roller's rpm while shooting without agitating (see spinTopRollerWhileShooting). " +
             "During agitation every intake roller runs at full rpm.")]
    [SerializeField] private float agitateRollerDivider = 4f;
    [Tooltip("While shooting without intaking, the intake's top roller keeps turning inward at its rpm / agitateRollerDivider (the " +
             "other intake rollers stop), so fuel left at the intake mouth under it is pulled into the hopper instead " +
             "of sitting there.")]
    [SerializeField] private bool spinTopRollerWhileShooting = true;

    [Header("Spindexer Values")]
    [SerializeField] private float spindexerReverseRpm = -1000f;
    [Tooltip("Front cross roller that pulls balls from the intake into the hopper. While the spindexer reverse-holds, " +
             "this roller keeps pulling inward at hopperInfeedHoldRpm, so held balls aren't pushed out of the open front " +
             "when the intake is deployed. Leave empty to reverse it with the rest of the spindexer.")]
    [SerializeField] private InteractionRoller hopperInfeedRoller;
    [SerializeField] private float hopperInfeedHoldRpm = 3500f;

    [Header("Fuel Staging")]
    [Tooltip("While not feeding the shooter (idle, intaking, spinning up), run the spindexer until a fuel is in front of " +
             "the kicker (a beam break at stageSensorLocal, robot-local), then stop it until that fuel leaves. The kicker " +
             "stays stopped and the hopper infeed roller keeps pulling in. Off: the spindexer reverse-holds at " +
             "spindexerReverseRpm instead.")]
    [SerializeField] private bool stageFuel = true;
    [SerializeField] private Vector3 stageSensorLocal = new Vector3(-0.021f, 0.188f, -0.092f);
    [SerializeField] private float stageSensorRadius = 0.03f;

    [Header("Shooter Values")]
    [SerializeField] private float hoodMaxAngle = 35f;
    [SerializeField] private float hoodStowAngle = 0f;
    [SerializeField] private float manualHoodAngle = 15f;
    [SerializeField] private float manualShooterRpm = 3000f;
    [SerializeField] private float turretTolerance = 5f;
    [Tooltip("Once feeding has started, keep feeding until the turret error exceeds turretTolerance times this, so " +
             "small aim wobble while driving doesn't stop the kicker and reverse the spindexer.")]
    [SerializeField] private float feedHoldToleranceMultiplier = 1.5f;
    [SerializeField] private float trenchClearDistance = 0.25f;

    // The hood ball path (the arc the ball rides around the flywheel, the heading rails that centre it and the cope
    // hood past the end of the hood) is built from colliders under Turret Pivot/Hood Offset/Hood/Hood Arc in the
    // prefab. The CAD hood colliders and the side-plate clusters that reach into the ball path are switched off there.

    [Header("Anti-Jam")]
    [Tooltip("Beam break in the kicker: if a fuel stays at jamSensorLocal (robot-local, the middle of the kicker channel) " +
             "for jamDetectSeconds while feeding, the kicker runs backwards for jamReverseSeconds (the spindexer holds in " +
             "reverse), which drops the ball in the channel and rolls a ball wedged above the right-top kicker roller back " +
             "into the shooter wheel. Then feeding resumes.")]
    [SerializeField] private bool antiJam = true;
    [SerializeField] private Vector3 jamSensorLocal = new Vector3(-0.142f, 0.272f, -0.077f);
    [SerializeField] private float jamSensorRadius = 0.02f;
    [SerializeField] private float jamDetectSeconds = 0.35f;
    [SerializeField] private float jamReverseSeconds = 0.25f;
    [Tooltip("Starved feed: while feeding, if no fuel reaches the kicker (neither the stage nor the jam beam break sees " +
             "one) for starveDetectSeconds and at least starveMinFuel fuel are still in the robot, the kicker backs off " +
             "for starveReverseSeconds, but only when a fuel sits stalled at the entrance (within starveWedgeRadius of a " +
             "beam break, slower than starveWedgeSpeed): that is a wedge the back-off can free. With the entrance empty, " +
             "or a fuel still rolling in, it is a gap in the supply and the kicker keeps running.")]
    [SerializeField] private bool antiStarve = true;
    [SerializeField] private float starveDetectSeconds = 0.6f;
    [SerializeField] private float starveReverseSeconds = 0.4f;
    [SerializeField] private int starveMinFuel = 3;
    [SerializeField] private float starveWedgeRadius = 0.12f;
    [SerializeField] private float starveWedgeSpeed = 0.15f;
    [Tooltip("Consecutive feed gaps (with no fuel wedged at the entrance) before briefly reversing the spindexer " +
             "to break up a bridge further back in the hopper/turn. 0 disables.")]
    [SerializeField] private int starveBridgeGaps = 2;
    [SerializeField] private float starveBridgeReverseSeconds = 0.35f;

      [Header("Debug")]
    [Tooltip("Fuel logger ([Obsidian fuel] in the Console): fuel count in the robot, feeder/intake state, intake arm " +
             "stalls, and every fuel that has sat still inside the robot for over a second, with what it is touching. " +
             "Logs when the state changes, and every second while something is stuck. Also logs kicker unjams.")]
    [SerializeField] private bool debugJams;

    [Header("Climber Values")]
    [SerializeField] private JointAxis climberAxis = JointAxis.Y;
    [SerializeField] private float climberExtendedDistance = 9.5f;
    [SerializeField] private float climberRetractedDistance = 0f;

    [Header("Drive & Shoot On The Move")]
    [SerializeField] private bool improvedSotm = true;
    [SerializeField, Range(0f, 1f)] private float shootingTurnMultiplier = 0.35f;
    [SerializeField, Range(0f, 1f)] private float passingDriveMultiplier = 0.56f;
    [SerializeField, Range(0f, 1f)] private float passingTurnMultiplier = 0.56f;
    [SerializeField] private Vector2[] tofByDistance =
    {
        new Vector2(2.0f, 0.70f), new Vector2(2.5f, 0.80f), new Vector2(3.0f, 0.88f), new Vector2(3.5f, 0.97f),
        new Vector2(4.0f, 1.02f), new Vector2(4.5f, 1.06f), new Vector2(6.0f, 1.20f), new Vector2(8.0f, 1.40f)
    };

    private Vector3 _sotmVelocity;
    private Transform _mapReference;

    private float _intakeTarget;
    private bool _intakeDeployed;
    private ConfigurableJoint _intakeConfigurableJoint;
    private float _hoodTarget;
    private bool _deployClimb;
    private float _climberTarget;

    private bool _wasShooting;
    private float _shootStart;
    private bool _agitating;
    private bool _agitateUp;
    private float _agitateSwitch;
    private int _agitateStroke;
    private bool _agitateChecked;
    private float _agitateDeepest;


    private readonly Dictionary<Rigidbody, float> _exitHold = new Dictionary<Rigidbody, float>();
    private readonly List<Rigidbody> _exitExpired = new List<Rigidbody>();
    private readonly List<Rigidbody> _fuelBodies = new List<Rigidbody>();
    private float _nextFuelScan;
    private readonly Dictionary<Rigidbody, (float since, Vector3 pos)> _stillSince = new Dictionary<Rigidbody, (float since, Vector3 pos)>();
    private float _nextJamReport;
    private bool _feedLatched;
    private bool _feeding;
    private float _jamSensorSince = -1f;
    private float _unjamUntil;
    private int _unjamCount;
    private int _gamePieceMask;
    private readonly Collider[] _jamSensorHits = new Collider[4];
    private bool _fuelStaged;
    private bool _passing;
    private readonly Queue<float> _shotTimes = new Queue<float>();
    private readonly Collider[] _jamHits = new Collider[16];
    private readonly HashSet<Rigidbody> _shotMeasured = new HashSet<Rigidbody>();
    private readonly List<float> _shotSpeeds = new List<float>();
    private readonly List<float> _shotElevations = new List<float>();
    private readonly List<float> _shotTurretErr = new List<float>();

    private static string Range(List<float> v, string fmt)
    {
        float min = float.MaxValue, max = float.MinValue, sum = 0f;
        foreach (float x in v) { min = Mathf.Min(min, x); max = Mathf.Max(max, x); sum += x; }
        return $"{min.ToString(fmt)}..{max.ToString(fmt)} (avg {(sum / v.Count).ToString(fmt)})";
    }

    private bool ShootHeld => OuttakeAction || ManualShoot || AutoPass;
    // Robot Special is the outtake: the intake rollers reverse, and when not shooting the spindexer too (see Outtake()).
    // Stow only retracts the intake; it doesn't run any rollers.
    private bool OuttakeHeld => RobotSpecial;
    private bool NearTrench() => turret != null && UnderTrench(turret.transform, trenchClearDistance);

    protected override void Init()
    {
        base.Init();

        if (turret != null) turret.SetPid(turretPid);
        if (hoodJoint != null) hoodJoint.SetPid(hoodPid);
        if (intakeJoint != null)
        {
            intakeJoint.SetPid(intakePid);
            _intakeConfigurableJoint = intakeJoint.GetComponent<ConfigurableJoint>();
        }
        if (climberJoint != null) climberJoint.SetPid(climberPid);

        if (flywheelInterpolation != null)
        {
            flywheelInterpolation.Initialize(this);
            _mapReference = flywheelInterpolation.transformOverride;
        }
        if (hoodInterpolation != null) hoodInterpolation.Initialize(this);
        foreach (var pass in new[] { passFlywheelInterpolation, passHoodInterpolation })
        {
            if (pass == null) continue;
            if (pass.interpolationMap == null) pass.interpolationMap = new DistanceValue[0];
            // measure from the same point as the hub tables unless the pass table names its own
            if (pass.transformOverride == null && flywheelInterpolation != null) pass.transformOverride = flywheelInterpolation.transformOverride;
            pass.Initialize(this);
        }

        _intakeDeployed = false;
        _intakeTarget = intakeStowedDistance;
        _hoodTarget = hoodStowAngle;
        _deployClimb = false;
        _climberTarget = climberRetractedDistance;

        Scheduler.AddSubsystems(IntakeArm, Climber);
        Scheduler.AddProtectedSystem(UpdateJoints, UpdateDriveSpeed);
        Scheduler.AddLateRecursive(UpdatePids);
    }

    protected override void LateInit()
    {
        base.LateInit();
        ZeroRampHinge();
        IgnoreSelfCollisions();
        ConfigureIntakeLimits();
        if (hoodJoint != null)
        {
            // Frictionless hood, except where the prefab gives a collider its own material (the hood arc, rails and
            // cope hood each carry theirs).
            var mat = new PhysicMaterial("Obsidian Hood")
            {
                dynamicFriction = 0f, staticFriction = 0f, bounciness = 0f,
                frictionCombine = PhysicMaterialCombine.Minimum, bounceCombine = PhysicMaterialCombine.Minimum
            };
            foreach (var c in hoodJoint.GetComponentsInChildren<Collider>(true))
                if (c.sharedMaterial == null) c.sharedMaterial = mat;
        }
    }

    protected override void FixedUpdate()
    {
        base.FixedUpdate();
        if (debugJams) LogFuel();
    }

    
    private void ConfigureIntakeLimits()
    {
        if (_intakeConfigurableJoint == null) return;
        var j = _intakeConfigurableJoint;
        // The slide is the joint's Z axis (axis x secondaryAxis, tilted 8 deg up toward the back). Distances are inches
        // of the arm's localPosition.z (what GenericJoint reads), measured from the prefab pose at intakePrefabDistance.
        Vector3 slide = Vector3.Cross(j.axis, j.secondaryAxis).normalized;
        float zPerSlide = (j.transform.localRotation * slide).z;
        if (Mathf.Abs(zPerSlide) < 0.1f) zPerSlide = 1f;
        float midMeters = (0.5f * (intakeDeployedDistance + intakeStowedDistance) - intakePrefabDistance) * 0.0254f / zPerSlide;
        float halfSpan = 0.5f * Mathf.Abs(intakeDeployedDistance - intakeStowedDistance) * 0.0254f / Mathf.Abs(zPerSlide);
        Vector3 midWorld = j.transform.TransformPoint(j.anchor + slide * midMeters);
        _intakeConfigurableJoint.autoConfigureConnectedAnchor = false;
        _intakeConfigurableJoint.connectedAnchor = _intakeConfigurableJoint.connectedBody != null
            ? _intakeConfigurableJoint.connectedBody.transform.InverseTransformPoint(midWorld)
            : midWorld;
        _intakeConfigurableJoint.linearLimit = new SoftJointLimit { limit = halfSpan };
        _intakeConfigurableJoint.zMotion = ConfigurableJointMotion.Limited;
    }

    // The ramp hinge's spring target and limits are relative to the prefab pose (ramp folded, intake stowed). A freshly
    // spawned hinge read about 14 deg past that pose, beyond its own fold limit, which pinned the ramp against the chassis
    // and stalled the intake. Re-attaching it makes the pose it spawned in read 0.
    private void ZeroRampHinge()
    {
        if (intakeRampPivot == null || !intakeRampPivot.TryGetComponent(out HingeJoint hinge) || hinge.connectedBody == null) return;
        var body = hinge.connectedBody;
        hinge.connectedBody = null;
        hinge.connectedBody = body;
    }

    private void IgnoreSelfCollisions()
    {
        var all = GetComponentsInChildren<Collider>(true);
        Transform[] moving =
        {
            turret ? turret.transform : null,
            hoodJoint ? hoodJoint.transform : null,
            intakeJoint ? intakeJoint.transform : null,
            climberJoint ? climberJoint.transform : null
        };
        Transform ramp = intakeRampPivot;
        Transform intake = intakeJoint ? intakeJoint.transform : null;
        foreach (var a in all)
        {
            bool onRamp = ramp != null && a.transform.IsChildOf(ramp);
            Transform part = onRamp ? ramp : System.Array.Find(moving, m => m != null && a.transform.IsChildOf(m));
            if (part == null) continue;
            foreach (var b in all)
            {
                if (a == b || b.transform.IsChildOf(part)) continue;
                if (onRamp)
                {
                    // The sprung ramp ignores the intake arm it hangs from and any rampIgnoreParts; it still rests on
                    // and gets folded by the chassis (bumper) as the intake stows.
                    bool passThrough = intake != null && b.transform.IsChildOf(intake);
                // roller cores too: with the intake stowed 12" the folded ramp arms sit on Spindexer Roller (8)'s core,
                // which wedged the ramp and stopped the intake deploying
                if (!passThrough && b.GetComponentInParent<InteractionRoller>() != null) passThrough = true;
                // fuel-only guide plates (ObsidianSetup's "Fuel Deflector (...)") sit right where the folding ramp
                // passes as the intake strokes in; solid to the ramp they caught it and stalled the agitation
                if (!passThrough && b.name.StartsWith("Fuel Deflector")) passThrough = true;
                    if (!passThrough && rampIgnoreParts != null)
                        foreach (var ign in rampIgnoreParts)
                            if (ign != null && b.transform.IsChildOf(ign)) { passThrough = true; break; }
                    if (passThrough) Physics.IgnoreCollision(a, b, true);
                    continue;
                }
                // chassis colliders stay solid to the ramp (see above); everything else on a moving part ignores them
                if (ramp != null && b.transform.IsChildOf(ramp) && part == intake) continue;
                Physics.IgnoreCollision(a, b, true);
            }
        }
    }

    private void UpdatePids()
    {
        if (turret != null) turret.UpdatePid(turretPid);
        if (hoodJoint != null) hoodJoint.UpdatePid(hoodPid);
        if (intakeJoint != null) intakeJoint.UpdatePid(intakePid);
        if (climberJoint != null) climberJoint.UpdatePid(climberPid);
    }

    private void UpdateDriveSpeed()
    {
        bool shoot = ShootHeld;
        bool isShooting = shoot && InAllianceZone() && !AutoPass;
        bool isPassing = shoot && (!InAllianceZone() || AutoPass);

        float driveMp = 1f;
        float turnMp = 1f;

        if (isShooting)
        {
            driveMp = swmSettings.shootingDriveMultiplier;
            turnMp = shootingTurnMultiplier;
        }
        else if (isPassing)
        {
            driveMp = passingDriveMultiplier;
            turnMp = passingTurnMultiplier;
        }

        DriveController.SetDriveMp(driveMp);
        DriveController.SetTurnMp(turnMp);
    }

    private void IntakeArm()
    {
        if (IntakeAction) _intakeDeployed = true;
        if (StowAction || RobotSpecial2) _intakeDeployed = false;
               bool shoot = ShootHeld;
        if (shoot && !_wasShooting) _shootStart = Time.time;
        _wasShooting = shoot;

        float lo = Mathf.Min(intakeDeployedDistance, intakeStowedDistance);
        float hi = Mathf.Max(intakeDeployedDistance, intakeStowedDistance);

        // Agitation doesn't care whether Intake was pressed: once the delay passes it checks where the arm
        // physically is. Stowed -> do nothing for this shot. Anywhere else -> stroke deeper from that spot.
        // no agitating while outtaking: the reversed intake rollers push fuel out the front, so stroking the arm to
        // pull fuel into the hopper would fight them
        bool wantAgitate = agitateWhileShooting && shoot && !IntakeAction && !OuttakeHeld &&
                           Time.time - _shootStart >= agitateDelay && !NearTrench();
        if (!wantAgitate)
        {
            _agitateChecked = false;
            _agitating = false;
        }
        else if (!_agitateChecked)
        {
            _agitateChecked = true;
            float pos = Mathf.Clamp(IntakePosition(), lo, hi);
            _agitating = Mathf.Abs(pos - intakeStowedDistance) > agitateStowedTolerance;
            // the arm is out, so treat it as deployed: after the shot it goes back out instead of stowing
            if (_agitating) _intakeDeployed = true;
            _agitateDeepest = pos;
            _agitateUp = false;
            _agitateStroke = 0;
            _agitateSwitch = 0f;
        }

        if (_agitating)
        {
            if (Time.time >= _agitateSwitch)
            {
                _agitateUp = !_agitateUp;
                if (_agitateUp) _agitateStroke++;
                _agitateSwitch = Time.time + agitateHalfPeriod;
            }

            // Each in-stroke aims one step past the deepest point the arm has actually reached, not past a target
            // that keeps advancing on its own. With a full hopper the arm can't move, and a target that ran ahead
            // (up to fully stowed while the arm sat at deployed) drove it into the pile at full force, packing the
            // fuel into the spindexer until the feed jammed. Now the arm only ever presses one step's worth and
            // works in as fuel feeds out; with room to move it strokes exactly as before.
            float pos = Mathf.Clamp(IntakePosition(), lo, hi);
            float inward = Mathf.Sign(intakeStowedDistance - intakeDeployedDistance);
            if ((pos - _agitateDeepest) * inward > 0f) _agitateDeepest = pos;
            float inStroke = Mathf.Clamp(_agitateDeepest + inward * Mathf.Abs(agitateStepDistance), lo, hi);
            float outStroke = Mathf.Clamp(_agitateDeepest - inward * Mathf.Abs(agitateBackoffDistance), lo, hi);
            _intakeTarget = _agitateUp ? inStroke : outStroke;
        }
        else
        {
            _agitateUp = false;
            _agitateStroke = 0;
            _intakeTarget = _intakeDeployed ? intakeDeployedDistance : intakeStowedDistance;
        }
    }

    /// <summary>The arm's actual slide position, in the same inches as intakeDeployedDistance / intakeStowedDistance
    /// (GenericJoint measures localPosition.z from the prefab pose, which sits at intakePrefabDistance).</summary>
    private float IntakePosition()
    {
        if (intakeJoint == null) return _intakeTarget;
        return (intakeJoint.transform.localPosition.z - intakeJoint._startingPosition.z) * 39.37008f + intakePrefabDistance;
    }

    private void Climber()
    {
        if (ClimbAction.WasTriggered() && BaseGameManager.Instance.RobotState != RobotState.Disabled)
        {
            _deployClimb = !_deployClimb;
        }

        _climberTarget = _deployClimb ? climberExtendedDistance : climberRetractedDistance;
    }

    private void UpdateJoints()
    {
        if (turret != null) turret.Align();
        if (hoodJoint != null) hoodJoint.SetTargetAngle(_hoodTarget).withAxis(JointAxis.X).useAutomaticStartingOffset();
        // the prefab pose reads as 0 and sits at intakePrefabDistance (stowed), so the target is relative to it
        if (intakeJoint != null) intakeJoint.SetLinearTarget(_intakeTarget - intakePrefabDistance).withAxis(JointAxis.Z).useAutomaticStartingOffset();
        if (_intakeConfigurableJoint != null && intakeMaxForce > 0f &&
            BaseGameManager.Instance != null && BaseGameManager.Instance.RobotState == RobotState.Enabled)
        {
            var drive = _intakeConfigurableJoint.zDrive;
            if (!Mathf.Approximately(drive.maximumForce, intakeMaxForce))
            {
                drive.maximumForce = intakeMaxForce;
                _intakeConfigurableJoint.zDrive = drive;
            }
        }
        if (climberJoint != null) climberJoint.SetLinearTarget(_climberTarget).withAxis(climberAxis).useAutomaticStartingOffset();
    }

    protected override void HandleSwm()
    {
        if (rb == null || swmRef == null || swmRef.parent == null) return;
        if (!improvedSotm || turret == null)
        {
            if (flywheelInterpolation != null) flywheelInterpolation.transformOverride = _mapReference;
            if (hoodInterpolation != null) hoodInterpolation.transformOverride = _mapReference;
            base.HandleSwm();
            return;
        }

        if (flywheelInterpolation != null) flywheelInterpolation.transformOverride = swmRef;
        if (hoodInterpolation != null) hoodInterpolation.transformOverride = swmRef;

        Vector3 anchor = swmRef.parent.position;
        Vector3 v = rb.GetPointVelocity(anchor);
        v.y = 0f;
        _sotmVelocity = Vector3.Lerp(_sotmVelocity, v, swmSettings.velocityDampeningValue);

        Vector3 target = (Vector3)turret.GetCurrentTarget();
        if (target == Vector3.zero) { swmRef.position = anchor; return; }

        Vector3 offset = Vector3.zero;
        for (int i = 0; i < 4; i++)
        {
            Vector3 toTarget = target - (anchor + offset);
            toTarget.y = 0f;
            offset = _sotmVelocity * TimeOfFlight(toTarget.magnitude);
        }
        swmRef.position = anchor + offset;
    }

    private float TimeOfFlight(float horizontalDistance)
    {
        if (tofByDistance == null || tofByDistance.Length == 0) return swmSettings.timeOfFlight;
        if (horizontalDistance <= tofByDistance[0].x) return tofByDistance[0].y;
        for (int i = 1; i < tofByDistance.Length; i++)
        {
            if (horizontalDistance <= tofByDistance[i].x)
            {
                Vector2 a = tofByDistance[i - 1], b = tofByDistance[i];
                return Mathf.Lerp(a.y, b.y, (horizontalDistance - a.x) / Mathf.Max(1e-4f, b.x - a.x));
            }
        }
        return tofByDistance[tofByDistance.Length - 1].y;
    }

    protected override void AllianceZone()
    {
        _passing = false;
        if (turret != null) turret.SetDefaultMap(GenericTurret.DefaultMap.Hub);
        if (flywheelInterpolation != null) flywheelInterpolation.SetDefaultMap(DefaultMap.Hub);
        if (hoodInterpolation != null) hoodInterpolation.SetDefaultMap(DefaultMap.Hub);
    }

    protected override void NeutralZone()
    {
        _passing = true;
        if (passFlywheelInterpolation != null) passFlywheelInterpolation.SetPassMapClosest();
        if (passHoodInterpolation != null) passHoodInterpolation.SetPassMapClosest();
        if (turret != null) turret.SetPassMapClosest();
        if (flywheelInterpolation != null) flywheelInterpolation.SetPassMapClosest();
        if (hoodInterpolation != null) hoodInterpolation.SetPassMapClosest();
    }

    protected override void ShooterHandler()
    {
        _feeding = false;
        if (ShootHeld)
        {
            // the unjam pulse goes first: roller overrides are first come, first served each step
            bool unjamming = antiJam && Time.time < _unjamUntil;
            if (unjamming) Unjam();
            if (IntakeAction) IntakingAndShooting();
            else Shooting();
            _feeding = !unjamming && Aligned();
            if (_feeding) Feed();
            WatchForJam();
            return;
        }
        _jamSensorSince = -1f;
        if (IntakeAction) Intaking();
        else Idling();
    }

    protected override void Intaking()
    {
        // outtake wins over intake
        if (OuttakeHeld) Outtake();
        else HoldFeeders();
        if (shooterWheels != null) shooterWheels.SetRpm(0f);
        _hoodTarget = hoodStowAngle;
    }

    protected override void IntakingAndShooting()
    {
        // outtake wins over intake: reverse the intake rollers while the spindexer keeps feeding the shooter
        if (OuttakeHeld && intakeRollers != null) intakeRollers.FlipRpm();
        SpinUpAndHold();
    }

    protected override void Shooting()
    {
        if (intakeRollers != null)
        {
            if (OuttakeHeld) intakeRollers.FlipRpm();
            // agitating: no override, so every intake roller turns inward at its full Inspector rpm and pulls the
            // fuel on the arm floor into the hopper as the arm strokes
            else if (_agitating) { }
            else if (spinTopRollerWhileShooting) StopIntakeRollersButTop();
            else intakeRollers.Stop();
        }
        SpinUpAndHold();
    }

    protected override void Feed()
    {
        // Aligned(): spindexerRollers and kickerRollers run at their Inspector-configured RPMs.
    }

    protected override void Idling()
    {
        if (OuttakeHeld) Outtake();
        else
        {
            if (intakeRollers != null) intakeRollers.Stop();
            HoldFeeders();
        }
        if (shooterWheels != null) shooterWheels.SetRpm(0f);
        _hoodTarget = hoodStowAngle;
    }

    /// <summary>Outtake while not shooting: the intake rollers and the whole spindexer (the hopper infeed roller
    /// included) run backward at their Inspector rpm, so fuel goes out the front. The kicker stays stopped. While
    /// shooting, only the intake rollers reverse (Shooting()) and the spindexer keeps feeding the shooter.</summary>
    private void Outtake()
    {
        _fuelStaged = false;
        if (kickerRollers != null) kickerRollers.Stop();
        if (intakeRollers != null) intakeRollers.FlipRpm();
        if (hopperInfeedRoller != null) hopperInfeedRoller.FlipRpm();
        if (spindexerRollers != null) spindexerRollers.FlipRpm();
    }

    protected override bool Aligned()
    {
        if (!ShootHeld) _feedLatched = false;
        if (NearTrench()) return _feedLatched = false;
        if (ManualShoot) return true;
        if (turret == null || turret.IsWrapping()) return _feedLatched = false;
        float error = Mathf.Abs(turret.GetError());
        bool wheelsReady = shooterWheels == null || shooterWheels.AtSpeed();
        float tolerance = _feedLatched ? turretTolerance * Mathf.Max(1f, feedHoldToleranceMultiplier) : turretTolerance;
        _feedLatched = error < tolerance && (wheelsReady || _feedLatched);
        return _feedLatched;
    }

    private static bool HasTable(RebuiltInterpolation i) => i != null && i.interpolationMap != null && i.interpolationMap.Length > 0;

    private void SpinUpAndHold()
    {
        // passing uses its own tables once they are filled in; until then the hub tables (old behaviour)
        bool pass = _passing && HasTable(passFlywheelInterpolation) && HasTable(passHoodInterpolation);
        var fwTable = pass ? passFlywheelInterpolation : flywheelInterpolation;
        var hoodTable = pass ? passHoodInterpolation : hoodInterpolation;
        float rpm = ManualShoot || fwTable == null ? manualShooterRpm : (float)fwTable.Interpolate();
        float hood = ManualShoot || hoodTable == null ? manualHoodAngle : (float)hoodTable.Interpolate();
        if (shooterWheels != null) shooterWheels.SetRpm(rpm);
        _hoodTarget = NearTrench() ? hoodStowAngle : Mathf.Clamp(hood, 0f, hoodMaxAngle);

        if (!Aligned())
        {
            HoldFeeders();
        }
    }

    /// <summary>The kicker beam break: a fuel sitting in the middle of the kicker channel for jamDetectSeconds while
    /// feeding starts an unjam pulse.</summary>
    private void WatchForJam()
    {
        // _feeding is false during an unjam pulse, so the starve timer restarts once feeding resumes
        if (!antiJam || !_feeding) { _jamSensorSince = -1f; _lastKickerFuel = -1f; _consecutiveGaps = 0; return; }
        bool atKicker = FuelAt(jamSensorLocal, jamSensorRadius);
        bool atStage = FuelAt(stageSensorLocal, stageSensorRadius);
        if (stageFuel) _fuelStaged = atStage;

        if (antiStarve)
        {
            float now = Time.time;
            if (_lastKickerFuel < 0f || atKicker || atStage)
            {
                _lastKickerFuel = now;
                _consecutiveGaps = 0;
            }
            else if (now - _lastKickerFuel >= starveDetectSeconds)
            {
                _lastKickerFuel = now;
                int inRobot = HopperFuelCount();
                if (inRobot >= starveMinFuel && !WedgedAtEntrance())
                {
                    // nothing stuck at the entrance to free: backing the kicker off here only delays the next fuel
                    // (and bounces it back if it arrives during the back-off), so feeding just carries on until
                    // consecutive gaps indicate a bridge further back in the hopper/turn.
                    _gapCount++;
                    _consecutiveGaps++;
                    if (starveBridgeGaps > 0 && _consecutiveGaps >= starveBridgeGaps)
                    {
                        _consecutiveGaps = 0;
                        _unjamUntil = now + starveBridgeReverseSeconds;
                        _unjamStarve = false;
                        _unjamBridge = true;
                        _jamSensorSince = -1f;
                        _bridgeCount++;
                        if (debugJams) Debug.Log($"[Obsidian] t={now:F2} hopper bridge after {starveBridgeGaps} feed gaps with {inRobot} fuel, " +
                                                 $"pulsing spindexer ({_bridgeCount} so far)\n{HopperCensus()}\n{EntranceSnapshot()}");
                        return;
                    }
                    if (debugJams) Debug.Log($"[Obsidian] t={now:F2} feed gap with {inRobot} fuel in the robot, nothing " +
                                             $"wedged at the entrance, kicker keeps running ({_gapCount} so far)\n{HopperCensus()}\n{EntranceSnapshot()}");
                }
                else if (inRobot >= starveMinFuel)
                {
                    _consecutiveGaps = 0;
                    _unjamUntil = now + starveReverseSeconds;
                    _unjamStarve = true;
                    _unjamBridge = false;
                    _jamSensorSince = -1f;
                    _starveCount++;
                    if (debugJams) Debug.Log($"[Obsidian] t={now:F2} feed starved with {inRobot} fuel in the robot, " +
                                             $"backing off the kicker ({_starveCount} so far)\n{EntranceSnapshot()}");
                    return;
                }
            }
        }

        if (!atKicker) { _jamSensorSince = -1f; return; }
        if (_jamSensorSince < 0f) _jamSensorSince = Time.time;
        else if (Time.time - _jamSensorSince >= jamDetectSeconds)
        {
            _consecutiveGaps = 0;
            _unjamUntil = Time.time + jamReverseSeconds;
            _unjamStarve = false;
            _unjamBridge = false;
            _jamSensorSince = -1f;
            _unjamCount++;
            if (debugJams) Debug.Log($"[Obsidian] t={Time.time:F2} kicker jam, reversing ({_unjamCount} so far)");
        }
    }

    /// <summary>Kicker backwards, the hopper infeed still pulling in, and the spindexer in its reverse hold (kicker
    /// jam) or backwards at full Inspector speed (hopper bridge, to break up the pack).</summary>
    private void Unjam()
    {
        if (_unjamBridge)
        {
            // Hopper/turn bridge: keep kicker running forward and infeed pulling in, briefly reverse spindexer to break the arch.
            if (hopperInfeedRoller != null) hopperInfeedRoller.OverrideRpm(hopperInfeedHoldRpm);
            if (spindexerRollers != null) spindexerRollers.FlipRpm();
            return;
        }
        if (kickerRollers != null) kickerRollers.FlipRpm();
        // Starved feed: only the kicker backs off, to free a ball wedged against the chute plates. The spindexer,
        // its infeed and the long roller under the arm keep running forward; reversing them (as this used to)
        // carried fuel away from the entrance and pushed the arm's fuel back out, so every pulse undid the feed.
        if (_unjamStarve) return;
        if (hopperInfeedRoller != null) hopperInfeedRoller.OverrideRpm(hopperInfeedHoldRpm);
        if (spindexerRollers != null) spindexerRollers.OverrideRpm(spindexerReverseRpm);
    }

    private float _lastKickerFuel = -1f;
    private int _gapCount;
    private int _consecutiveGaps;
    private bool _unjamBridge;
    private int _bridgeCount;
    private Rigidbody _robotRb;

    /// <summary>A fuel stalled at the feed entrance: within starveWedgeRadius of the stage or kicker beam break and
    /// moving slower than starveWedgeSpeed relative to the robot.</summary>
    private bool WedgedAtEntrance()
    {
        if (_robotRb == null) _robotRb = GetComponent<Rigidbody>();
        ScanFuel();
        Vector3 stage = transform.TransformPoint(stageSensorLocal);
        Vector3 kick = transform.TransformPoint(jamSensorLocal);
        float r2 = starveWedgeRadius * starveWedgeRadius;
        foreach (var rb in _fuelBodies)
        {
            if (rb == null) continue;
            Vector3 c = rb.worldCenterOfMass;
            if ((c - stage).sqrMagnitude > r2 && (c - kick).sqrMagnitude > r2) continue;
            Vector3 v = rb.velocity - (_robotRb != null ? _robotRb.GetPointVelocity(c) : Vector3.zero);
            if (v.magnitude < starveWedgeSpeed) return true;
        }
        return false;
    }

    /// <summary>Where the robot's fuel is, by region (robot-local): the spindexer floor's back lane (feeding the
    /// entrance) and front lane, the layer above the floor, and the front of the hopper by the intake.</summary>
    private string HopperCensus()
    {
        int back = 0, front = 0, upper = 0, mouth = 0;
        foreach (var rb in _fuelBodies)
        {
            if (rb == null) continue;
            Vector3 l = transform.InverseTransformPoint(rb.worldCenterOfMass);
            if (l.z >= 0.2f) mouth++;
            else if (l.y >= 0.25f) upper++;
            else if (l.z < 0.0f) back++;
            else front++;
        }
        return $"  census: floor back lane {back}, floor front lane {front}, upper layer {upper}, front by intake {mouth}";
    }
    private bool _unjamStarve;
    private int _starveCount;
    private float _lastFuelScanTime = -1f;

    /// <summary>Loose fuel inside the robot (the fuel logger's box), rescanned at most every FuelScanInterval.</summary>
    private int HopperFuelCount()
    {
        if (_lastFuelScanTime < 0f || Time.time - _lastFuelScanTime >= FuelScanInterval) ScanFuel();
        return _fuelBodies.Count;
    }

    /// <summary>A beam break: true when a loose fuel (not part of the robot) overlaps the robot-local point.</summary>
    private bool FuelAt(Vector3 local, float radius)
    {
        if (_gamePieceMask == 0) _gamePieceMask = LayerMask.GetMask("GamePiece1", "GamePiece2", "GamePieceAlt");
        int n = Physics.OverlapSphereNonAlloc(transform.TransformPoint(local), radius, _jamSensorHits,
                                              _gamePieceMask == 0 ? ~0 : _gamePieceMask, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
            if (_jamSensorHits[i].attachedRigidbody != null && !_jamSensorHits[i].transform.IsChildOf(transform))
                return true;
        return false;
    }

    private IRoller[] _intakeRollerParts;
    private IRoller _topIntakeRoller;

    /// <summary>Stops every intake roller but the highest one (robot-local), which turns inward (as when intaking)
    /// at its Inspector rpm divided by agitateRollerDivider.</summary>
    private void StopIntakeRollersButTop()
    {
        if (_intakeRollerParts == null)
        {
            var parts = new List<IRoller>();
            for (int i = 0; i < 16; i++)
            {
                try { parts.Add(intakeRollers.GetRoller(i).Value); }
                catch (System.IndexOutOfRangeException) { break; }
            }
            _intakeRollerParts = parts.ToArray();
            float best = float.NegativeInfinity;
            foreach (var r in _intakeRollerParts)
            {
                if (!(r is Component c)) continue;
                float y = transform.InverseTransformPoint(c.transform.position).y;
                if (y > best) { best = y; _topIntakeRoller = r; }
            }
        }
        // the top roller turns at the agitation speed, not full: at full speed it packed fuel into the arm's path
        foreach (var r in _intakeRollerParts)
        {
            if (r == null) continue;
            if (r == _topIntakeRoller) r.DivideSpeed(Mathf.Max(1f, agitateRollerDivider));
            else r.Stop();
        }
    }

    private void HoldFeeders()
    {
        if (kickerRollers != null) kickerRollers.Stop();
        // Overrides are first come, first served each step, so the infeed roller is set first and the group's
        // override below leaves it alone (RollerGroup.Stop() would not, so the group is stopped with OverrideRpm(0)).
        if (hopperInfeedRoller != null) hopperInfeedRoller.OverrideRpm(hopperInfeedHoldRpm);
        _fuelStaged = stageFuel && FuelAt(stageSensorLocal, stageSensorRadius);
        if (spindexerRollers == null) return;
        if (!stageFuel) spindexerRollers.OverrideRpm(spindexerReverseRpm);
        else if (_fuelStaged) spindexerRollers.OverrideRpm(0f);
        // otherwise no override: the spindexer runs at its Inspector rpm and brings the next fuel up to the kicker
    }

    // ---------------- Fuel logger (debugJams) ----------------
    // Counts loose fuel inside the robot (a robot-local box around every chassis collider, the intake arm left out so
    // fuel sitting in the intake mouth isn't counted as hopper fuel), and reports the feeder/intake state with it.

    private const float FuelScanInterval = 0.25f;
    private const float FuelStillSeconds = 1f;
    private const float FuelStillMeters = 0.01f;
    private const float IntakeStallInches = 0.5f;

    private Bounds _hopperBounds;
    private bool _hopperBoundsReady;
    private readonly Collider[] _fuelScanHits = new Collider[256];
    private string _lastFuelSignature;
    private float _intakeStallSince = -1f;
    private float _lastIntakePos = float.NaN;

    private void BuildHopperBounds()
    {
        _hopperBoundsReady = true;
        bool any = false;
        foreach (var c in GetComponentsInChildren<Collider>())
        {
            if (c.isTrigger || !c.enabled) continue;
            if (intakeJoint != null && c.transform.IsChildOf(intakeJoint.transform)) continue;
            Bounds b = c.bounds;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) != 0 ? b.max.x : b.min.x,
                                         (i & 2) != 0 ? b.max.y : b.min.y,
                                         (i & 4) != 0 ? b.max.z : b.min.z);
                Vector3 local = transform.InverseTransformPoint(corner);
                if (!any) { _hopperBounds = new Bounds(local, Vector3.zero); any = true; }
                else _hopperBounds.Encapsulate(local);
            }
        }
        if (!any) _hopperBounds = new Bounds(Vector3.zero, Vector3.one);
        Debug.Log($"[Obsidian fuel] robot box (robot-local) center {_hopperBounds.center:F3} size {_hopperBounds.size:F3}");
    }

    private void ScanFuel()
    {
        _lastFuelScanTime = Time.time;
        if (!_hopperBoundsReady) BuildHopperBounds();
        if (_gamePieceMask == 0) _gamePieceMask = LayerMask.GetMask("GamePiece1", "GamePiece2", "GamePieceAlt");
        Vector3 half = Vector3.Scale(_hopperBounds.extents, transform.lossyScale);
        int n = Physics.OverlapBoxNonAlloc(transform.TransformPoint(_hopperBounds.center), half, _fuelScanHits,
                                           transform.rotation, _gamePieceMask == 0 ? ~0 : _gamePieceMask,
                                           QueryTriggerInteraction.Ignore);
        _fuelBodies.Clear();
        for (int i = 0; i < n; i++)
        {
            Rigidbody rb = _fuelScanHits[i].attachedRigidbody;
            if (rb == null || rb.transform.IsChildOf(transform) || _fuelBodies.Contains(rb)) continue;
            _fuelBodies.Add(rb);
        }
    }

    private void LogFuel()
    {
        float now = Time.time;
        if (now < _nextFuelScan) return;
        _nextFuelScan = now + FuelScanInterval;

        ScanFuel();

        // which fuel has stopped moving
        int stuck = 0;
        foreach (var rb in _fuelBodies)
        {
            Vector3 p = rb.position;
            if (!_stillSince.TryGetValue(rb, out var s) || (p - s.pos).sqrMagnitude > FuelStillMeters * FuelStillMeters)
                _stillSince[rb] = (now, p);
            else if (now - s.since >= FuelStillSeconds) stuck++;
        }
        _exitExpired.Clear();
        foreach (var rb in _stillSince.Keys) if (rb == null || !_fuelBodies.Contains(rb)) _exitExpired.Add(rb);
        foreach (var rb in _exitExpired) _stillSince.Remove(rb);

        // intake arm stall: far from its target and not moving
        float armPos = IntakePosition();
        bool armMoving = float.IsNaN(_lastIntakePos) || Mathf.Abs(armPos - _lastIntakePos) > 0.05f;
        _lastIntakePos = armPos;
        if (Mathf.Abs(_intakeTarget - armPos) > IntakeStallInches && !armMoving)
        {
            if (_intakeStallSince < 0f) _intakeStallSince = now;
        }
        else _intakeStallSince = -1f;
        bool armStalled = _intakeStallSince >= 0f && now - _intakeStallSince >= 0.5f;

        bool unjamming = antiJam && now < _unjamUntil;
        string agitate = _agitating ? $" agitate#{_agitateStroke}{(_agitateUp ? "in" : "out")}" : "";
        string signature = $"fuel {_fuelBodies.Count} stuck {stuck} | shoot {B(ShootHeld)} feed {B(_feeding)} " +
                           $"unjam {B(unjamming)} staged {B(_fuelStaged)} intake {B(IntakeAction)} out {B(OuttakeHeld)} " +
                           $"deployed {B(_intakeDeployed)}{(_agitating ? " agitating" : "")}{(armStalled ? " ARM STALLED" : "")}";

        bool changed = signature != _lastFuelSignature;
        if (_feeding && !_rollerMapLogged) LogRollerMap();
        bool problem = stuck > 0 || armStalled;
        if (!changed && !(problem && now >= _nextJamReport)) return;
        if (_fuelBodies.Count == 0 && !changed) return;
        _lastFuelSignature = signature;
        _nextJamReport = now + 1f;

        var sb = new System.Text.StringBuilder();
        sb.Append($"[Obsidian fuel] t={now:F2} {signature} | arm {armPos:F2}->{_intakeTarget:F2}in{agitate}");
        if (problem)
        {
            if (armStalled) sb.Append($"\n  arm stalled {now - _intakeStallSince:F1}s; touching: {Touching(intakeJoint != null ? intakeJoint.transform : null)}");
            foreach (var rb in _fuelBodies)
            {
                if (!_stillSince.TryGetValue(rb, out var s) || now - s.since < FuelStillSeconds) continue;
                Vector3 local = transform.InverseTransformPoint(rb.position);
                sb.Append($"\n  stuck {rb.name} local {local:F3} still {now - s.since:F1}s touching: {FuelContacts(rb)}");
            }
        }
        Debug.Log(sb.ToString());
    }

    private static string B(bool v) => v ? "Y" : "n";

    /// <summary>Robot parts and other fuel overlapping a fuel (its collider grown by 1 cm).</summary>
    /// <summary>The fuel nearest the stage beam break (the feed entrance) when a starve fires: where each sits,
    /// how fast it moves and what holds it, so a bridge or pocket over the entrance shows up by name.</summary>
    private string EntranceSnapshot()
    {
        ScanFuel();
        Vector3 stage = transform.TransformPoint(stageSensorLocal);
        var near = new List<Rigidbody>(_fuelBodies);
        near.RemoveAll(b => b == null || (b.worldCenterOfMass - stage).sqrMagnitude > 0.15f * 0.15f);
        near.Sort((a, b) => (a.worldCenterOfMass - stage).sqrMagnitude.CompareTo((b.worldCenterOfMass - stage).sqrMagnitude));
        if (near.Count == 0) return "  entrance: no fuel within 15 cm of the stage beam break";
        var sb = new System.Text.StringBuilder($"  entrance: {near.Count} fuel within 15 cm of the stage beam break, nearest first");
        for (int i = 0; i < near.Count && i < 8; i++)
        {
            Rigidbody rb = near[i];
            sb.Append($"\n  {rb.name} local {transform.InverseTransformPoint(rb.worldCenterOfMass):F3} " +
                      $"{(rb.worldCenterOfMass - stage).magnitude * 100f:F0}cm away, {rb.velocity.magnitude:F2} m/s, touching: {FuelContacts(rb)}");
        }
        return sb.ToString();
    }

    private string FuelContacts(Rigidbody rb)
    {
        Collider own = rb.GetComponent<Collider>();
        if (own == null) own = rb.GetComponentInChildren<Collider>();
        float r = own != null ? own.bounds.extents.x : 0.075f;
        int n = Physics.OverlapSphereNonAlloc(rb.worldCenterOfMass, r + 0.01f, _jamHits, ~0, QueryTriggerInteraction.Ignore);
        int fuel = 0;
        var parts = new List<string>();
        for (int i = 0; i < n; i++)
        {
            Collider c = _jamHits[i];
            if (c.attachedRigidbody == rb) continue;
            if (!c.transform.IsChildOf(transform))
            {
                if (c.attachedRigidbody != null) fuel++;
                continue;
            }
            var roller = c.GetComponentInParent<InteractionRoller>();
            string part = roller != null
                ? $"{roller.name}#{roller.GetInstanceID()}{(roller.isActiveAndEnabled ? "" : " DISABLED")} [{RollerPush(roller, rb.worldCenterOfMass)}]"
                : c.transform.parent != null ? $"{c.transform.parent.name}/{c.name}" : c.name;
            if (!parts.Contains(part)) parts.Add(part);
        }
        if (n == _jamHits.Length) parts.Add("...");
        return $"{fuel} fuel, {(parts.Count > 0 ? string.Join(", ", parts) : "no robot parts")}";
    }

    /// <summary>Loose fuel overlapping any collider under root (the intake arm).</summary>
    private string Touching(Transform root)
    {
        if (root == null) return "n/a";
        int total = 0;
        var names = new List<string>();
        foreach (var rb in _fuelBodies)
        {
            Collider own = rb.GetComponent<Collider>();
            if (own == null) own = rb.GetComponentInChildren<Collider>();
            float r = own != null ? own.bounds.extents.x : 0.075f;
            int n = Physics.OverlapSphereNonAlloc(rb.worldCenterOfMass, r + 0.01f, _jamHits, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                if (!_jamHits[i].transform.IsChildOf(root)) continue;
                total++;
                if (!names.Contains(_jamHits[i].name)) names.Add(_jamHits[i].name);
                break;
            }
        }
        return total == 0 ? "no hopper fuel on the arm" : $"{total} fuel on {string.Join(", ", names)}";
    }

    private bool _rollerMapLogged;

    /// <summary>Surface velocity of the roller where it meets a fuel at ballPos: "rpm, push (robot-local m/s),
    /// exit dot". The exit dot is the push direction against the direction from the fuel to the stage beam
    /// break: +1 pushes it straight at the kicker entrance, -1 straight away, 0 sideways.</summary>
    private string RollerPush(InteractionRoller roller, Vector3 ballPos)
    {
        Vector3 axis = roller.transform.right;
        Vector3 rel = ballPos - roller.transform.position;
        Vector3 radial = rel - axis * Vector3.Dot(rel, axis);
        if (radial.sqrMagnitude < 1e-8f) return $"{roller.realRpm:F0}rpm, on axis";
        float omega = roller.realRpm * 2f * Mathf.PI / 60f;
        float r = radial.magnitude;
#if UNITY_EDITOR
        r = roller.EditorRadius;
#endif
        Vector3 v = Vector3.Cross(axis * omega, radial.normalized * r);
        Vector3 toExit = (transform.TransformPoint(stageSensorLocal) - ballPos).normalized;
        float exitDot = v.sqrMagnitude > 1e-8f ? Vector3.Dot(v.normalized, toExit) : 0f;
        return $"{roller.realRpm:F0}rpm push {transform.InverseTransformDirection(v):F2} exit {exitDot:+0.00;-0.00}";
    }

    /// <summary>Once, when feeding first starts: every hopper/kicker/intake roller's robot-local position, axis,
    /// size and running rpm, plus the beam-break points, so the hopper's flow can be laid out from the log.</summary>
    private void LogRollerMap()
    {
        _rollerMapLogged = true;
        var sb = new System.Text.StringBuilder("[Obsidian fuel] roller map (robot-local metres; stage beam break " +
                                               $"{stageSensorLocal:F3}, kicker jam beam break {jamSensorLocal:F3})");
        foreach (var r in GetComponentsInChildren<InteractionRoller>())
        {
            if (r.name.StartsWith("Shooter")) continue;
            string size = "";
#if UNITY_EDITOR
            size = $" r {r.EditorRadius:F3} len {(r.EditorUsesBeltMode ? r.EditorBeltLength : r.EditorLength):F3}{(r.EditorUsesBeltMode ? " belt" : "")}";
#endif
            sb.Append($"\n  {r.name}#{r.GetInstanceID()} pos {transform.InverseTransformPoint(r.transform.position):F3} " +
                      $"axis {transform.InverseTransformDirection(r.transform.right):F2}{size} rpm {r.realRpm:F0}");
        }
        Debug.Log(sb.ToString());
    }
}
