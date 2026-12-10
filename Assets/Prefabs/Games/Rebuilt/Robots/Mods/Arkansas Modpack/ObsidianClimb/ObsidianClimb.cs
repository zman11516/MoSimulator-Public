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

// FRC 5454 Obsidian, L3 climb alternate. Same turret shooter, hood, intake, spindexer and kicker as Obsidian (this file
// started as a copy of Obsidian.cs and is kept separate so the main robot is never affected), with the elevator climber
// from "Elevator Climb Assembly" on the back face: spring-loaded slide hooks on the fixed stage (top + mid) and on the
// carriage (top + mid), all run by physics. The robot backs up to the tower and climbs face-on, rung by rung, to L3 (see
// the L3 Climber section below). Built by Tools/Modding/Obsidian Climb: Build Alternate (Assets/Editor/ObsidianClimbSetup.cs).
public class ObsidianClimb : RebuiltTurretRobot
{
    [Header("Joints")]
    [SerializeField] private GenericTurret turret;
    [SerializeField] private GenericJoint hoodJoint;
    [SerializeField] private GenericJoint intakeJoint;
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
    [Tooltip("Fuel logger ([ObsidianClimb fuel] in the Console): fuel count in the robot, feeder/intake state, intake arm " +
             "stalls, and every fuel that has sat still inside the robot for over a second, with what it is touching. " +
             "Logs when the state changes, and every second while something is stuck. Also logs kicker unjams.")]
    [SerializeField] private bool debugJams;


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
        InitClimber();

