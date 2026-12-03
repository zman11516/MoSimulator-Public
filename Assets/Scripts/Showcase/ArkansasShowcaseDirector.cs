using System;
using System.Collections;
using System.Collections.Generic;
using GameSystems.Management;
using Games.Rebuilt.GamePieceSystem;
using Games.Rebuilt.Robots;
using MoSimCore.BaseClasses.GameManagement.TimerManagement;
using MoSimCore.Enums;
using RobotFramework;
using TMPro;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Users;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace MoSim.Showcase
{
    /// <summary>
    /// Reveal video for the Arkansas Modpack (5454 Obsidian, 16 Bomb Squad, 3937 Breakaway).
    ///
    /// The edit is cut to "This Is New" from its start (160 BPM; one edit beat = 2 song beats = 0.75s, beat 0 = 0.057s).
    /// Song sections: quiet intro to beat 8 (6.06s), loud to beat 36 (27s), a dip to beat 40, chorus from beat 40 (30.06s),
    /// a dip at beat 54.6, verse from beat 56. Cold open = intro, drop = beat 8, robots = the loud section, 3937's
    /// trench run = the dip, score + pass on the chorus hit, finale through the chorus, end card on the verse:
    ///   cold open (dark lineup, title)  ->  drop  ->  one 4-bar section per robot
    ///   (hero orbit + name card, intake, shot, slow-mo shot)  ->  3-robot finale  ->  end card.
    ///
    /// Simulation and edit run on separate clocks: shots are timed in edit seconds (what the viewer sees),
    /// robots in game seconds, so slow-motion (Time.timeScale &lt; 1) never shifts a cut off the beat.
    /// Robots that need loaded hoppers are spawned a second before their first shot, off camera, so the
    /// fuel has settled before anyone sees it.
    /// </summary>
    public class ArkansasShowcaseDirector : MonoBehaviour
    {
        public GameObject ObsidianPrefab;
        public GameObject BombSquadPrefab;
        public GameObject BreakawayPrefab;
        public GameObject FuelPrefab;
        public TMP_FontAsset Font;
        public Sprite LogoSprite;
        public AudioClip Music;
        public float MusicVolume = 0.85f;

        /// <summary>When true, the timeline holds on its first (black) frame until <see cref="RecorderStarted"/> is set.</summary>
        public bool WaitForRecorder = true;
        public bool RecorderStarted;

        public float DurationSeconds => TotalDuration;
        public bool IsReady { get; private set; }
        public bool IsFinished { get; private set; }
        public float Elapsed { get; private set; }

        // ---------------------------------------------------------------- timing

        private const float Bpm = 80f;            // half the song's 160: one edit beat is two song beats
        private const float BeatLen = 60f / Bpm;
        private const float FirstBeat = 0.057f;
        private const float MusicStart = 0f;      // the song plays from its start
        private const float TotalDuration = 53.06f;

        private static float B(float beat) => FirstBeat + beat * BeatLen;

        private enum ShotId
        {
            Presents, ColdDolly, ColdPush, Title,
            HeroObsidian, IntakeObsidian, ClimbObsidian,
            HeroBomb, IntakeBomb,
            HeroBreakaway, TrenchBreakaway, ScorePass,
            FinaleBehind, FinaleSlow, FinaleCrane,
        }

        private struct Shot
        {
            public ShotId Id;
            public float Start;
            public float End;
            public float Length => End - Start;
        }

        private static readonly Shot[] Shots =
        {
            new Shot { Id = ShotId.Presents,        Start = 0f,     End = B(1) },
            new Shot { Id = ShotId.ColdDolly,       Start = B(1),   End = B(3.5f) },
            new Shot { Id = ShotId.ColdPush,        Start = B(3.5f), End = B(5) },
            new Shot { Id = ShotId.Title,           Start = B(5),   End = B(8) },     // title on the intro's last bars
            new Shot { Id = ShotId.HeroObsidian,    Start = B(8),   End = B(12) },    // the drop: song 6.06s
            new Shot { Id = ShotId.IntakeObsidian,  Start = B(12),  End = B(16) },
            new Shot { Id = ShotId.ClimbObsidian,   Start = B(16),  End = B(24) },
            new Shot { Id = ShotId.HeroBomb,        Start = B(24),  End = B(28) },
            new Shot { Id = ShotId.IntakeBomb,      Start = B(28),  End = B(32) },
            new Shot { Id = ShotId.HeroBreakaway,   Start = B(32),  End = B(36) },
            new Shot { Id = ShotId.TrenchBreakaway, Start = B(36),  End = B(40) },    // the dip before the chorus
            new Shot { Id = ShotId.ScorePass,       Start = B(40),  End = B(46) },    // chorus hit: song 30.06s
            new Shot { Id = ShotId.FinaleBehind,    Start = B(46),  End = B(50) },
            new Shot { Id = ShotId.FinaleSlow,      Start = B(50),  End = B(54) },
            new Shot { Id = ShotId.FinaleCrane,     Start = B(54),  End = TotalDuration },
        };

        private static readonly float EndCardStart = B(62);   // 46.56s, on the verse
        private const float FinalFadeStart = TotalDuration - 1.0f;

        // Finale robots are loaded in waves of 8 fuel (FuelWaves waves, one every WaveInterval game seconds)
        // under the opening flash while the intake agitates them down, then start firing at ShootStart.
        // A wave only fills slots that are empty, so the hopper's own capacity caps the load and nothing is
        // ever dropped on top of the pile (stacking balls higher is what spilled 5454's fuel onto the field).
        private const int FuelWaves = 4;              // + 8 built-in preloads (16, 3937) or a 5th wave (5454)
        private const float WaveInterval = 0.35f;     // the old, proven gap: the previous wave has dropped in
        private const float ShootStart = 1.6f;

        // Proven hopper drop columns (robot-local). 5454's columns sit a few cm forward of the original
        // 0.19 / 0.42 spots: the rear one put its top layer against the turret, where a ball wedged every take.
        private static readonly Vector3[] ObsidianColumns = { new Vector3(0.04f, 0.22f, 0.27f), new Vector3(0.04f, 0.22f, 0.42f) };
        private static readonly Vector3[] BombSquadColumns = { new Vector3(0f, 0.32f, 0.18f) };
        private static readonly Vector3[] BreakawayColumns = { new Vector3(0f, 0.32f, 0.34f) };

        // ---------------------------------------------------------------- field layout

        private static readonly Vector3 HubAim = new Vector3(3.53f, 1.35f, 0f);
        private static readonly Vector3 HeroSpot = new Vector3(5.60f, 0.02f, -0.90f);
        private const float HeroYaw = 90f; // facing +X, toward the hero cameras, hub behind

        private static readonly Vector3[] LineupSpots =
        {
            new Vector3(5.00f, 0.02f, 1.30f),   // 5454
            new Vector3(5.00f, 0.02f, 0.00f),   // 16
            new Vector3(5.00f, 0.02f, -1.30f),  // 3937
        };

        // ---------------------------------------------------------------- team look

        private struct TeamInfo
        {
            public int Number;
            public string Name;
            public Color Accent;
        }

        private static readonly TeamInfo Obsidian = new TeamInfo
        {
            Number = 5454, Name = "OBSIDIAN",
            Accent = new Color(0.72f, 0.60f, 1.00f)
        };

        private static readonly TeamInfo BombSquad = new TeamInfo
        {
            Number = 16, Name = "BOMB SQUAD",
            Accent = new Color(0.11f, 0.22f, 0.58f) // navy
        };

        private static readonly TeamInfo Breakaway = new TeamInfo
        {
            Number = 3937, Name = "BREAKAWAY",
            Accent = new Color(1.00f, 0.24f, 0.36f)
        };

        private static readonly Color MoSimBlue = new Color(0.00f, 0.42f, 1.00f);
        private static readonly Color MoSimRed = new Color(1.00f, 0.00f, 0.24f);

        // ---------------------------------------------------------------- robots

        private enum Script
        {
            Idle, Lineup, Hero, HeroClimbFlex, Drive, Climb, Finale, Pass
        }

        // A driving robot follows waypoints at a steady cruise speed. It only slows for the last waypoint of a
        // path that doesn't loop, and every path is longer than its shot, so nobody pulls up short on camera.
        private class DrivePlan
        {
            public Vector3[] Path;
            public bool Loop;
            public float Speed = 0.62f;     // stick magnitude (drive output ~ stick^2 x 4 m/s)
            public bool FaceTravel;         // turn to face where it is going (intake leading)
            public float Yaw = 270f;        // otherwise hold this heading
            public float Spin;              // >0: rotate continuously at this right-stick value while driving
            public float Swing;             // deg: heading sways this far either side of Yaw, slowly (a slight turn, not a spin)
            public float SwingPeriod = 3.4f;
            public int TurnBackFrom = int.MaxValue; // car-like runs: waypoint index where the free U-turn starts
            public float TurnBy;            // deg: turns this far from Yaw in step with progress from From to the end
            public Vector3 From;
            public bool IntakeAlways;
            public float IntakeBelowX = float.NegativeInfinity; // hold intake once the robot is past this x (3937 clears the trench first)
        }

        private class Actor
        {
            public string Name;
            public int Team;
            public float ShooterTop;
            public bool PrevDpadDown;
            public bool ClimbExtended, ClimbPullSent;
            public float ClimbStill;        // world y over the robot's top: guided shots start above it
            public Script Script;
            public GameObject Go;
            public RobotBase Robot;
            public Gamepad Pad;
            public GamepadState State;
            public bool PrevDpadUp;
            public float SpawnGameTime;
            public Vector3[] WaveColumns;
            public int WavesLeft;
            public int WavesDone;
            public float NextWaveAt;
            public bool Shooter;
            public float ShootAt = ShootStart;
            public Vector3 FeedLocal;
            public float FeedInterval;
            public float NextFeedAt;
            public DrivePlan Plan;
            public int PathIndex;
            public readonly List<GameObject> Fuel = new();
        }

        private struct FuelSnapshot
        {
            public Rigidbody Rb;
            public Vector3 Pos;
            public Quaternion Rot;
        }

        private struct Pending
        {
            public float At;
            public Action Run;
        }

        private readonly List<Actor> _actors = new();
        private readonly List<FuelSnapshot> _fuelSnapshots = new();
        private readonly List<Pending> _pending = new();
        private Transform _robotParent;

        // ---------------------------------------------------------------- clocks / state

        private float _gameClock;
        private int _shot = -1;
        private float _baseFixedDelta;
        private float _editDt;

        // ---------------------------------------------------------------- camera / post

        private Camera _cam;
        private CinemachineBrain _disabledBrain;
        private UniversalAdditionalCameraData _camData;
        private bool _camDataHadPost;
        private float _camOriginalFov;
        private bool _snapCamera;
        private Vector3 _camPos, _camPosVel, _look, _lookVel;

        private GameObject _volumeGo;
        private VolumeProfile _profile;
        private DepthOfField _dof;
        private Vignette _vignette;

        private GameObject _gameGui;
        private bool _gameGuiWasActive;
        private AudioSource _music;

        // ---------------------------------------------------------------- overlay

        private GameObject _uiRoot;
        private Image _fade;
        private Image _finalFade;
        private Image _flash;
        private RectTransform _barTop, _barBottom;

        private class Element
        {
            public RectTransform Rect;
            public CanvasGroup Group;
            public Vector2 Base;
            public float Delay;
            public float SlideX;
        }

        private class Card
        {
            public GameObject Root;
            public readonly List<Element> Elements = new();
        }

        private Card _nameCard;
        private TextMeshProUGUI _ncTag, _ncNumber, _ncName;
        private Image _ncBar;


        private Card _title;
        private TextMeshProUGUI _tiPresents, _tiMain, _tiSub;

        private Card _endCard;
        private Image _ecDim;
        private TextMeshProUGUI _ecTitle, _ecTeams, _ecCta;

        private readonly List<(float at, float peak, float decay)> _flashes = new()
        {
            (B(8), 1.00f, 0.38f),   // the drop
            (B(24), 0.55f, 0.22f),
            (B(32), 0.55f, 0.22f),
            (B(40), 1.00f, 0.45f),  // chorus: score + pass shot, hides its loading
            (B(46), 1.00f, 0.45f),  // finale, also hides the hopper top-up
            (EndCardStart, 0.45f, 0.30f),
        };

        // =====================================================================================

        private void Start()
        {
            _baseFixedDelta = Time.fixedDeltaTime;
            StartCoroutine(Run());
        }

        private IEnumerator Run()
        {
            var rsc = FindFirstObjectByType<RobotSpawnController>();
            while (rsc == null || !rsc.EditorInitialSpawnComplete)
            {
                yield return null;
                if (rsc == null) rsc = FindFirstObjectByType<RobotSpawnController>();
            }

            yield return new WaitForSeconds(0.5f);
            ForceTeleopEnabled();
            MuteMatchAudio();
            HideGameHud();

            foreach (var existing in FindObjectsByType<RobotBase>(FindObjectsSortMode.None))
            {
                if (existing == null) continue;
                existing.gameObject.SetActive(false);
                Destroy(existing.gameObject);
            }
            yield return null;

            SnapshotFieldFuel();
            _robotParent = rsc.transform;

            SetupCamera();
            SetupPost();
            BuildOverlay();
            SetupMusic();

            Elapsed = 0f;
            EnterShot(0);
            UpdateOverlay(0f);

            // Let the lineup settle on the carpet, then wait for the recorder so frame 0 is beat 0.
            yield return new WaitForSeconds(0.4f);
            IsReady = true;
            float waitStart = Time.realtimeSinceStartup;
            while (WaitForRecorder && !RecorderStarted && Time.realtimeSinceStartup - waitStart < 5f)
                yield return null;

            if (_music != null)
            {
                _music.time = Mathf.Min(MusicStart, Music.length - 1f);
                _music.Play();
            }
            _gameClock = 0f;
            foreach (var a in _actors) a.SpawnGameTime = 0f;

            while (Elapsed < TotalDuration)
            {
                // deltaTime is scaled by the timeScale that was set last frame; undo it for the edit clock.
                float scale = Time.timeScale > 0.0001f ? Time.timeScale : 1f;
                _editDt = Time.deltaTime / scale;
                Elapsed += _editDt;
                _gameClock += Time.deltaTime;

                UpdateShot();
                RunPending();
                UpdateTimeScale();
                UpdateActors();
                UpdateCamera();
                UpdateOverlay(Elapsed);
                UpdateMusic();
                yield return null;
            }

            foreach (var a in _actors)
            {
                a.State = default;
                if (a.Pad != null && a.Pad.added) InputSystem.QueueStateEvent(a.Pad, a.State);
            }
            RestoreTime();
            IsFinished = true;
        }

        // =====================================================================================
        // Shots

        private void UpdateShot()
        {
            int next = Shots.Length - 1;
            for (int i = 0; i < Shots.Length; i++)
            {
                if (Elapsed < Shots[i].End) { next = i; break; }
            }
            if (next != _shot) EnterShot(next);
        }

        private void EnterShot(int index)
        {
            RemoveStuckFuel();
            _shot = index;
            _snapCamera = true;
            var shot = Shots[index];

            switch (shot.Id)
            {
                case ShotId.Presents:
                    ResetFieldFuel();
                    DespawnAll();
                    Spawn(Obsidian.Number, ObsidianPrefab, LineupSpots[0], HeroYaw, Script.Lineup);
                    Spawn(BombSquad.Number, BombSquadPrefab, LineupSpots[1], HeroYaw, Script.Lineup);
                    Spawn(Breakaway.Number, BreakawayPrefab, LineupSpots[2], HeroYaw, Script.Lineup);
                    break;

                // ---- 5454 Obsidian
                case ShotId.HeroObsidian:
                    DespawnAll();
                    ResetFieldFuel();
                    Spawn(Obsidian.Number, ObsidianPrefab, HeroSpot, HeroYaw, Script.HeroClimbFlex);
                    break;
                case ShotId.IntakeObsidian:
                {
                    // curves in from the +z side toward the field's centre line, deep through the middle of the fuel
                    var f = FuelArea();
                    float e = f.extents.z;
                    SpawnDriver(Obsidian.Number, ObsidianPrefab, new Vector3(1.90f, 0.02f, f.center.z + 0.55f * e), 270f, new DrivePlan
                    {
                        Path = new[]
                        {
                            new Vector3(f.max.x + 0.30f, 0f, f.center.z + 0.40f * e),
                            new Vector3(-0.15f, 0f, f.center.z + 0.15f * e),       // the centre line
                            new Vector3(-0.55f, 0f, f.center.z - 0.10f * e),       // U-turn, just past it
                            new Vector3(0.40f, 0f, f.center.z - 0.35f * e),
                            new Vector3(2.40f, 0f, f.center.z - 0.35f * e),        // back home
                        },
                        Yaw = 270f, Swing = 9f, IntakeAlways = true, TurnBackFrom = 2,
                    });
                    break;
                }

                case ShotId.ClimbObsidian:
                {
                    DespawnAll();
                    FindRung();
                    var a = Spawn(Obsidian.Number, ObsidianPrefab, _climbStart, _climbYaw, Script.Climb);
                    a.Plan = new DrivePlan { Path = new[] { _climbSpot }, Yaw = _climbYaw, Speed = 0.42f };
                    a.PathIndex = 0;
                    break;
                }

                // ---- 16 Bomb Squad
                case ShotId.HeroBomb:
                    DespawnAll();
                    ResetFieldFuel();
                    Spawn(BombSquad.Number, BombSquadPrefab, HeroSpot, HeroYaw, Script.Hero);
                    break;
                case ShotId.IntakeBomb:
                {
                    // curves in from the -z side toward the centre line, deep through the middle of the fuel
                    var f = FuelArea();
                    float e = f.extents.z;
                    SpawnDriver(BombSquad.Number, BombSquadPrefab, new Vector3(1.90f, 0.02f, f.center.z - 0.50f * e), 270f, new DrivePlan
                    {
                        Path = new[]
                        {
                            new Vector3(f.max.x + 0.30f, 0f, f.center.z - 0.35f * e),
                            new Vector3(-0.15f, 0f, f.center.z - 0.10f * e),       // the centre line
                            new Vector3(-0.55f, 0f, f.center.z + 0.15f * e),       // U-turn, just past it
                            new Vector3(0.40f, 0f, f.center.z + 0.40f * e),
                            new Vector3(2.40f, 0f, f.center.z + 0.40f * e),        // back home
                        },
                        Yaw = 270f, Swing = 9f, IntakeAlways = true, TurnBackFrom = 2,
                    });
                    break;
                }

                // ---- 3937 Breakaway
                case ShotId.HeroBreakaway:
                    DespawnAll();
                    ResetFieldFuel();
                    Spawn(Breakaway.Number, BreakawayPrefab, HeroSpot, HeroYaw, Script.Hero);
                    break;
                case ShotId.TrenchBreakaway:
                {
                    // straight through the trench, then curving in toward the centre line, deep into the fuel
                    var f = FuelArea();
                    float e = f.extents.z;
                    SpawnDriver(Breakaway.Number, BreakawayPrefab, new Vector3(4.95f, 0.02f, -3.40f), 270f, new DrivePlan
                    {
                        Path = new[]
                        {
                            new Vector3(2.40f, 0f, -3.40f),
                            new Vector3(f.max.x + 0.20f, 0f, f.center.z - 0.60f * e),
                            new Vector3(-0.15f, 0f, f.center.z - 0.28f * e),       // the centre line
                            new Vector3(-0.55f, 0f, f.center.z - 0.55f * e),       // U-turn, just past it
                            new Vector3(0.40f, 0f, f.center.z - 0.80f * e),
                            new Vector3(2.40f, 0f, f.center.z - 0.80f * e),        // back home
                        },
                        TurnBackFrom = 3,
                        Yaw = 270f, Swing = 8f, Speed = 0.72f,
                        IntakeBelowX = 2.9f, // stowed under the trench, deployed as it comes out, before it reaches the fuel
                    });
                    break;
                }

                // ---- Finale: spawned on the cut, under a full white flash with time sped up so the
                // second hopper wave lands and settles before the flash clears.
                case ShotId.FinaleBehind:
                {
                    DespawnAll();
                    ResetFieldFuel();
                    var obs = Spawn(Obsidian.Number, ObsidianPrefab, new Vector3(5.35f, 0.02f, 1.45f), 270f, Script.Finale);
                    Load(obs, ObsidianColumns, FuelWaves + 1);
                    Load(Spawn(BombSquad.Number, BombSquadPrefab, new Vector3(5.85f, 0.02f, 0.00f), 90f, Script.Finale, keepPreloads: true), BombSquadColumns, FuelWaves);
                    var brk = Spawn(Breakaway.Number, BreakawayPrefab, new Vector3(5.35f, 0.02f, -1.45f), 270f, Script.Finale, keepPreloads: true);
                    Load(brk, BreakawayColumns, FuelWaves);
                    // shooting on the move: slow strafes back and forth, outward and back, once the shooting starts
                    // shooting on the move: once the shooting starts each spins while it drives out to a corner of
                    // the alliance zone, then parks there facing the hub and keeps shooting (the turrets track)
                    // one half turn (180 deg) spread over the drive, finished as it parks
                    obs.Plan = new DrivePlan { Path = new[] { ParkSpot(new Vector3(7.25f, 0f, 3.25f)) }, Speed = 0.62f,
                                               From = obs.Go.transform.position, Yaw = 270f, TurnBy = 180f };
                    brk.Plan = new DrivePlan { Path = new[] { ParkSpot(new Vector3(7.25f, 0f, -3.25f)) }, Speed = 0.62f,
                                               From = brk.Go.transform.position, Yaw = 270f, TurnBy = -180f };
                    break;
                }

                // ---- 5454 and 16 score while 3937 passes from the neutral zone (loaded under the flash)
                case ShotId.ScorePass:
                {
                    DespawnAll();
                    ResetFieldFuel();
                    Load(Spawn(Obsidian.Number, ObsidianPrefab, new Vector3(5.35f, 0.02f, 1.35f), 270f, Script.Finale), ObsidianColumns, FuelWaves + 1);
                    Load(Spawn(BombSquad.Number, BombSquadPrefab, new Vector3(5.85f, 0.02f, -0.15f), 90f, Script.Finale, keepPreloads: true), BombSquadColumns, FuelWaves);
                    // outside the alliance zone the robot's own code switches to passing at the closest pass target
                    Load(Spawn(Breakaway.Number, BreakawayPrefab, PassSpot, 270f, Script.Pass, keepPreloads: true), BreakawayColumns, FuelWaves + 1);
                    break;
                }
            }
        }

        private void Schedule(float editTime, Action run) => _pending.Add(new Pending { At = editTime, Run = run });

        // A corner parking spot that is clear: steps in from the corner toward the hub until a robot-sized box
        // over the carpet touches nothing fixed (walls, outpost, depot, tower).
        // Where the field's centre fuel lies (10th-90th percentile of the resting balls), measured from the scene
        // so the intake runs go through the thick of it.
        private Bounds? _fuelArea;

        private Bounds FuelArea()
        {
            if (_fuelArea.HasValue) return _fuelArea.Value;
            var xs = new List<float>();
            var zs = new List<float>();
            var parent = FuelParent();
            if (parent != null)
            {
                for (int i = 0; i < parent.childCount; i++)
                {
                    Vector3 q = parent.GetChild(i).position;
                    if (Mathf.Abs(q.x) > 3.2f || q.y > 0.4f) continue;
                    xs.Add(q.x);
                    zs.Add(q.z);
                }
            }
            Bounds b;
            if (xs.Count < 20)
            {
                b = new Bounds(new Vector3(0f, 0f, 0f), new Vector3(2.4f, 0.2f, 3.6f));
                Debug.LogWarning($"[ArkansasShowcase] Only {xs.Count} centre fuel found; using a default fuel area");
            }
            else
            {
                xs.Sort();
                zs.Sort();
                float P(List<float> l, float f) => l[Mathf.Clamp(Mathf.RoundToInt(f * (l.Count - 1)), 0, l.Count - 1)];
                var min = new Vector3(P(xs, 0.1f), 0f, P(zs, 0.1f));
                var max = new Vector3(P(xs, 0.9f), 0.2f, P(zs, 0.9f));
                b = new Bounds((min + max) * 0.5f, max - min);
                Debug.Log($"[ArkansasShowcase] Centre fuel ({xs.Count} balls): x {min.x:F2}..{max.x:F2}, z {min.z:F2}..{max.z:F2}");
            }
            _fuelArea = b;
            return b;
        }

        private Vector3 ParkSpot(Vector3 corner)
        {
            Vector3 inward = new Vector3(-0.6f, 0f, -Mathf.Sign(corner.z) * 0.8f).normalized;
            for (int i = 0; i < 16; i++)
            {
                Vector3 p = corner + inward * (0.1f * i);
                var hits = Physics.OverlapBox(new Vector3(p.x, 0.35f, p.z), new Vector3(0.50f, 0.25f, 0.50f), Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
                bool clear = true;
                foreach (var h in hits)
                {
                    if (h.attachedRigidbody != null && !h.attachedRigidbody.isKinematic) continue; // robots, fuel
                    clear = false;
                    break;
                }
                if (clear)
                {
                    Debug.Log($"[ArkansasShowcase] Park spot for corner {corner:F2}: {p:F2}");
                    return new Vector3(p.x, 0f, p.z);
                }
            }
            Debug.LogWarning($"[ArkansasShowcase] No clear park spot near {corner:F2}; using it anyway");
            return corner;
        }

        private Actor SpawnDriver(int team, GameObject prefab, Vector3 pos, float yaw, DrivePlan plan)
        {
            DespawnAll();
            var a = Spawn(team, prefab, pos, yaw, Script.Drive);
            a.Plan = plan;
            a.PathIndex = 0;
            return a;
        }

        private void RunPending()
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (Elapsed < _pending[i].At) continue;
                var p = _pending[i];
                _pending.RemoveAt(i);
                p.Run();
            }
        }

        private float ShotTime => Elapsed - Shots[_shot].Start;
        private float ShotU => Mathf.Clamp01(ShotTime / Mathf.Max(0.01f, Shots[_shot].Length));
        private ShotId CurrentId => Shots[_shot].Id;

        // =====================================================================================
        // Time (slow motion / warp)

        private void UpdateTimeScale()
        {
            float ts = 1f;
            float u = ShotU;
            switch (CurrentId)
            {
                case ShotId.FinaleSlow:
                    ts = SpeedRamp(u, 0.28f);
                    break;
                case ShotId.FinaleBehind:
                case ShotId.ScorePass:
                    if (ShotTime < 0.3f) ts = 6f; // 1.8 game seconds of loading, hidden under the white flash
                    break;
            }

            Time.timeScale = ts;
            // Shrink the physics step with slow motion so fuel stays smooth frame to frame; never grow it.
            Time.fixedDeltaTime = _baseFixedDelta * Mathf.Min(1f, ts);
        }

        private static float SpeedRamp(float u, float slow)
        {
            if (u < 0.14f) return Mathf.Lerp(1f, slow, Smooth(u / 0.14f));
            if (u > 0.86f) return Mathf.Lerp(slow, 1f, Smooth((u - 0.86f) / 0.14f));
            return slow;
        }

        private void RestoreTime()
        {
            Time.timeScale = 1f;
            if (_baseFixedDelta > 0f) Time.fixedDeltaTime = _baseFixedDelta;
        }

        // =====================================================================================
        // Robots

        private Actor Spawn(int team, GameObject prefab, Vector3 pos, float yawDeg, Script script, bool keepPreloads = false)
        {
            if (prefab == null)
            {
                Debug.LogError($"[ArkansasShowcase] Missing prefab for team {team}");
                return new Actor { Team = team, Script = script };
            }

            var pad = InputSystem.AddDevice<Gamepad>($"ShowcasePad_{team}_{_actors.Count}_{Time.frameCount}");
            var go = Instantiate(prefab, pos, Quaternion.Euler(0f, yawDeg, 0f), _robotParent);
            go.name = $"Showcase {team} {script}";

            var robot = go.GetComponent<RobotBase>();
            robot.TeamNumber = team;
            robot.SetAlliance(Alliance.Blue);
            robot.MoveSpeedMultiplier = 1f;
            robot.MoveSpeedExponent = 2f;
            robot.RotationSpeedMultiplier = 0.65f;
            robot.IsFieldCentric = false;
            robot.ThirdPersonCam = null;
            robot.DriverStationCam = null;
            robot.SetGameplayInputEnabled(true);

            var actor = new Actor
            {
                Name = go.name,
                Team = team,
                Script = script,
                Go = go,
                Robot = robot,
                Pad = pad,
                SpawnGameTime = _gameClock,
            };

            // Built-in preloads: detach to world space when keeping them (like RebuiltSpawnInitializer), else remove.
            if (robot is RebuiltRobotBase rebuilt && rebuilt.preloads != null)
            {
                foreach (var preload in rebuilt.preloads)
                {
                    if (preload == null) continue;
                    if (keepPreloads)
                    {
                        preload.transform.SetParent(FuelParent(), true);
                        var prb = preload.GetComponent<Rigidbody>();
                        if (prb != null)
                        {
                            prb.velocity = Vector3.zero;
                            prb.angularVelocity = Vector3.zero;
                        }
                        actor.Fuel.Add(preload);
                    }
                    else
                    {
                        preload.SetActive(false);
                        Destroy(preload);
                    }
                }
            }

            var pi = go.GetComponent<PlayerInput>();
            if (pi != null && pi.actions != null)
            {
                var user = pi.user;
                if (user.valid) user.UnpairDevices();
                InputUser.PerformPairingWithDevice(pad, pi.user);
                pi.actions.devices = new InputDevice[] { pad };
                pi.ActivateInput();
            }

            _actors.Add(actor);
            return actor;
        }

        private void DespawnActor(Actor a)
        {
            foreach (var f in a.Fuel)
            {
                if (f == null) continue;
                f.SetActive(false);
                Destroy(f);
            }
            a.Fuel.Clear();
            if (a.Go != null)
            {
                // Deactivate first: Destroy is deferred, and a robot spawned this frame on the same spot
                // would otherwise share a physics step with it.
                a.Go.SetActive(false);
                Destroy(a.Go);
            }
            if (a.Pad != null && a.Pad.added) InputSystem.RemoveDevice(a.Pad);
        }

        private void DespawnAll()
        {
            foreach (var a in _actors) DespawnActor(a);
            _actors.Clear();
            _pending.Clear();
        }

        private void Despawn(Script script)
        {
            for (int i = _actors.Count - 1; i >= 0; i--)
            {
                if (_actors[i].Script != script) continue;
                DespawnActor(_actors[i]);
                _actors.RemoveAt(i);
            }
        }

        private Actor Find(Script script)
        {
            foreach (var a in _actors)
                if (a.Script == script && a.Go != null) return a;
            return null;
        }

        // GamePieceController reads transform.parent every frame, so fuel must live under the field's
        // game-piece world (where RebuiltSpawnInitializer puts preloads), never at the scene root.
        private Transform _fuelParent;

        private Transform FuelParent()
        {
            if (_fuelParent != null) return _fuelParent;
            var preloadManager = FindFirstObjectByType<RebuiltFuelPreloadManager>();
            if (preloadManager != null && preloadManager.CenterFuelParent != null) _fuelParent = preloadManager.CenterFuelParent;
            else _fuelParent = GameObject.FindGameObjectWithTag("GamePieceWorld")?.transform;
            return _fuelParent;
        }

        // ---------------------------------------------------------------- finale shot guide
        // Fuel has no drag, so a launched ball flies a pure gravity arc. Once a ball clears the top of a finale
        // robot moving up fast, its velocity is replaced with the arc that drops it through the hub opening
        // (plus a little scatter so the stream doesn't look laser-straight). Each ball is guided once.

        private const float GuideMinUpSpeed = 1.5f;
        private const float GuideMinSpeed = 3.0f;
        private const float GuideRadius = 1.1f;      // horizontal distance from the robot centre
        private const float GuideApexAbove = 0.70f;  // apex height over the hub opening
        private const float GuideScatter = 0.10f;    // m, around the opening centre

        private readonly HashSet<int> _guided = new HashSet<int>();
        private Vector3? _hubTarget;

        private Vector3 HubTarget()
        {
            if (_hubTarget.HasValue) return _hubTarget.Value;
            Vector3 t = new Vector3(3.655f, 1.94f, 0f); // blue hub AutoAngleNode, as the shot mapper found it
            int layer = LayerMask.NameToLayer("AutoAngleNodes");
            foreach (var g in FindObjectsByType<GameObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (g.layer == layer && g.name.Equals("BlueHub", StringComparison.OrdinalIgnoreCase))
                {
                    t = g.transform.position;
                    break;
                }
            }
            _hubTarget = t;
            return t;
        }

        // ---------------------------------------------------------------- 5454 climb
        // A real climb with the robot's own climber. The tower's rungs stick out sideways from its uprights; 5454's
        // hook is an arch at the back of the robot, open front-to-back, so the robot lines up beside an upright with
        // the low rung running front-to-back over the hook, raises the climber, backs in so the rung slides into the
        // hook, then pulls in. The rung is found at runtime from the blue tower's colliders (logged), since it lives
        // inside nested prefabs.

        private static readonly Vector3 HookLocal = new Vector3(0.064f, 0f, -0.292f); // middle of the hook arch, robot-local
        private const float ClimbExtendAt = 0.10f;   // game seconds after the spawn: climber up
        private const float ClimbDriveAt = 0.75f;    // start backing in once it is up
        private const float ClimbPullLatest = 3.30f; // pull in by now even if it hasn't quite reached the spot
        private const float ClimbApproach = 0.32f;   // m it backs in along the rung (starts close to the upright)
        // the hook's opening, robot-local, with the climber down: between the plate under it and the top of the arch
        private const float HookFloorY = 0.434f, HookRoofY = 0.510f;
        private float _rungY = 0.686f;
        private static readonly Vector3 PassSpot = new Vector3(2.30f, 0.02f, -2.70f);

        private Vector3 _climbSpot = new Vector3(7.21f, 0.02f, 1.30f);
        private Vector3 _climbStart = new Vector3(7.21f, 0.02f, 2.05f);
        private float _climbYaw;
        private float _climbSide = 1f;   // +1: the rung segment on the +z side of its upright
        private bool _rungFound;

        private void FindRung()
        {
            if (_rungFound) return;
            Vector3 center = new Vector3(7.21f, 0.95f, 0.29f);
            foreach (var tower in FindObjectsByType<TowerClimbScoring>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (tower.Alliance != Alliance.Blue) continue;
                foreach (var bc in tower.GetComponentsInChildren<BoxCollider>(true))
                    if (bc.name == "ValidClimbBox") { center = bc.transform.TransformPoint(bc.center); break; }
            }

            // every solid collider in a box around the tower
            var hits = Physics.OverlapBox(new Vector3(center.x, 1.0f, center.z), new Vector3(1.0f, 1.0f, 1.8f), Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
            Bounds? rung = null;
            var uprights = new List<Bounds>();
            var log = new System.Text.StringBuilder();
            foreach (var h in hits)
            {
                if (h.attachedRigidbody != null && !h.attachedRigidbody.isKinematic) continue; // robots, fuel
                Bounds b = h.bounds;
                Vector3 sz = b.size;
                bool alongZ = sz.z > 0.18f && sz.x < 0.12f && sz.y < 0.12f;
                bool alongX = sz.x > 0.18f && sz.z < 0.12f && sz.y < 0.12f;
                bool vertical = sz.y > 1.0f && sz.x < 0.2f && sz.z < 0.2f;
                if (alongZ || alongX || vertical) log.Append($"\n  {h.name}: centre {b.center:F3} size {sz:F3}{(vertical ? " (upright)" : "")}");
                if (vertical) uprights.Add(b);
                // the low rung: the lowest horizontal bar between 0.45 and 1.0 m
                if (alongZ && b.center.y > 0.45f && b.center.y < 1.0f && (rung == null || b.center.y < rung.Value.center.y))
                    rung = b;
            }
            Debug.Log($"[ArkansasShowcase] Tower colliders near {center:F2}:{log}");

            if (rung == null)
            {
                Debug.LogWarning("[ArkansasShowcase] No rung found along Z near the blue tower; climbing from the fallback spot");
            }
            else
            {
                Bounds r = rung.Value;
                // outboard segments: past the outermost upright on each side
                float upMin = float.PositiveInfinity, upMax = float.NegativeInfinity;
                foreach (var u in uprights)
                {
                    if (Mathf.Abs(u.center.x - r.center.x) > 0.25f) continue;
                    upMin = Mathf.Min(upMin, u.min.z);
                    upMax = Mathf.Max(upMax, u.max.z);
                }
                if (float.IsInfinity(upMin)) { upMin = center.z - 0.35f; upMax = center.z + 0.35f; }
                float plus = r.max.z - upMax, minus = upMin - r.min.z;
                _climbSide = plus >= minus ? 1f : -1f;
                float uprightFace = _climbSide > 0f ? upMax : upMin;
                float tip = _climbSide > 0f ? r.max.z : r.min.z;

                // facing away from the upright (hook end toward it): local +Z = outward along the rung
                _climbYaw = _climbSide > 0f ? 0f : 180f;
                Quaternion q = Quaternion.Euler(0f, _climbYaw, 0f);
                // rear of the robot (bumper) a few cm off the upright, then check the hook still sits on the rung
                float rear = 0.45f;
                var foot = ObsidianPrefab != null ? ObsidianPrefab.GetComponent<BoxCollider>() : null;
                if (foot != null) rear = -(foot.center.z - foot.size.z * 0.5f) * Mathf.Abs(ObsidianPrefab.transform.localScale.z);
                Vector3 hookOff = q * HookLocal;
                // aim the hook at the middle of the stub past the upright; if the bumper meets the upright first,
                // the robot stops there (stall = arrived) with the hook already on the stub
                float hookZ = Mathf.Lerp(uprightFace, tip, 0.45f);
                float robotZ = hookZ - hookOff.z;
                _rungY = r.center.y;
                float robotX = r.center.x - hookOff.x;
                _climbSpot = new Vector3(robotX, 0.02f, robotZ);
                _climbStart = _climbSpot + new Vector3(0f, 0f, _climbSide * ClimbApproach);
                Debug.Log($"[ArkansasShowcase] Low rung centre {r.center:F3} size {r.size:F3}, uprights z {upMin:F2}..{upMax:F2}; " +
                          $"5454 backs in from {_climbStart:F2} to {_climbSpot:F2} (yaw {_climbYaw}), hook aimed at z {hookZ:F2} " +
                          $"(stub {uprightFace:F2}..{tip:F2}, foot rear {rear:F2} m)");
            }
            _rungFound = true;
        }

        // climber up, back in along the rung, then pull in once it is there (the real climber does the lifting)
        private static readonly System.Reflection.FieldInfo ClimberExtendField =
            typeof(Obsidian).GetField("climberExtendedDistance", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private (Vector2 stick, float rot, bool dpadDown) ClimbDrive(Actor a, float st)
        {
            Vector2 stick = Vector2.zero;
            float rot = 0f;
            bool arrived = false;
            var tr = a.Go.transform;

            // raise the climber just far enough that the rung sits in the middle of the hook's opening
            // (full travel puts the opening ~1 cm above the low rung, so it would hit the plate under the hook)
            if (!a.ClimbPullSent && a.Robot is Obsidian obs && ClimberExtendField != null)
            {
                float mid = tr.position.y + 0.5f * (HookFloorY + HookRoofY);
                float inches = Mathf.Clamp((_rungY - mid) / 0.0254f, 5f, 9.5f);
                ClimberExtendField.SetValue(obs, inches);
            }

            if (a.ClimbExtended && st >= ClimbDriveAt && !a.ClimbPullSent)
            {
                Vector3 local = tr.InverseTransformDirection(_climbSpot - tr.position);
                local.y = 0f;
                float speed = a.Go.GetComponent<Rigidbody>() is Rigidbody rb ? new Vector2(rb.velocity.x, rb.velocity.z).magnitude : 1f;
                // stalled against the upright (bumper on it): that's where it climbs from
                a.ClimbStill = st > ClimbDriveAt + 0.5f && speed < 0.03f ? a.ClimbStill + Time.deltaTime : 0f;
                arrived = Mathf.Abs(local.z) < 0.02f || a.ClimbStill > 0.25f || st >= ClimbPullLatest;
                if (!arrived)
                {
                    // straight back along the rung, steady, squaring up sideways as it goes
                    float back = Mathf.Sign(local.z) * Mathf.Clamp(Mathf.Abs(local.z) * 2.5f, 0.24f, 0.34f);
                    stick = new Vector2(Mathf.Clamp(local.x * 3f, -0.25f, 0.25f), back);
                    float yawErr = Mathf.DeltaAngle(tr.eulerAngles.y, _climbYaw);
                    rot = Mathf.Abs(yawErr) < 1f ? 0f : Mathf.Clamp(yawErr / 60f, -0.3f, 0.3f);
                }
            }
            // each press needs a released frame before it (the climber toggles on the press)
            bool press = false;
            if (!a.PrevDpadDown)
            {
                if (!a.ClimbExtended && st >= ClimbExtendAt) { a.ClimbExtended = true; press = true; }
                else if (arrived) { a.ClimbPullSent = true; press = true; }
            }
            return (stick, rot, press);
        }

        private void FixedUpdate()
        {
            if (_actors.Count == 0) return;
            bool finale = false;
            foreach (var a in _actors)
                if (a.Script == Script.Finale && a.Go != null) { finale = true; break; }
            if (!finale) { _guided.Clear(); return; }

            var parent = FuelParent();
            if (parent == null) return;
            Vector3 hub = HubTarget();
            float g = -Physics.gravity.y;

            for (int i = 0; i < parent.childCount; i++)
            {
                var ball = parent.GetChild(i);
                var rb = ball.GetComponent<Rigidbody>();
                if (rb == null || rb.isKinematic) continue;
                Vector3 v = rb.velocity;
                if (v.y < GuideMinUpSpeed || v.sqrMagnitude < GuideMinSpeed * GuideMinSpeed) continue;
                int id = ball.GetInstanceID();
                if (_guided.Contains(id)) continue;

                Vector3 p = rb.position;
                Actor from = null;
                foreach (var a in _actors)
                {
                    if (a.Script != Script.Finale || a.Go == null || a.ShooterTop <= 0f) continue;
                    Vector3 d = p - a.Go.transform.position;
                    d.y = 0f;
                    if (d.magnitude <= GuideRadius && p.y >= a.ShooterTop) { from = a; break; }
                }
                if (from == null) continue;

                _guided.Add(id);
                var rng = new System.Random(id);
                Vector3 target = hub + new Vector3((float)(rng.NextDouble() * 2 - 1) * GuideScatter, 0f, (float)(rng.NextDouble() * 2 - 1) * GuideScatter);
                float apex = Mathf.Max(target.y + GuideApexAbove, p.y + 0.4f);
                float vy = Mathf.Sqrt(2f * g * (apex - p.y));
                float tUp = vy / g;
                float tDown = Mathf.Sqrt(2f * Mathf.Max(0.01f, apex - target.y) / g);
                float tFlight = tUp + tDown;
                Vector3 flat = target - p;
                flat.y = 0f;
                rb.velocity = flat / tFlight + Vector3.up * vy;
            }
        }

        private readonly Collider[] _overlap = new Collider[16];

        // Only other fuel counts: the drop columns are proven clear of robot geometry, and hopper walls or
        // nets brushing the check must not stop a robot from loading.
        private bool SlotHasFuel(Vector3 pos)
        {
            int n = Physics.OverlapSphereNonAlloc(pos, 0.079f, _overlap, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
                if (_overlap[i] != null && _overlap[i].GetComponentInParent<RebuiltGamePieceController>() != null) return true;
            return false;
        }

        // Feed points copied from the shot mappers (Logs/*ShotMapper_Job.json): robot-local spots inside each
        // robot's feed path where the mapper drops one ball per interval so the rollers carry it into the shooter.
        // 16 has no mapper feed point; it is topped up from its proven hopper drop column instead.
        private static readonly Vector3 ObsidianFeed = new Vector3(-0.127f, 0.256f, -0.076f);   // kicker loop
        private static readonly Vector3 BreakawayFeed = new Vector3(0.05f, 0.28f, 0.10f);
        private static readonly Vector3 BombSquadFeed = new Vector3(0f, 0.32f, 0.18f);
        private const int MaxFuelPerRobot = 220;

        private static void ArmFeed(Actor a)
        {
            if (a.Team == Obsidian.Number) { a.FeedLocal = ObsidianFeed; a.FeedInterval = 0.20f; }
            else if (a.Team == Breakaway.Number) { a.FeedLocal = BreakawayFeed; a.FeedInterval = 0.24f; }
            else if (a.Team == BombSquad.Number) { a.FeedLocal = BombSquadFeed; a.FeedInterval = 0.11f; }
        }

        // While a robot is shooting, teleport fuel into its feed path at the mapper's cadence, lined up one at a
        // time. The spot sits inside the robot's mechanisms, so on camera it just looks like the hopper never runs dry.
        private void FeedShooter(Actor a, float st)
        {
            if (a.FeedInterval <= 0f || st < a.ShootAt || st < a.NextFeedAt) return;
            a.NextFeedAt = Mathf.Max(a.NextFeedAt + a.FeedInterval, st);
            if (FuelPrefab == null || a.Fuel.Count >= MaxFuelPerRobot) return;

            Vector3 pos = a.Go.transform.TransformPoint(a.FeedLocal);
            if (SlotHasFuel(pos)) return; // the robot's own feed already has a ball here
            var fuel = Instantiate(FuelPrefab, pos, Quaternion.identity, FuelParent());
            var rb = fuel.GetComponent<Rigidbody>();
            if (rb != null)
            {
                var body = a.Go.GetComponent<Rigidbody>();
                rb.velocity = body != null ? body.velocity : Vector3.zero; // a held ball moves with the robot
                rb.angularVelocity = Vector3.zero;
            }
            Physics.SyncTransforms();
            a.Fuel.Add(fuel);
        }

        private void Load(Actor a, Vector3[] columns, int waves)
        {
            a.Shooter = true;
            ArmFeed(a);
            if (a.Go != null)
            {
                float top = a.Go.transform.position.y;
                foreach (var r in a.Go.GetComponentsInChildren<Renderer>()) top = Mathf.Max(top, r.bounds.max.y);
                a.ShooterTop = top + 0.05f;
            }
            a.WaveColumns = columns;
            a.WavesLeft = waves;
            a.WavesDone = 0;
            a.NextWaveAt = 0f;
            a.NextFeedAt = a.ShootAt;
        }

        // A ball that sits in one spot of a robot's hopper (robot-local) for a while it is shooting is wedged.
        // Wedged balls are removed on the next cut, so nobody sees them vanish.
        private readonly Dictionary<GameObject, (Vector3 local, float still)> _fuelStill = new();

        private void TrackStill(Actor a)
        {
            if (!a.Shooter || a.Go == null) return;
            float dt = Time.deltaTime;
            foreach (var f in a.Fuel)
            {
                if (f == null || !f.activeInHierarchy) continue;
                Vector3 local = a.Go.transform.InverseTransformPoint(f.transform.position);
                if (_fuelStill.TryGetValue(f, out var prev) && (local - prev.local).sqrMagnitude < 0.0002f)
                    _fuelStill[f] = (prev.local, prev.still + dt);
                else
                    _fuelStill[f] = (local, 0f);
            }
        }

        private void RemoveStuckFuel()
        {
            foreach (var a in _actors)
            {
                if (!a.Shooter || a.Go == null || a.Team != Obsidian.Number) continue;
                if (_gameClock - a.SpawnGameTime < a.ShootAt + 0.5f) continue;
                for (int i = a.Fuel.Count - 1; i >= 0; i--)
                {
                    var f = a.Fuel[i];
                    if (f == null || !_fuelStill.TryGetValue(f, out var st)) continue;
                    // Only balls riding high on the robot: fuel resting on the hopper floor waits its turn.
                    if (st.still < 0.8f || st.local.y < 0.30f || st.local.magnitude > 0.8f) continue;
                    f.SetActive(false);
                    Destroy(f);
                    a.Fuel.RemoveAt(i);
                    _fuelStill.Remove(f);
                }
            }
        }

        private void FillHopper(Actor a, int count, Vector3 localOffset)
        {
            if (FuelPrefab == null || a?.Go == null) return;

            // 0.165m spacing (> 0.15m fuel diameter) in a 2x2xN grid so fuel never overlaps or pops.
            for (int i = 0; i < count; i++)
            {
                int col = i % 2;
                int row = (i / 2) % 2;
                int layer = i / 4;
                var jitter = new Vector3((col - 0.5f) * 0.165f, layer * 0.165f, (row - 0.5f) * 0.165f);
                Vector3 pos = a.Go.transform.TransformPoint(localOffset + jitter);
                if (SlotHasFuel(pos)) continue; // slot taken: the hopper is full here
                var fuel = Instantiate(FuelPrefab, pos, Quaternion.identity, FuelParent());
                Physics.SyncTransforms();
                var rb = fuel.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
                a.Fuel.Add(fuel);
            }
        }

        private void UpdateActors()
        {
            foreach (var a in _actors)
            {
                if (a.Go == null || !a.Go.activeInHierarchy) continue;
                float st = _gameClock - a.SpawnGameTime;

                if (a.WavesLeft > 0 && st >= a.NextWaveAt)
                {
                    FillHopper(a, 8, a.WaveColumns[a.WavesDone % a.WaveColumns.Length]);
                    a.WavesDone++;
                    a.WavesLeft--;
                    a.NextWaveAt += WaveInterval;
                }
                TrackStill(a);
                if (a.Shooter) FeedShooter(a, st);

                if (a.Robot != null) a.Robot.IsFieldCentric = false;
                Drive(a, st);
                InputSystem.QueueStateEvent(a.Pad, a.State);
            }
        }

        private void Drive(Actor a, float st)
        {
            bool intake = false, shoot = false, dpadUp = false, dpadDown = false, manual = false;
            Vector2 stick = Vector2.zero;
            float rot = 0f;

            switch (a.Script)
            {
                case Script.Lineup:
                    // Every intake drops together on the riser into the drop.
                    intake = Elapsed >= B(6.5f);
                    break;

                case Script.Hero:
                    intake = st >= 0.55f;
                    break;

                case Script.HeroClimbFlex:
                    intake = st >= 0.75f;
                    dpadUp = st >= 0.25f && st < 0.40f && !a.PrevDpadUp;
                    break;

                case Script.Drive:
                    (stick, rot, intake) = Cruise(a);
                    break;

                case Script.Climb:
                    (stick, rot, dpadDown) = ClimbDrive(a, st);
                    break;

                case Script.Finale:
                case Script.Pass:
                    intake = st < a.ShootAt;
                    shoot = st >= a.ShootAt;
                    if (shoot && a.Plan != null) (stick, rot, _) = Cruise(a);
                    // 5454 never passed its own aim / spin-up check here, so it fires in manual mode
                    // (which skips the check); the shot guide puts every ball in the hub regardless.
                    manual = shoot && a.Team == Obsidian.Number;
                    break;
            }

            a.PrevDpadUp = dpadUp;
            a.PrevDpadDown = dpadDown;
            uint buttons = dpadUp ? (1u << (int)GamepadButton.DpadUp) : 0u;
            if (dpadDown) buttons |= 1u << (int)GamepadButton.DpadDown;
            if (manual) buttons |= 1u << (int)GamepadButton.LeftShoulder;
            a.State = new GamepadState
            {
                leftStick = stick,
                rightStick = new Vector2(rot, 0f),
                leftTrigger = intake ? 1f : 0f,
                rightTrigger = shoot ? 1f : 0f,
                buttons = buttons
            };
        }

        private (Vector2 stick, float rot, bool intake) Cruise(Actor a)
        {
            var plan = a.Plan;
            Vector3 pos = a.Go.transform.position;
            bool intake = plan.IntakeAlways || pos.x < plan.IntakeBelowX;
            if (plan.Path == null || plan.Path.Length == 0) return (Vector2.zero, 0f, intake);

            Vector3 target = plan.Path[a.PathIndex];
            Vector3 delta = target - pos;
            delta.y = 0f;
            bool last = !plan.Loop && a.PathIndex == plan.Path.Length - 1;
            // a car-like robot can't stop on a point, so it counts a waypoint reached from further off
            if (!last && delta.magnitude < (plan.Swing > 0f ? 0.6f : 0.35f))
            {
                a.PathIndex = plan.Loop ? (a.PathIndex + 1) % plan.Path.Length : a.PathIndex + 1;
                target = plan.Path[a.PathIndex];
                delta = target - pos;
                delta.y = 0f;
            }

            if (plan.Swing > 0f)
            {
                // Drives like a car: always straight ahead (intake first), and the heading does the steering, so
                // the robot travels the way it is turned. Heading = toward the next waypoint, kept within 20 deg
                // of the plan's yaw (never turns round), plus a slow sway. No sway until it is out of the trench.
                // From waypoint TurnBackFrom on, the heading follows the waypoints freely: a U-turn back home.
                float toward = Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg;
                bool turningBack = a.PathIndex >= plan.TurnBackFrom;
                float heading = turningBack ? toward : plan.Yaw + Mathf.Clamp(Mathf.DeltaAngle(plan.Yaw, toward), -32f, 32f);
                float sway = !turningBack && (pos.x < plan.IntakeBelowX + 0.3f || float.IsNegativeInfinity(plan.IntakeBelowX)) ? 1f : 0f;
                heading += sway * plan.Swing * Mathf.Sin(2f * Mathf.PI * (_gameClock - a.SpawnGameTime) / plan.SwingPeriod);
                float err = Mathf.DeltaAngle(a.Go.transform.eulerAngles.y, heading);
                float cap = turningBack ? 0.55f : 0.3f;
                float turn = Mathf.Abs(err) < 0.5f ? 0f : Mathf.Clamp(err / 40f, -cap, cap);
                return (new Vector2(0f, plan.Speed), turn, intake);
            }

            Vector2 stick = Vector2.zero;
            float dist = delta.magnitude;
            if (dist > 0.02f)
            {
                float speed = last ? Mathf.Clamp(dist * 1.2f, 0.2f, plan.Speed) : plan.Speed;
                Vector3 local = a.Go.transform.InverseTransformDirection(delta / dist * speed);
                // DriveSwerve uses Atan2(vy, vx) with yaw 0 = +Z: leftStick.y drives local +Z, leftStick.x local +X.
                stick = new Vector2(Mathf.Clamp(local.x, -1f, 1f), Mathf.Clamp(local.z, -1f, 1f));
            }

            float rot;
            if (Mathf.Abs(plan.Spin) > 0f && !(last && dist < 0.25f))
            {
                rot = plan.Spin;   // spins while it travels; parked, it settles to plan.Yaw below
            }
            else
            {
                float yaw = plan.FaceTravel && dist > 0.1f ? Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg : plan.Yaw;
                if (plan.TurnBy != 0f)
                {
                    Vector3 span = plan.Path[plan.Path.Length - 1] - plan.From;
                    span.y = 0f;
                    float prog = span.magnitude > 0.01f ? Mathf.Clamp01(1f - dist / span.magnitude) : 1f;
                    yaw = plan.Yaw + plan.TurnBy * Smooth(Mathf.Clamp01(prog / 0.40f)); // a quick half turn early in the drive
                }
                if (plan.Swing > 0f)
                    yaw += plan.Swing * Mathf.Sin(2f * Mathf.PI * (_gameClock - a.SpawnGameTime) / plan.SwingPeriod);
                float yawErr = Mathf.DeltaAngle(a.Go.transform.eulerAngles.y, yaw);
                // gentle, capped turn rate: no overshoot wiggle
                // The Rotate binding inverts rightStick.x and DriveController negates it again, so +stick = +yaw.
                float cap = plan.Swing > 0f ? 0.3f : 1f;
                rot = Mathf.Abs(yawErr) < 1f ? 0f : Mathf.Clamp(yawErr / 45f, -cap, cap);
            }
            return (stick, rot, intake);
        }

        private Vector3 PosOf(Script script, Vector3 fallback)
        {
            var a = Find(script);
            return a != null ? a.Go.transform.position : fallback;
        }

        // =====================================================================================
        // Field / game state

        private void ForceTeleopEnabled()
        {
            var timer = FindFirstObjectByType<BaseTimerManager>();
            if (timer == null) return;
            var t = typeof(BaseTimerManager);
            t.GetProperty("CurrentGameState")?.SetValue(timer, GameState.Teleop);
            t.GetProperty("CurrentRobotState")?.SetValue(timer, RobotState.Enabled);
            timer.PauseTimer();
        }

        // The field's match cues (start bugle, teleop/endgame/end sounds, shift switch) are not part of the video.
        private void MuteMatchAudio()
        {
            foreach (var m in FindObjectsByType<MoSimCore.BaseClasses.GameManagement.AudioManagement.BaseAudioManager>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                foreach (var src in m.GetComponentsInChildren<AudioSource>(true))
                {
                    if (!src.mute) src.Stop();
                    src.mute = true;
                }
            }
        }

        private void HideGameHud()
        {
            _gameGui = GameObject.Find("GameGUI");
            if (_gameGui == null) return;
            _gameGuiWasActive = _gameGui.activeSelf;
            _gameGui.SetActive(false);
        }

        private void SnapshotFieldFuel()
        {
            _fuelSnapshots.Clear();
            foreach (var gp in FindObjectsByType<RebuiltGamePieceController>(FindObjectsSortMode.None))
            {
                var rb = gp.GetComponent<Rigidbody>();
                if (rb == null) continue;
                _fuelSnapshots.Add(new FuelSnapshot { Rb = rb, Pos = gp.transform.position, Rot = gp.transform.rotation });
            }
        }

        private void ResetFieldFuel()
        {
            foreach (var f in _fuelSnapshots)
            {
                if (f.Rb == null) continue;
                f.Rb.velocity = Vector3.zero;
                f.Rb.angularVelocity = Vector3.zero;
                f.Rb.position = f.Pos;
                f.Rb.rotation = f.Rot;
                f.Rb.transform.SetPositionAndRotation(f.Pos, f.Rot);
            }
            Physics.SyncTransforms();
        }

        // =====================================================================================
        // Camera

        private void SetupCamera()
        {
            var cam = GameObject.Find("BlueMainCamera")?.GetComponent<Camera>();
            if (cam == null) cam = Camera.main;
            if (cam == null) return;

            _disabledBrain = cam.GetComponent<CinemachineBrain>();
            if (_disabledBrain != null) _disabledBrain.enabled = false;
            cam.rect = new Rect(0f, 0f, 1f, 1f);
            _camOriginalFov = cam.fieldOfView;
            _camData = cam.GetUniversalAdditionalCameraData();
            if (_camData != null)
            {
                _camDataHadPost = _camData.renderPostProcessing;
                _camData.renderPostProcessing = true;
            }
            _cam = cam;
        }

        private struct CamShot
        {
            public Vector3 Pos;
            public Vector3 Look;
            public float Fov;
            public Vector3 Focus;     // depth-of-field subject
            public float Aperture;    // 0 = no depth of field
            public float FocalLength;
            public float Follow;      // 0 = locked to the move, >0 = smoothing time (edit seconds)
        }

        private void UpdateCamera()
        {
            if (_cam == null) return;

            var c = ComputeShot();
            if (_snapCamera)
            {
                _snapCamera = false;
                _camPos = c.Pos;
                _look = c.Look;
                _camPosVel = Vector3.zero;
                _lookVel = Vector3.zero;
            }
            else if (c.Follow > 0f && _editDt > 0f)
            {
                _camPos = Vector3.SmoothDamp(_camPos, c.Pos, ref _camPosVel, c.Follow, Mathf.Infinity, _editDt);
                _look = Vector3.SmoothDamp(_look, c.Look, ref _lookVel, c.Follow * 0.6f, Mathf.Infinity, _editDt);
            }
            else
            {
                _camPos = c.Pos;
                _look = c.Look;
            }

            // A touch of operator float so locked-off moves don't feel computer-perfect.
            float n = Elapsed * 0.55f;
            Vector3 drift = new Vector3(Mathf.PerlinNoise(n, 1.3f) - 0.5f, Mathf.PerlinNoise(2.1f, n) - 0.5f, Mathf.PerlinNoise(n, 4.7f) - 0.5f) * 0.03f;

            _cam.transform.position = _camPos + drift;
            Vector3 dir = _look - _cam.transform.position;
            if (dir.sqrMagnitude > 0.0001f)
            {
                float roll = (Mathf.PerlinNoise(n * 0.7f, 8.2f) - 0.5f) * 1.2f;
                _cam.transform.rotation = Quaternion.LookRotation(dir) * Quaternion.Euler(0f, 0f, roll);
            }
            _cam.fieldOfView = c.Fov;

            if (_dof != null)
            {
                bool on = c.Aperture > 0f;
                _dof.mode.value = on ? DepthOfFieldMode.Bokeh : DepthOfFieldMode.Off;
                if (on)
                {
                    _dof.focusDistance.value = Mathf.Max(0.2f, Vector3.Distance(_cam.transform.position, c.Focus));
                    _dof.aperture.value = c.Aperture;
                    _dof.focalLength.value = c.FocalLength;
                }
            }

            if (_vignette != null)
            {
                bool cold = Elapsed < B(8);
                _vignette.intensity.overrideState = cold || Elapsed >= EndCardStart;
                _vignette.intensity.value = cold ? Mathf.Lerp(0.55f, 0.38f, Mathf.InverseLerp(B(1), B(8), Elapsed)) : 0.42f;
            }
        }

        private static Vector3 Orbit(Vector3 center, float radius, float height, float angleDeg)
        {
            float r = angleDeg * Mathf.Deg2Rad;
            return center + new Vector3(Mathf.Cos(r) * radius, height, Mathf.Sin(r) * radius);
        }

        private CamShot ComputeShot()
        {
            float u = ShotU;
            float s = Smooth(u);
            var c = new CamShot { Fov = 42f, FocalLength = 50f, Aperture = 0f, Follow = 0f };

            switch (CurrentId)
            {
                case ShotId.Presents:
                case ShotId.ColdDolly:
                {
                    // Low, slow slide past the noses of the lineup. Heavy depth of field, mostly shadow.
                    float uu = CurrentId == ShotId.Presents ? 0f : Mathf.Lerp(0f, 1f, u);
                    float z = Mathf.Lerp(-2.25f, 0.85f, uu);
                    c.Pos = new Vector3(6.15f, 0.30f, z);
                    c.Look = new Vector3(5.00f, 0.32f, z + 0.55f);
                    c.Fov = 30f;
                    c.Focus = new Vector3(5.40f, 0.30f, z + 0.55f);
                    c.Aperture = 1.8f;
                    c.FocalLength = 70f;
                    break;
                }

                case ShotId.ColdPush:
                    c.Pos = Vector3.Lerp(new Vector3(7.25f, 0.34f, 0.05f), new Vector3(6.35f, 0.40f, 0.02f), s);
                    c.Look = new Vector3(5.00f, 0.42f, 0f);
                    c.Fov = 36f;
                    c.Focus = LineupSpots[1];
                    c.Aperture = 2.4f;
                    c.FocalLength = 60f;
                    break;

                case ShotId.Title:
                    c.Pos = Vector3.Lerp(new Vector3(7.30f, 0.24f, -2.05f), new Vector3(6.95f, 0.30f, -1.55f), s);
                    c.Look = Vector3.Lerp(new Vector3(4.85f, 0.62f, 0.10f), new Vector3(4.90f, 0.55f, 0.05f), s);
                    c.Fov = Mathf.Lerp(42f, 38f, s);
                    c.Focus = LineupSpots[1];
                    c.Aperture = 4f;
                    c.FocalLength = 50f;
                    break;

                // ---------------------------------------------------- hero orbits (hub + logo behind)
                case ShotId.HeroObsidian:
                {
                    Vector3 center = PosOf(Script.HeroClimbFlex, HeroSpot) + Vector3.up * 0.38f;
                    c.Pos = Orbit(center, 2.05f, -0.18f, Mathf.Lerp(-38f, 18f, s));
                    c.Look = center + Vector3.up * 0.05f;
                    c.Fov = 34f;
                    c.Focus = center;
                    c.Aperture = 2.2f;
                    c.FocalLength = 65f;
                    break;
                }
                case ShotId.HeroBomb:
                {
                    Vector3 center = PosOf(Script.Hero, HeroSpot) + Vector3.up * 0.35f;
                    c.Pos = Orbit(center, Mathf.Lerp(2.4f, 2.0f, s), Mathf.Lerp(0.95f, -0.12f, s), Mathf.Lerp(28f, -22f, s));
                    c.Look = center;
                    c.Fov = 34f;
                    c.Focus = center;
                    c.Aperture = 2.2f;
                    c.FocalLength = 65f;
                    break;
                }
                case ShotId.HeroBreakaway:
                {
                    Vector3 center = PosOf(Script.Hero, HeroSpot) + Vector3.up * 0.38f;
                    c.Pos = Orbit(center, Mathf.Lerp(2.7f, 1.85f, s), Mathf.Lerp(0.05f, 0.22f, s), Mathf.Lerp(-12f, -48f, s));
                    c.Look = center + Vector3.up * 0.06f;
                    c.Fov = 34f;
                    c.Focus = center;
                    c.Aperture = 2.2f;
                    c.FocalLength = 65f;
                    break;
                }

                // ---------------------------------------------------- 5454 climb: low, from the side, slow push in
                case ShotId.ClimbObsidian:
                {
                    // from the field side, square to the rung: the hook rides up, the rung slides in, the robot lifts
                    Vector3 p = PosOf(Script.Climb, _climbSpot);
                    Vector3 hook = new Vector3(p.x, 0f, _climbSpot.z) + new Vector3(0f, 0f, -_climbSide * 0.29f);
                    c.Pos = hook + new Vector3(Mathf.Lerp(-2.05f, -1.70f, s), Mathf.Lerp(0.42f, 0.62f, s), _climbSide * Mathf.Lerp(0.95f, 0.70f, s));
                    c.Look = new Vector3(hook.x, p.y + 0.55f, Mathf.Lerp(p.z, hook.z, 0.6f));
                    c.Fov = 38f;
                    c.Focus = hook + Vector3.up * 0.6f;
                    c.Aperture = 3.5f;
                    c.FocalLength = 55f;
                    c.Follow = 0.15f;
                    break;
                }

                // ---------------------------------------------------- score + pass: from the blue corner, high
                case ShotId.ScorePass:
                    c.Pos = Vector3.Lerp(new Vector3(7.75f, 1.95f, 2.70f), new Vector3(7.70f, 1.80f, 1.70f), s);
                    c.Look = Vector3.Lerp(new Vector3(3.60f, 1.05f, -1.00f), new Vector3(3.30f, 1.00f, -1.40f), s);
                    c.Fov = 54f;
                    c.Focus = new Vector3(4.6f, 0.8f, -0.4f);
                    c.Aperture = 0f;
                    c.FocalLength = 35f;
                    c.Follow = 0f;
                    break;

                // ---------------------------------------------------- intakes: tracking alongside
                case ShotId.IntakeObsidian:
                {
                    Vector3 p = PosOf(Script.Drive, new Vector3(1f, 0f, 1.45f));
                    c.Pos = p + new Vector3(-1.35f, 0.62f, 1.85f);
                    c.Look = p + new Vector3(-0.30f, 0.28f, 0f);
                    c.Fov = 40f;
                    c.Focus = p;
                    c.Aperture = 5.6f;
                    c.FocalLength = 45f;
                    c.Follow = 0.22f;
                    break;
                }
                case ShotId.IntakeBomb:
                {
                    Vector3 p = PosOf(Script.Drive, new Vector3(0.8f, 0f, 0f));
                    c.Pos = p + new Vector3(-1.45f, 0.50f, -1.75f);
                    c.Look = p + new Vector3(-0.30f, 0.28f, 0f);
                    c.Fov = 40f;
                    c.Focus = p;
                    c.Aperture = 5.6f;
                    c.FocalLength = 45f;
                    c.Follow = 0.22f;
                    break;
                }
                case ShotId.TrenchBreakaway:
                {
                    // Locked low at the trench exit; the robot comes through at us, then we pan with it into the fuel.
                    Vector3 p = PosOf(Script.Drive, new Vector3(3f, 0f, -3.4f));
                    c.Pos = Vector3.Lerp(new Vector3(1.55f, 0.40f, -3.95f), new Vector3(0.95f, 0.55f, -3.85f), s);
                    c.Look = p + new Vector3(0f, 0.30f, 0f);
                    c.Fov = Mathf.Lerp(34f, 46f, s);
                    c.Focus = p;
                    c.Aperture = 4f;
                    c.FocalLength = 50f;
                    c.Follow = 0.18f;
                    break;
                }

                // ---------------------------------------------------- finale
                case ShotId.FinaleBehind:
                    c.Pos = Vector3.Lerp(new Vector3(7.75f, 1.20f, -1.95f), new Vector3(7.75f, 1.45f, 1.55f), s);
                    c.Look = Vector3.Lerp(new Vector3(4.20f, 1.00f, -0.45f), new Vector3(4.20f, 1.05f, 0.40f), s);
                    c.Fov = 50f;
                    break;

                case ShotId.FinaleSlow:
                    c.Pos = Vector3.Lerp(new Vector3(4.80f, 2.30f, -1.80f), new Vector3(4.66f, 2.42f, -1.48f), s);
                    c.Look = new Vector3(3.60f, 1.45f, -0.05f);
                    c.Fov = 46f;
                    break;

                case ShotId.FinaleCrane:
                {
                    float uc = Smooth(Mathf.Clamp01(ShotTime / 9f));
                    c.Pos = Vector3.Lerp(new Vector3(6.90f, 1.55f, -3.90f), new Vector3(7.45f, 4.60f, -5.70f), uc);
                    c.Look = Vector3.Lerp(new Vector3(5.00f, 0.70f, 0.00f), new Vector3(4.40f, 0.90f, 0.10f), uc);
                    c.Fov = 46f;
                    break;
                }
            }

            return c;
        }

        // =====================================================================================
        // Post processing

        private void SetupPost()
        {
            _volumeGo = new GameObject("ShowcaseVolume");
            var vol = _volumeGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 100f;
            _profile = ScriptableObject.CreateInstance<VolumeProfile>();
            vol.sharedProfile = _profile;

            _dof = _profile.Add<DepthOfField>(false);
            _dof.mode.overrideState = true;
            _dof.mode.value = DepthOfFieldMode.Off;
            _dof.focusDistance.overrideState = true;
            _dof.aperture.overrideState = true;
            _dof.focalLength.overrideState = true;
            _dof.bladeCount.overrideState = true;
            _dof.bladeCount.value = 7;
            _dof.highQualitySampling.overrideState = true;
            _dof.highQualitySampling.value = true;

            _vignette = _profile.Add<Vignette>(false);
            _vignette.intensity.overrideState = false;
            _vignette.smoothness.overrideState = true;
            _vignette.smoothness.value = 0.45f;
        }

        // =====================================================================================
        // Music

        private void SetupMusic()
        {
            if (Music == null) return;
            _music = gameObject.AddComponent<AudioSource>();
            _music.clip = Music;
            _music.loop = false;
            _music.playOnAwake = false;
            _music.spatialBlend = 0f;
            _music.ignoreListenerPause = true;
            _music.priority = 0;
            _music.volume = MusicVolume;
        }

        private void UpdateMusic()
        {
            if (Time.frameCount % 30 == 0) MuteMatchAudio(); // in case the game re-arms a cue mid-video
            if (_music == null) return;
            // eases in (the song starts mid-verse) and fades out under the end card
            _music.volume = MusicVolume * (1f - Mathf.InverseLerp(EndCardStart + 3.0f, TotalDuration, Elapsed));
        }

        // =====================================================================================
        // Overlay

        private void BuildOverlay()
        {
            _uiRoot = new GameObject("ShowcaseOverlay");
            var canvas = _uiRoot.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 500;
            var scaler = _uiRoot.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            var root = _uiRoot.transform;

            _fade = FullScreen(root, "Fade", Color.black);

            _barTop = Bar(root, "LetterboxTop", top: true);
            _barBottom = Bar(root, "LetterboxBottom", top: false);

            BuildTitle(root);
            BuildNameCard(root);
            BuildEndCard(root);

            _flash = FullScreen(root, "Flash", Color.white);
            _finalFade = FullScreen(root, "FinalFade", Color.black);
        }

        private static Image FullScreen(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            var img = go.AddComponent<Image>();
            img.color = new Color(color.r, color.g, color.b, 0f);
            img.raycastTarget = false;
            return img;
        }

        private static RectTransform Bar(Transform parent, string name, bool top)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = new Vector2(0f, top ? 1f : 0f);
            rt.anchorMax = new Vector2(1f, top ? 1f : 0f);
            rt.pivot = new Vector2(0.5f, top ? 1f : 0f);
            rt.sizeDelta = new Vector2(0f, 0f);
            rt.anchoredPosition = Vector2.zero;
            var img = go.AddComponent<Image>();
            img.color = Color.black;
            img.raycastTarget = false;
            return rt;
        }

        private Card NewCard(Transform parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            go.SetActive(false);
            return new Card { Root = go };
        }

        private Element AddElement(Card card, GameObject go, Vector2 anchor, Vector2 pivot, Vector2 pos, Vector2 size, float delay, float slideX)
        {
            go.transform.SetParent(card.Root.transform, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = anchor;
            rt.anchorMax = anchor;
            rt.pivot = pivot;
            rt.sizeDelta = size;
            rt.anchoredPosition = pos;
            var el = new Element { Rect = rt, Group = go.AddComponent<CanvasGroup>(), Base = pos, Delay = delay, SlideX = slideX };
            card.Elements.Add(el);
            return el;
        }

        private TextMeshProUGUI MakeText(string name, float size, Color color, TextAlignmentOptions align, float spacing = 0f, bool shadow = true)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var t = go.AddComponent<TextMeshProUGUI>();
            if (Font != null) t.font = Font;
            t.fontSize = size;
            t.color = color;
            t.alignment = align;
            t.characterSpacing = spacing;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Overflow;
            t.raycastTarget = false;
            if (shadow)
            {
                // fontMaterial makes a per-text instance, so the font asset's shared material is untouched.
                var mat = t.fontMaterial;
                mat.EnableKeyword("UNDERLAY_ON");
                mat.SetColor("_UnderlayColor", new Color(0f, 0f, 0f, 0.65f));
                mat.SetFloat("_UnderlayOffsetX", 0.35f);
                mat.SetFloat("_UnderlayOffsetY", -0.35f);
                mat.SetFloat("_UnderlaySoftness", 0.45f);
            }
            return t;
        }

        private static GameObject MakeImage(string name, Color color, out Image img)
        {
            var go = new GameObject(name, typeof(RectTransform));
            img = go.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return go;
        }

        private void BuildTitle(Transform root)
        {
            _title = NewCard(root, "TitleCard");
            var center = new Vector2(0.5f, 0.5f);

            _tiPresents = MakeText("Presents", 34f, new Color(1f, 1f, 1f, 0.85f), TextAlignmentOptions.Center, 30f, shadow: false);
            _tiPresents.text = "5454  PRESENTS";
            AddElement(_title, _tiPresents.gameObject, center, center, new Vector2(0f, 0f), new Vector2(1400f, 80f), 0f, 0f);

            _tiMain = MakeText("Main", 190f, Color.white, TextAlignmentOptions.Center, 10f);
            _tiMain.text = "ARKANSAS";
            AddElement(_title, _tiMain.gameObject, center, center, new Vector2(0f, 40f), new Vector2(1800f, 230f), 0f, 0f);

            _tiSub = MakeText("Sub", 58f, MoSimRed, TextAlignmentOptions.Center, 42f);
            _tiSub.text = "MODPACK";
            AddElement(_title, _tiSub.gameObject, center, center, new Vector2(0f, -95f), new Vector2(1400f, 90f), 0.18f, 0f);
        }

        private void BuildNameCard(Transform root)
        {
            _nameCard = NewCard(root, "NameCard");
            var bl = Vector2.zero;
            const float x = 130f;

            _ncTag = MakeText("Tag", 30f, Color.white, TextAlignmentOptions.BottomLeft, 14f);
            _ncTag.text = "ARKANSAS MODPACK";
            AddElement(_nameCard, _ncTag.gameObject, bl, bl, new Vector2(x + 6f, 470f), new Vector2(900f, 44f), 0.00f, -70f);

            _ncNumber = MakeText("Number", 230f, Color.white, TextAlignmentOptions.BottomLeft, -2f);
            AddElement(_nameCard, _ncNumber.gameObject, bl, bl, new Vector2(x, 250f), new Vector2(1200f, 240f), 0.05f, -110f);

            _ncName = MakeText("Name", 92f, Color.white, TextAlignmentOptions.BottomLeft, 6f);
            AddElement(_nameCard, _ncName.gameObject, bl, bl, new Vector2(x + 8f, 168f), new Vector2(1200f, 110f), 0.12f, -90f);

            var bar = MakeImage("Bar", Color.white, out _ncBar);
            AddElement(_nameCard, bar, bl, bl, new Vector2(x + 10f, 150f), new Vector2(0f, 9f), 0.16f, 0f);
        }


        private void BuildEndCard(Transform root)
        {
            _endCard = NewCard(root, "EndCard");
            var center = new Vector2(0.5f, 0.5f);

            var dim = FullScreen(_endCard.Root.transform, "Dim", Color.black);
            _ecDim = dim;

            if (LogoSprite != null)
            {
                var logo = MakeImage("Logo", Color.white, out var logoImg);
                logoImg.sprite = LogoSprite;
                logoImg.preserveAspect = true;
                AddElement(_endCard, logo, center, center, new Vector2(0f, 250f), new Vector2(560f, 290f), 0f, 0f);
            }

            _ecTitle = MakeText("Title", 150f, Color.white, TextAlignmentOptions.Center, 8f);
            _ecTitle.text = "ARKANSAS MODPACK";
            AddElement(_endCard, _ecTitle.gameObject, center, center, new Vector2(0f, 20f), new Vector2(1900f, 180f), 0.12f, 0f);

            _ecTeams = MakeText("Teams", 42f, Color.white, TextAlignmentOptions.Center, 10f);
            _ecTeams.text =
                $"<color=#{ColorUtility.ToHtmlStringRGB(Obsidian.Accent)}>5454 OBSIDIAN</color>     " +
                $"<color=#{ColorUtility.ToHtmlStringRGB(BombSquad.Accent)}>16 BOMB SQUAD</color>     " +
                $"<color=#{ColorUtility.ToHtmlStringRGB(Breakaway.Accent)}>3937 BREAKAWAY</color>";
            AddElement(_endCard, _ecTeams.gameObject, center, center, new Vector2(0f, -95f), new Vector2(1800f, 60f), 0.3f, 0f);

            _ecCta = MakeText("Cta", 40f, new Color(1f, 1f, 1f, 0.92f), TextAlignmentOptions.Center, 18f);
            _ecCta.text = "AVAILABLE NOW ON THE STEAM WORKSHOP";
            AddElement(_endCard, _ecCta.gameObject, center, center, new Vector2(0f, -205f), new Vector2(1800f, 60f), 0.5f, 0f);
        }

        // Animates every element of a card in (staggered slide + fade) at `inAt` and out at `outAt`.
        private static void Animate(Card card, float t, float inAt, float outAt, float inDur = 0.38f, float outDur = 0.26f)
        {
            bool visible = t >= inAt && t <= outAt;
            if (card.Root.activeSelf != visible) card.Root.SetActive(visible);
            if (!visible) return;

            float lt = t - inAt;
            foreach (var el in card.Elements)
            {
                float a = EaseOutCubic(Mathf.Clamp01((lt - el.Delay) / inDur));
                float o = Mathf.Clamp01((outAt - t) / outDur);
                float x = el.Base.x + el.SlideX * (1f - a) + el.SlideX * 0.6f * (1f - o);
                el.Rect.anchoredPosition = new Vector2(x, el.Base.y);
                el.Group.alpha = a * o;
            }
        }

        private void ShowNameCard(TeamInfo team, float t, float inAt, float outAt)
        {
            _ncNumber.text = team.Number.ToString();
            _ncName.text = team.Name;
            _ncName.color = team.Accent;
            _ncTag.color = team.Accent;
            _ncBar.color = team.Accent;
            Animate(_nameCard, t, inAt, outAt);

            // The accent rule draws itself out under the name.
            var bar = _nameCard.Elements[3];
            float grow = EaseOutCubic(Mathf.Clamp01((t - inAt - bar.Delay) / 0.5f));
            bar.Rect.sizeDelta = new Vector2(Mathf.Lerp(0f, 760f, grow), 9f);
            bar.Group.alpha = Mathf.Clamp01((outAt - t) / 0.26f);
        }


        private void UpdateOverlay(float t)
        {
            if (_uiRoot == null) return;
            var shot = Shots[Mathf.Max(0, _shot)];

            // Letterbox: wide and cinematic for the cold open and end card, opened up for the action.
            float coldBars = 138f, actionBars = 62f;
            float bars = t < B(8) ? coldBars
                : t < EndCardStart ? Mathf.Lerp(coldBars, actionBars, EaseOutCubic(Mathf.Clamp01((t - B(8)) / 0.5f)))
                : Mathf.Lerp(actionBars, coldBars, EaseOutCubic(Mathf.Clamp01((t - EndCardStart) / 0.8f)));
            _barTop.sizeDelta = new Vector2(0f, bars);
            _barBottom.sizeDelta = new Vector2(0f, bars);

            // Fade: opens on black and fades in through the cold open.
            float fade = t < B(8) ? Mathf.Lerp(1f, 0f, Smooth(Mathf.InverseLerp(0.15f, B(3), t))) : 0f;
            SetAlpha(_fade, fade);

            SetAlpha(_finalFade, Mathf.Clamp01((t - FinalFadeStart) / (TotalDuration - FinalFadeStart - 0.05f)));

            float flash = 0f;
            foreach (var (at, peak, decay) in _flashes)
            {
                if (t < at) continue;
                float hold = at == B(40) || at == B(46) ? 0.3f : 0.02f;
                flash = Mathf.Max(flash, peak * (1f - Mathf.Clamp01((t - at - hold) / decay)));
            }
            SetAlpha(_flash, flash);

            // Title sequence
            bool titleOn = t >= 0.35f && t < B(8);
            if (_title.Root.activeSelf != titleOn) _title.Root.SetActive(titleOn);
            if (titleOn)
            {
                _title.Elements[0].Group.alpha = 0f; // no opening text: the video just fades in

                float main = EaseOutCubic(Mathf.Clamp01((t - B(5)) / 0.9f));
                float mainOut = Mathf.Clamp01((B(8) - 0.05f - t) / 0.12f);
                _title.Elements[1].Group.alpha = main * mainOut;
                _tiMain.characterSpacing = Mathf.Lerp(70f, 10f, main);
                _title.Elements[1].Rect.localScale = Vector3.one * Mathf.Lerp(1.08f, 1f, main) * Mathf.Lerp(1f, 1.04f, Mathf.InverseLerp(B(6.5f), B(8), t));

                float sub = EaseOutCubic(Mathf.Clamp01((t - B(5) - 0.45f) / 0.7f));
                _title.Elements[2].Group.alpha = sub * mainOut;
                _tiSub.characterSpacing = Mathf.Lerp(80f, 42f, sub);
            }

            // Name cards on the hero orbits
            switch (shot.Id)
            {
                case ShotId.HeroObsidian: ShowNameCard(Obsidian, t, shot.Start + 0.12f, shot.End - 0.15f); break;
                case ShotId.HeroBomb: ShowNameCard(BombSquad, t, shot.Start + 0.12f, shot.End - 0.15f); break;
                case ShotId.HeroBreakaway: ShowNameCard(Breakaway, t, shot.Start + 0.12f, shot.End - 0.15f); break;
                default: if (_nameCard.Root.activeSelf) _nameCard.Root.SetActive(false); break;
            }


            // End card
            bool endOn = t >= EndCardStart;
            if (_endCard.Root.activeSelf != endOn) _endCard.Root.SetActive(endOn);
            if (endOn)
            {
                float lt = t - EndCardStart;
                SetAlpha(_ecDim, Mathf.Lerp(0f, 0.6f, Smooth(Mathf.Clamp01(lt / 1.0f))));
                foreach (var el in _endCard.Elements)
                {
                    float a = EaseOutCubic(Mathf.Clamp01((lt - el.Delay) / 0.7f));
                    el.Group.alpha = a;
                    el.Rect.localScale = Vector3.one * Mathf.Lerp(1.06f, 1f, a);
                }
                _ecTitle.characterSpacing = Mathf.Lerp(40f, 8f, EaseOutCubic(Mathf.Clamp01((lt - 0.12f) / 0.9f)));
            }
        }

        private static void SetAlpha(Graphic g, float a)
        {
            var c = g.color;
            c.a = a;
            g.color = c;
        }

        // =====================================================================================

        private static float Smooth(float u)
        {
            u = Mathf.Clamp01(u);
            return u * u * (3f - 2f * u);
        }

        private static float EaseOutCubic(float u)
        {
            u = 1f - Mathf.Clamp01(u);
            return 1f - u * u * u;
        }

        private void OnDestroy()
        {
            RestoreTime();
            if (_disabledBrain != null) _disabledBrain.enabled = true;
            if (_cam != null) _cam.fieldOfView = _camOriginalFov;
            if (_camData != null) _camData.renderPostProcessing = _camDataHadPost;
            if (_gameGui != null) _gameGui.SetActive(_gameGuiWasActive);
            if (_uiRoot != null) Destroy(_uiRoot);
            if (_volumeGo != null) Destroy(_volumeGo);
            if (_profile != null) Destroy(_profile);
            DespawnAll();
        }
    }
}