        Scheduler.AddSubsystems(IntakeArm, Climber);
        Scheduler.AddProtectedSystem(UpdateJoints, UpdateDriveSpeed);
        Scheduler.AddLateRecursive(UpdatePids);
    }

    protected override void LateInit()
    {
        base.LateInit();
        ZeroRampHinge();
        IgnoreSelfCollisions();
        SetupClimberCollisions();
        ConfigureIntakeLimits();
        if (hoodJoint != null)
        {
            // Frictionless hood, except where the prefab gives a collider its own material (the hood arc, rails and
            // cope hood each carry theirs).
            var mat = new PhysicMaterial("ObsidianClimb Hood")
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
        UpdateClimberPhysics();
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
            intakeJoint ? intakeJoint.transform : null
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

        if (Climbing) { driveMp = 0f; turnMp = 0f; }
        else if (ClimberOut) { driveMp = Mathf.Min(driveMp, deployedDriveMultiplier); turnMp = Mathf.Min(turnMp, deployedDriveMultiplier); }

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
                        if (debugJams) Debug.Log($"[ObsidianClimb] t={now:F2} hopper bridge after {starveBridgeGaps} feed gaps with {inRobot} fuel, " +
                                                 $"pulsing spindexer ({_bridgeCount} so far)\n{HopperCensus()}\n{EntranceSnapshot()}");
                        return;
                    }
                    if (debugJams) Debug.Log($"[ObsidianClimb] t={now:F2} feed gap with {inRobot} fuel in the robot, nothing " +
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
                    if (debugJams) Debug.Log($"[ObsidianClimb] t={now:F2} feed starved with {inRobot} fuel in the robot, " +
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
            if (debugJams) Debug.Log($"[ObsidianClimb] t={Time.time:F2} kicker jam, reversing ({_unjamCount} so far)");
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
        Debug.Log($"[ObsidianClimb fuel] robot box (robot-local) center {_hopperBounds.center:F3} size {_hopperBounds.size:F3}");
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
        sb.Append($"[ObsidianClimb fuel] t={now:F2} {signature} | arm {armPos:F2}->{_intakeTarget:F2}in{agitate}");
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
        var sb = new System.Text.StringBuilder("[ObsidianClimb fuel] roller map (robot-local metres; stage beam break " +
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

    // ---------------- L3 Climber ----------------
    // The elevator climber on the back face (robot -Z), run by physics. While it is out, the carriage (inner stage) is its
    // own rigidbody on a ConfigurableJoint to the chassis, driven up and down by the elevator, and each of the 8 hooks is
    // a rigidbody on a spring-loaded slide joint (3" stroke) to its stage. The hooks' colliders follow the real part
    // ("Hook Frame" pieces from ObsidianClimbSetup): a rung meeting the slanted top face as a hook rises pushes it in, it
    // springs back out once it is above the rung, and lowering it drops the rung into the claw notch underneath, which
    // then carries the robot.
    //   1st Climb press: hooks pop out and the elevator rises to the ready height (carriage top hooks just above the low
    //                    rung; drive slowed). Back square into a tower upright: it goes into the bumper gap, between the
    //                    hooks, and stops against the frame, which leaves the hooks right over the rung.
    //   2nd Climb press: if the low rung is under the carriage top hooks, the climb runs on its own to climbToRung (3 = L3)
    //                    and stops on the carriage top hooks on that rung. In auto it only lifts the robot off the carpet
    //                    on the carriage top hooks (L1), short of the fixed hooks, and a 3rd press lowers it back down (unclimb).
    //                    Otherwise the climber stows.
    // Each stroke runs the elevator full up (hooks slide over the next rung and pop out above it), then full down (they
    // catch it and lift the robot until the matching hooks on the fixed stage pop over it). Carriage TOP hooks reach the
    // next rung, carriage MID hooks hand the robot over to the fixed MID hooks 8" higher: two strokes per rung, finishing
    // on the carriage TOP hooks on climbToRung (2 * climbToRung - 1 strokes).
    // While climbing, the chassis (not the climber) passes through the rungs, since its back bumper sits beneath them, and
    // a stabilizer drive stands in for the robot bracing on the tower: the centre of mass is ~0.3 m in front of the hooks,
    // so a free hang would swing it ~45 deg and send the elevator past the next rung.
    private enum ClimbState { Stowed, Deployed, Lifting, Failed, Hanging, Lowering, Stowing }
    private enum StrokePhase { Extend, Retract, Final }

    [Header("L3 Climber")]
    [Tooltip("The carriage (inner stage). Its prefab pose is fully down; it moves up along the robot's up axis.")]
    [SerializeField] private Transform climberCarriage;
    [Tooltip("Hook parts, each with a \"Hook Frame\" child (claw tip, bottom; +Z out of the robot) holding its colliders.")]
    [SerializeField] private Transform[] fixedTopHooks;
    [SerializeField] private Transform[] fixedMidHooks;
    [SerializeField] private Transform[] carriageTopHooks;
    [SerializeField] private Transform[] carriageMidHooks;
    [Tooltip("Carriage travel (m).")]
    [SerializeField] private float carriageTravel = 0.33f;
    [Tooltip("Elevator speed deploying and stowing (m/s).")]
    [SerializeField] private float carriageFreeSpeed = 0.7f;
    [Tooltip("Elevator speed while climbing (m/s).")]
    [SerializeField] private float carriageClimbSpeed = 0.65f;
    [SerializeField] private float carriageMass = 4f;
    [SerializeField] private float hookMass = 1f;
    [Tooltip("Hook slide travel (m).")]
    [SerializeField] private float hookStroke = 0.0762f;
    [Tooltip("Hook spring: force pushing a hook out at full stroke (N) plus this rate per metre pushed in (N/m).")]
    [SerializeField] private float hookPreload = 8f;
    [SerializeField] private float hookSpring = 250f;
    [SerializeField] private float hookDamping = 10f;
    [Tooltip("Force holding the hooks in while the climber stows (N).")]
    [SerializeField] private float hookStowForce = 25f;
    [Tooltip("At the ready height the carriage top hooks' bottom clears the low rung's top by this much (m), so the " +
             "robot can back in under them until a tower upright, inside the bumper gap, stops against the frame.")]
    [SerializeField] private float readyAboveRung = 0.03f;
    [Tooltip("Claw notch centre, in from the hook's tip (m).")]
    [SerializeField] private float notchInFromTip = 0.028f;
    [Tooltip("Horizontal distance from the carriage top hooks' notch to the low rung accepted on the 2nd press (m).")]
    [SerializeField] private float captureDistance = 0.035f;
    [Tooltip("Largest angle between the rung and the robot's side-to-side axis accepted on the 2nd press (deg).")]
    [SerializeField] private float captureAngle = 30f;
    [Tooltip("A stroke that lifts the robot less than this (m) missed its rung.")]
    [SerializeField] private float minRisePerStroke = 0.1f;
    [Tooltip("Elevator extension after the last stroke: lowers the robot onto the fixed hooks (m).")]
    [SerializeField] private float finalExtension = 0.06f;
    [Tooltip("Time each elevator move holds at its end before the next (s).")]
    [SerializeField] private float settleSeconds = 0.08f;
    [Tooltip("Upright/square drive while climbing (N m/rad, N m s/rad).")]
    [SerializeField] private float stabilizerSpring = 40000f;
    [SerializeField] private float stabilizerDamper = 4000f;
    [Tooltip("Time to turn the robot square to the rung once the first stroke has lifted it (s).")]
    [SerializeField] private float squareSeconds = 0.5f;
    [SerializeField] private int climberSolverIterations = 25;
    [SerializeField, Range(0f, 1f)] private float deployedDriveMultiplier = 0.5f;
    [Tooltip("Rung to finish on: 1 = low (L1), 2 = mid (L2), 3 = high (L3).")]
    [SerializeField, Range(1, 3)] private int climbToRung = 3;
    [Tooltip("Auto: the climb only lifts the robot this far (m) on the carriage top hooks (L1), short of the fixed hooks, " +
             "so it can be lowered again.")]
    [SerializeField] private float autoLiftHeight = 0.07f;
    [Tooltip("Auto L1: the elevator never retracts below this (m), which keeps the fixed top hooks under the rung.")]
    [SerializeField] private float autoMinExtension = 0.14f;
    [SerializeField] private bool debugClimb;
    [Tooltip("Treat climbs as auto ones (L1 only) outside a match, for testing.")]
    [SerializeField] private bool simAuto;

    private struct Rung
    {
        public Vector3 a, b;
        public float radius;
        public Collider collider;
        public Vector3 Axis => (b - a).normalized;
        public float Length => (b - a).magnitude;
        public Vector3 Center => 0.5f * (a + b);
    }

    private class Hook
    {
        public Transform t, frame;
        public bool onCarriage, top;
        public Vector3 restPos;
        public Quaternion restRot;
        public Collider[] colliders;
        public Rigidbody rb;
        public ConfigurableJoint joint;
    }

    private ClimbState _climb;
    private StrokePhase _phase;
    private int _stroke;
    private bool _l1Only;
    private float _climbStartY;
    private float _ext, _extTarget, _settle, _stowTimer, _riseFrom;
    private Vector3 _carriageRestPos, _carriageRestInRobot;
    private Quaternion _carriageRestRot;
    private Rigidbody _climbRobotRb, _carriageRb;
    private ConfigurableJoint _carriageJoint, _stabilizer;
    private Quaternion _stabilizerStart, _squareFrom, _squareTo;
    private float _squareBlend;
    private bool _squaring;
    private int _robotSolverIterations;
    private readonly List<Hook> _hooks = new List<Hook>();
    private readonly List<Collider> _climberColliders = new List<Collider>();
    private readonly List<Collider> _bodyColliders = new List<Collider>();
    private readonly List<Rung> _rungs = new List<Rung>();
    private bool _bodyThroughRungs;
    private bool _climberReady;

    private bool Climbing => _climb == ClimbState.Lifting || _climb == ClimbState.Failed || _climb == ClimbState.Hanging ||
                             _climb == ClimbState.Lowering;
    private bool ClimberOut => _climb != ClimbState.Stowed;
    private Vector3 OutDir => -transform.forward;   // the climber faces the robot's -Z

    private void InitClimber()
    {
        if (_carriageRb != null) RemoveClimberBodies();
        _climb = ClimbState.Stowed;
        _hooks.Clear();
        _climberReady = false;
        _climbRobotRb = GetComponent<Rigidbody>();
        if (climberCarriage == null || _climbRobotRb == null) return;
        _carriageRestPos = climberCarriage.localPosition;
        _carriageRestRot = climberCarriage.localRotation;
        void Add(Transform[] group, bool top)
        {
            if (group == null) return;
            foreach (var t in group)
                if (t != null)
                    _hooks.Add(new Hook
                    {
                        t = t, frame = t.Find("Hook Frame"), onCarriage = t.IsChildOf(climberCarriage), top = top,
                        restPos = t.localPosition, restRot = t.localRotation, colliders = t.GetComponentsInChildren<Collider>(true)
                    });
        }
        Add(fixedTopHooks, true);
        Add(fixedMidHooks, false);
        Add(carriageTopHooks, true);
        Add(carriageMidHooks, false);
        _climberReady = true;
    }

    /// <summary>The climber's parts overlap the fixed stage and each other: they collide only with the world.</summary>
    private void SetupClimberCollisions()
    {
        _climberColliders.Clear();
        _bodyColliders.Clear();
        if (!_climberReady) return;
        var climber = new HashSet<Collider>(climberCarriage.GetComponentsInChildren<Collider>(true));
        foreach (var h in _hooks) climber.UnionWith(h.colliders);
        foreach (var c in climber)
            if (c != null && !c.isTrigger) _climberColliders.Add(c);
        foreach (var c in GetComponentsInChildren<Collider>(true))
        {
            if (c == null || c.isTrigger || climber.Contains(c)) continue;
            // preloaded fuel: a free body inside the robot (the intake, ramp, turret and hood all hang on joints)
            var owner = c.GetComponentInParent<Rigidbody>();
            if (owner != null && owner != _climbRobotRb && owner.GetComponent<Joint>() == null) continue;
            _bodyColliders.Add(c);
        }
        foreach (var a in _climberColliders)
        {
            foreach (var b in _bodyColliders) Physics.IgnoreCollision(a, b, true);
            foreach (var b in _climberColliders)
                if (a != b) Physics.IgnoreCollision(a, b, true);
        }
    }

    private void Climber()
    {
        if (!ClimbAction.WasTriggered() || BaseGameManager.Instance == null ||
            BaseGameManager.Instance.RobotState == RobotState.Disabled) return;
        PressClimb();
    }

    /// <summary>What a Climb press does: deploy, start the climb (low rung at the hooks), stow, or retry a missed stroke.</summary>
    public void PressClimb()
    {
        if (!_climberReady) return;
        switch (_climb)
        {
            case ClimbState.Stowed:
            case ClimbState.Stowing: Deploy(); break;
            case ClimbState.Deployed: if (!TryStartClimb()) Stow(); break;
            case ClimbState.Failed:
                _climb = ClimbState.Lifting;
                Begin(StrokePhase.Extend, carriageTravel);
                break;
            case ClimbState.Hanging:
                // only the auto L1 hang can come back down; at the top the climb is finished
                if (_l1Only) Unclimb();
                break;
        }
    }

    public string ClimbStatus()
    {
        return $"{_climb} {(_climb == ClimbState.Lifting ? _phase + " stroke " + (_stroke + 1) : "")} ext {_ext:F3}->{_extTarget:F3} " +
               $"pos {transform.position:F3} up {transform.up:F2} rungs {_rungs.Count} " +
               $"grounded {(DriveController != null && DriveController.IsTouchingGround)} hooks out [{HookSlides()}]";
    }

    private string HookSlides()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var h in _hooks) sb.Append($"{HookSlide(h) / hookStroke:F1} ");
        return sb.ToString().TrimEnd();
    }

    private void Deploy()
    {
        FindTower();
        CreateClimberBodies();
        _climb = ClimbState.Deployed;
        _extTarget = ReadyExtension();
        if (debugClimb) Debug.Log($"[ObsidianClimb] deploy: ready at {_extTarget:F3} m. {ClimbStatus()}");
    }

    private void Stow()
    {
        DestroyStabilizer();
        SetBodyThroughRungs(false);
        _climb = ClimbState.Stowing;
        _extTarget = 0f;
        _stowTimer = 0f;
        if (debugClimb) Debug.Log($"[ObsidianClimb] stow: {ClimbStatus()}");
    }

    /// <summary>Elevator extension that puts the carriage top hooks' bottom readyAboveRung over the low rung's top.</summary>
    private float ReadyExtension()
    {
        float sum = 0f;
        int n = 0;
        foreach (var h in _hooks)
            if (h.onCarriage && h.top && h.frame != null) { sum += h.frame.position.y; n++; }
        if (_rungs.Count == 0 || n == 0) return 0.6f * carriageTravel;
        float bottomAtZero = sum / n - _ext * Mathf.Max(0.1f, Vector3.Dot(transform.up, Vector3.up));
        return Mathf.Clamp(_rungs[0].Center.y + _rungs[0].radius + readyAboveRung - bottomAtZero, 0f, carriageTravel);
    }

    /// <summary>From the auto L1 hang: the elevator extends back to the ready height, lowering the robot onto its wheels
    /// and lifting the hooks clear of the rung, then the climber is Deployed again (drive away, press to stow).</summary>
    private void Unclimb()
    {
        _climb = ClimbState.Lowering;
        // back down by however far it was lifted, plus enough to lift the hooks clear of the rung
        _extTarget = Mathf.Clamp(_ext + Mathf.Max(0f, transform.position.y - _climbStartY) + 0.05f, 0f, carriageTravel);
        _settle = 0f;
        if (debugClimb) Debug.Log($"[ObsidianClimb] unclimb: {ClimbStatus()}");
    }

    private static bool InAuto => BaseGameManager.Instance != null && BaseGameManager.Instance.GameState == GameState.Auto;

    private bool TryStartClimb()
    {
        if (_rungs.Count == 0) FindTower();
        if (_rungs.Count == 0 || !TryCarriageTopNotch(out Vector3 notch)) return false;
        Rung r = _rungs[0];
        float ang = Vector3.Angle(Flat(r.Axis), Flat(transform.right));
        ang = Mathf.Min(ang, 180f - ang);
        Vector3 d = notch - ClosestOnRung(r, notch);
        d.y = 0f;
        bool ok = ang <= captureAngle && d.magnitude <= captureDistance;
        if (debugClimb) Debug.Log($"[ObsidianClimb] climb press: angle {ang:F0} deg, notch {d.magnitude:F3} m from the low rung -> {(ok ? "climb" : "stow")}");
        if (!ok) return false;
        _stroke = 0;
        _l1Only = InAuto || simAuto;
        _climbStartY = transform.position.y;
        _climb = ClimbState.Lifting;
        CreateStabilizer();
        SetBodyThroughRungs(true);
        Begin(StrokePhase.Extend, carriageTravel);
        return true;
    }

    private bool TryCarriageTopNotch(out Vector3 notch)
    {
        notch = Vector3.zero;
        int n = 0;
        foreach (var h in _hooks)
            if (h.onCarriage && h.top && h.frame != null) { notch += h.frame.TransformPoint(0f, 0f, -notchInFromTip); n++; }
        if (n == 0) return false;
        notch /= n;
        return true;
    }

    private void Begin(StrokePhase phase, float target)
    {
        _phase = phase;
        _extTarget = Mathf.Clamp(target, 0f, carriageTravel);
        _settle = 0f;
        if (debugClimb) Debug.Log($"[ObsidianClimb] stroke {_stroke + 1}/{2 * climbToRung - 1} {phase}: {ClimbStatus()}");
    }

    private void Fail(float rise)
    {
        if (DriveController != null && DriveController.IsTouchingGround)
        {
            // still on the carpet: back to the ready height so the driver can line up again
            DestroyStabilizer();
            SetBodyThroughRungs(false);
            _climb = ClimbState.Deployed;
            _extTarget = ReadyExtension();
            Debug.Log($"[ObsidianClimb] the hooks missed the low rung (lifted {rise:F3} m). Back at the ready height: line up and press Climb again.");
        }
        else
        {
            _climb = ClimbState.Failed;
            Debug.Log($"[ObsidianClimb] stroke {_stroke + 1} missed its rung (lifted {rise:F3} m). Press Climb to retry it. {ClimbStatus()}");
        }
    }

    private static Vector3 Flat(Vector3 v) { v.y = 0f; return v.normalized; }

    private static Vector3 ClosestOnRung(Rung r, Vector3 p)
    {
        float t = Mathf.Clamp(Vector3.Dot(p - r.a, r.Axis), 0f, r.Length);
        return r.a + r.Axis * t;
    }

    /// <summary>The nearest tower's rungs (capsule colliders named "Tower Rung"), low to high.</summary>
    private void FindTower()
    {
        SetBodyThroughRungs(false);
        _rungs.Clear();
        Transform best = null;
        float bestDist = float.MaxValue;
        // the robot's own scene first (the field it was spawned into), then anywhere
        var caps = new List<CapsuleCollider>();
        foreach (var root in gameObject.scene.GetRootGameObjects()) caps.AddRange(root.GetComponentsInChildren<CapsuleCollider>());
        for (int pass = 0; pass < 2 && best == null; pass++)
        {
            if (pass == 1) caps = new List<CapsuleCollider>(FindObjectsByType<CapsuleCollider>(FindObjectsSortMode.None));
            foreach (var c in caps)
            {
                if (!c.name.Contains("Tower Rung")) continue;
                float d = (c.transform.TransformPoint(c.center) - transform.position).sqrMagnitude;
                if (d < bestDist) { bestDist = d; best = TowerOf(c.transform); }
            }
        }
        if (best == null) return;
        foreach (var cap in best.GetComponentsInChildren<CapsuleCollider>(true))
        {
            if (cap.isTrigger || !cap.name.Contains("Tower Rung")) continue;
            Vector3 dir = cap.direction == 0 ? Vector3.right : cap.direction == 1 ? Vector3.up : Vector3.forward;
            Vector3 scale = cap.transform.lossyScale;
            float axisScale = Mathf.Abs(cap.direction == 0 ? scale.x : cap.direction == 1 ? scale.y : scale.z);
            float radScale = cap.direction == 0 ? Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z))
                           : cap.direction == 1 ? Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z))
                           : Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
            Vector3 center = cap.transform.TransformPoint(cap.center);
            Vector3 axis = cap.transform.TransformDirection(dir).normalized;
            float half = 0.5f * cap.height * axisScale;
            _rungs.Add(new Rung { a = center - axis * half, b = center + axis * half, radius = cap.radius * radScale, collider = cap });
        }
        _rungs.Sort((x, y) => x.a.y.CompareTo(y.a.y));
        // the hooks straddle an upright (it sits in the bumper gap, between them) with only millimetres to spare:
        // the climber touches only the rungs, the uprights and the rest of the tower brace the chassis
        foreach (var tc in best.GetComponentsInChildren<Collider>(true))
        {
            if (tc.isTrigger || tc.name.Contains("Tower Rung")) continue;
            foreach (var c in _climberColliders)
                if (c != null) Physics.IgnoreCollision(c, tc, true);
        }
        if (debugClimb) Debug.Log($"[ObsidianClimb] tower {best.name}: {_rungs.Count} rungs");
    }

    private static Transform TowerOf(Transform t)
    {
        for (Transform p = t; p != null; p = p.parent)
            if (p.name.EndsWith("Tower")) return p;
        return t.parent != null && t.parent.parent != null ? t.parent.parent : t.parent;
    }

    /// <summary>While climbing, the chassis (everything but the carriage and hooks) passes through the rungs.</summary>
    private void SetBodyThroughRungs(bool through)
    {
        if (_bodyThroughRungs == through) return;
        _bodyThroughRungs = through;
        foreach (var r in _rungs)
        {
            if (r.collider == null) continue;
            foreach (var c in _bodyColliders)
                if (c != null) Physics.IgnoreCollision(c, r.collider, through);
        }
    }

    private void CreateClimberBodies()
    {
        if (_carriageRb != null || !_climberReady) return;
        _robotSolverIterations = _climbRobotRb.solverIterations;
        _climbRobotRb.solverIterations = Mathf.Max(_climbRobotRb.solverIterations, climberSolverIterations);
        climberCarriage.localPosition = _carriageRestPos;
        climberCarriage.localRotation = _carriageRestRot;
        foreach (var h in _hooks) { h.t.localPosition = h.restPos; h.t.localRotation = h.restRot; }
        _ext = 0f;
        _carriageRestInRobot = transform.InverseTransformPoint(climberCarriage.position);

        // carriage: locked to a point on the chassis that the elevator moves along the robot's up axis
        _carriageRb = AddBody(climberCarriage.gameObject, carriageMass);
        _carriageJoint = AddSlide(climberCarriage, _climbRobotRb, _carriageRestInRobot, ConfigurableJointMotion.Locked, 0f);

        // hooks: a slide along the robot's Z, from slid in to hookStroke out; the spring is applied in UpdateHookSprings
        foreach (var h in _hooks)
        {
            Rigidbody parent = h.onCarriage ? _carriageRb : _climbRobotRb;
            h.rb = AddBody(h.t.gameObject, hookMass);
            Vector3 mid = parent.transform.InverseTransformPoint(h.t.position + OutDir * (0.5f * hookStroke));
            h.joint = AddSlide(h.t, parent, mid, ConfigurableJointMotion.Limited, 0.5f * hookStroke);
        }
    }

    private Rigidbody AddBody(GameObject go, float mass)
    {
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = mass;
        rb.interpolation = _climbRobotRb.interpolation;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        rb.solverIterations = climberSolverIterations;
        rb.solverVelocityIterations = Mathf.Max(rb.solverVelocityIterations, 4);
        rb.velocity = _climbRobotRb.GetPointVelocity(go.transform.position);
        rb.angularVelocity = _climbRobotRb.angularVelocity;
        return rb;
    }

    /// <summary>A joint whose X and Y axes are the robot's right and up (so Z is the robot's forward), body origin at
    /// connectedAnchor; Z gets zMotion (hooks) and the rest is locked.</summary>
    private ConfigurableJoint AddSlide(Transform body, Rigidbody connected, Vector3 connectedAnchor, ConfigurableJointMotion zMotion, float zLimit)
    {
        var j = body.gameObject.AddComponent<ConfigurableJoint>();
        j.axis = body.InverseTransformDirection(transform.right).normalized;
        j.secondaryAxis = body.InverseTransformDirection(transform.up).normalized;
        j.autoConfigureConnectedAnchor = false;
        j.anchor = Vector3.zero;
        j.connectedBody = connected;
        j.connectedAnchor = connectedAnchor;
        j.xMotion = ConfigurableJointMotion.Locked;
        j.yMotion = ConfigurableJointMotion.Locked;
        j.zMotion = zMotion;
        j.angularXMotion = ConfigurableJointMotion.Locked;
        j.angularYMotion = ConfigurableJointMotion.Locked;
        j.angularZMotion = ConfigurableJointMotion.Locked;
        if (zMotion == ConfigurableJointMotion.Limited) j.linearLimit = new SoftJointLimit { limit = zLimit };
        j.enableCollision = false;
        j.projectionMode = JointProjectionMode.PositionAndRotation;
        j.projectionDistance = 0.01f;
        return j;
    }

    private void RemoveClimberBodies()
    {
        DestroyStabilizer();
        foreach (var h in _hooks)
        {
            if (h.joint != null) DestroyImmediate(h.joint);
            if (h.rb != null) DestroyImmediate(h.rb);
            h.joint = null;
            h.rb = null;
            if (h.t != null) { h.t.localPosition = h.restPos; h.t.localRotation = h.restRot; }
        }
        if (_carriageJoint != null) DestroyImmediate(_carriageJoint);
        if (_carriageRb != null) DestroyImmediate(_carriageRb);
        _carriageJoint = null;
        _carriageRb = null;
        if (climberCarriage != null) { climberCarriage.localPosition = _carriageRestPos; climberCarriage.localRotation = _carriageRestRot; }
        if (_climbRobotRb != null) _climbRobotRb.solverIterations = _robotSolverIterations;
        _ext = 0f;
        _extTarget = 0f;
    }

    /// <summary>Holds the robot upright, as bracing on the tower would. Heading is left alone until the first stroke has
    /// lifted it off the carpet (squaring it with the wheels down slides it off the rung); then SquareStabilizer turns
    /// it square to the rung, so the wide-set fixed hooks meet the rung together.</summary>
    private void CreateStabilizer()
    {
        DestroyStabilizer();
        _stabilizerStart = transform.rotation;
        _squaring = false;
        Quaternion target = Quaternion.LookRotation(Flat(transform.forward), Vector3.up);
        var j = gameObject.AddComponent<ConfigurableJoint>();
        j.xMotion = ConfigurableJointMotion.Free;
        j.yMotion = ConfigurableJointMotion.Free;
        j.zMotion = ConfigurableJointMotion.Free;
        j.angularXMotion = ConfigurableJointMotion.Free;
        j.angularYMotion = ConfigurableJointMotion.Free;
        j.angularZMotion = ConfigurableJointMotion.Free;
        j.rotationDriveMode = RotationDriveMode.Slerp;
        j.slerpDrive = new JointDrive { positionSpring = stabilizerSpring, positionDamper = stabilizerDamper, maximumForce = float.MaxValue };
        // a joint with no connected body drives toward world rotations: targetRotation = start * inverse(target)
        j.targetRotation = _stabilizerStart * Quaternion.Inverse(target);
        _stabilizer = j;
    }

    private void SquareStabilizer()
    {
        if (_stabilizer == null || _rungs.Count == 0) return;
        Vector3 into = Vector3.Cross(Vector3.up, Flat(_rungs[0].Axis)).normalized;
        if (Vector3.Dot(into, Flat(OutDir)) < 0f) into = -into;
        _squareFrom = Quaternion.LookRotation(Flat(transform.forward), Vector3.up);
        _squareTo = Quaternion.LookRotation(-into, Vector3.up);
        _squareBlend = 0f;
        _squaring = true;
    }

    /// <summary>Turns the stabilizer's target from the heading it lifted off with to square, over squareSeconds.</summary>
    private void UpdateStabilizer(float dt)
    {
        if (!_squaring || _stabilizer == null) return;
        _squareBlend = Mathf.Min(1f, _squareBlend + dt / Mathf.Max(0.01f, squareSeconds));
        Quaternion target = Quaternion.Slerp(_squareFrom, _squareTo, Mathf.SmoothStep(0f, 1f, _squareBlend));
        _stabilizer.targetRotation = _stabilizerStart * Quaternion.Inverse(target);
        if (_squareBlend >= 1f) _squaring = false;
    }

    private void DestroyStabilizer()
    {
        if (_stabilizer != null) DestroyImmediate(_stabilizer);
        _stabilizer = null;
    }

    private void UpdateClimberPhysics()
    {
        if (!_climberReady || _carriageRb == null) return;
        float dt = Time.fixedDeltaTime;
        bool enabled = BaseGameManager.Instance == null || BaseGameManager.Instance.RobotState != RobotState.Disabled;
        if (enabled)
        {
            StepClimb(dt);
            UpdateStabilizer(dt);
            float speed = _climb == ClimbState.Lifting || _climb == ClimbState.Lowering ? carriageClimbSpeed : carriageFreeSpeed;
            _ext = Mathf.MoveTowards(_ext, _extTarget, speed * dt);
        }
        _carriageJoint.connectedAnchor = _carriageRestInRobot + Vector3.up * _ext;
        UpdateHookSprings();

        if (_climb == ClimbState.Stowing && Mathf.Abs(_ext) < 1e-4f)
        {
            _stowTimer += dt;
            if (_stowTimer > 0.3f)
            {
                RemoveClimberBodies();
                _climb = ClimbState.Stowed;
            }
        }
    }

    private void StepClimb(float dt)
    {
        if (_climb == ClimbState.Lowering)
        {
            if (Mathf.Abs(_ext - _extTarget) > 1e-4f) { _settle = 0f; return; }
            _settle += dt;
            if (_settle < settleSeconds) return;
            DestroyStabilizer();
            SetBodyThroughRungs(false);
            _l1Only = false;
            _climb = ClimbState.Deployed;
            if (debugClimb) Debug.Log($"[ObsidianClimb] unclimbed: {ClimbStatus()}");
            return;
        }
        if (_climb != ClimbState.Lifting) return;
        if (_l1Only && _phase == StrokePhase.Retract && _extTarget < _ext &&
            (transform.position.y - _riseFrom >= autoLiftHeight || _ext <= autoMinExtension))
        {
            // auto: hold here, on the carriage top hooks only
            _extTarget = _ext;
            float lift = transform.position.y - _riseFrom;
            if (DriveController != null && DriveController.IsTouchingGround && lift < 0.5f * autoLiftHeight) { Fail(lift); return; }
            _climb = ClimbState.Hanging;
            Debug.Log($"[ObsidianClimb] L1 (auto): lifted {lift:F3} m. Press Climb to lower. {ClimbStatus()}");
            return;
        }
        if (Mathf.Abs(_ext - _extTarget) > 1e-4f) { _settle = 0f; return; }
        _settle += dt;
        if (_settle < settleSeconds) return;
        switch (_phase)
        {
            case StrokePhase.Extend:
                _riseFrom = transform.position.y;
                Begin(StrokePhase.Retract, 0f);
                break;
            case StrokePhase.Retract:
                float rise = transform.position.y - _riseFrom;
                if (rise < minRisePerStroke) { Fail(rise); break; }
                _stroke++;
                if (_stroke == 1) SquareStabilizer();
                // Finish on the carriage top hooks on climbToRung (2 * rung - 1 strokes: 5 strokes for L3),
                // without doing the extra mid-hook stroke or lowering onto the fixed hooks.
                int targetStrokes = 2 * Mathf.Min(climbToRung, Mathf.Max(1, _rungs.Count)) - 1;
                if (_stroke >= targetStrokes)
                {
                    _climb = ClimbState.Hanging;
                    if (debugClimb) Debug.Log($"[ObsidianClimb] hanging: {ClimbStatus()}");
                }
                else Begin(StrokePhase.Extend, carriageTravel);
                break;
            case StrokePhase.Final:
                _climb = ClimbState.Hanging;
                if (debugClimb) Debug.Log($"[ObsidianClimb] hanging: {ClimbStatus()}");
                break;
        }
    }

    /// <summary>How far a hook is out of its slid-in pose along the robot's -Z (m).</summary>
    private float HookSlide(Hook h)
    {
        if (h.t == null || h.t.parent == null) return 0f;
        return Vector3.Dot(h.t.position - h.t.parent.TransformPoint(h.restPos), OutDir);
    }

    /// <summary>The hook springs: out while the climber is out, in while it stows.</summary>
    private void UpdateHookSprings()
    {
        Vector3 outDir = OutDir;
        bool stowing = _climb == ClimbState.Stowing;
        foreach (var h in _hooks)
        {
            if (h.rb == null) continue;
            Rigidbody parent = h.onCarriage ? _carriageRb : _climbRobotRb;
            float s = HookSlide(h);
            float v = Vector3.Dot(h.rb.velocity - parent.GetPointVelocity(h.t.position), outDir);
            float f = stowing ? -hookStowForce : hookPreload + hookSpring * Mathf.Max(0f, hookStroke - s);
            f -= hookDamping * v;
            h.rb.AddForce(outDir * f);
            parent.AddForceAtPosition(-outDir * f, h.t.position);
        }
    }
}
