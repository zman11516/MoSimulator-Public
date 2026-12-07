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
    /// Robots that score open their shot with a full hopper: each is spawned and loaded a few seconds earlier,
    /// hidden in the red alliance zone, then moved with its fuel to its spot on the cut (see Stage / Deploy).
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

        /// <summary>Which edit to play: each is cut to its own track.</summary>
        public enum Soundtrack { ThisIsNew, VivaldiWinter }
        public Soundtrack Track = Soundtrack.ThisIsNew;

        /// <summary>When true, the timeline holds on its first (black) frame until <see cref="RecorderStarted"/> is set.</summary>
        public bool WaitForRecorder = true;
        public bool RecorderStarted;

        // ---------------------------------------------------------------- driven takes
        // Record: the whole video (robots replay any takes there are, scripts drive the rest).
        // DriveTake: one segment, with a pre-roll and countdown; TakeTeam's robot is driven live from a real
        //   controller and the drive is recorded (CompletedTake when the segment ends).
        // PreviewTake: the same segment run without anyone driving, to check the takes.
        public enum Mode { Record, DriveTake, PreviewTake }
        public Mode RunMode = Mode.Record;
        public string TakeSegment;              // ShotId name of the segment's first shot
        public int TakeTeam;
        public bool TakeFieldCentric = true;    // stick up = away from the blue driver station
        public bool TakeOnlyMine = true;        // DriveTake: the other teams' robots aren't loaded in the driven segment
        // What the camera shows while driving or previewing a take (C cycles through them). The video always uses Shot.
        public enum TakeCam { Shot, DriverStation, Robot }
        public TakeCam TakeCamera = TakeCam.Shot;
        public Dictionary<string, ShowcaseTake> Takes = new(); // ShowcaseTake.Key(segment, team)
        public ShowcaseTake CompletedTake { get; private set; }

        public float DurationSeconds => TotalDuration;
        public bool IsReady { get; private set; }
        public bool IsFinished { get; private set; }
        public float Elapsed { get; private set; }

        // ---------------------------------------------------------------- timing

        private const float Bpm = 80f;            // half the song's 160: one edit beat is two song beats
        private const float BeatLen = 60f / Bpm;
        private const float FirstBeat = 0.057f;
        private const float MusicStart = 0f;      // the song plays from its start
        private float TotalDuration = 53.06f;

        private static float B(float beat) => FirstBeat + beat * BeatLen;

        public enum ShotId
        {
            Presents, ColdDolly, ColdPush, Title,
            HeroObsidian, IntakeObsidian, ClimbObsidian,
            HeroBomb, IntakeBomb, SoloBomb,
            HeroBreakaway, TrenchBreakaway, SoloBreakaway, ScorePass,
            FinaleBehind, Indexer, FinaleCrane,
        }

        // A segment is a run of shots the same robots carry through: it starts on a shot that sets up its own
        // robots and goes on through these, which keep them (the cold open's lineup; the finale's swapped-in robots).
        // Each driven take covers one segment.
        private static readonly ShotId[] SegmentContinuations = { ShotId.ColdDolly, ShotId.ColdPush, ShotId.Title, ShotId.Indexer, ShotId.FinaleCrane };

        public static bool IsSegmentStart(ShotId id) => Array.IndexOf(SegmentContinuations, id) < 0;

        /// <summary>Every segment a take can be driven for, and the robots in it.</summary>
        public static readonly (ShotId shot, string label, int[] teams)[] Segments =
        {
            (ShotId.Presents,        "Cold open lineup",          new[] { 5454, 16, 3937 }),
            (ShotId.HeroObsidian,    "5454 hero orbit",           new[] { 5454 }),
            (ShotId.IntakeObsidian,  "5454 intake run",           new[] { 5454 }),
            (ShotId.ClimbObsidian,   "5454 score + climb",        new[] { 5454 }),
            (ShotId.HeroBomb,        "16 hero orbit",             new[] { 16 }),
            (ShotId.IntakeBomb,      "16 intake run",             new[] { 16 }),
            (ShotId.SoloBomb,        "16 scoring",                new[] { 16 }),
            (ShotId.HeroBreakaway,   "3937 hero orbit",           new[] { 3937 }),
            (ShotId.TrenchBreakaway, "3937 trench run",           new[] { 3937 }),
            (ShotId.SoloBreakaway,   "3937 scoring",              new[] { 3937 }),
            (ShotId.ScorePass,       "Score + pass",              new[] { 5454, 16, 3937 }),
            (ShotId.FinaleBehind,    "Finale, indexer and crane", new[] { 5454, 16, 3937 }),
        };

        /// <summary>Where a segment sits in a cut, in edit seconds.</summary>
        public static void SegmentRange(Soundtrack track, ShotId segment, out float start, out float end)
        {
            var shots = track == Soundtrack.VivaldiWinter ? VivaldiShots : ThisIsNewShots;
            start = end = 0f;
            int i = Array.FindIndex(shots, s => s.Id == segment);
            if (i < 0) return;
            start = shots[i].Start;
            while (i + 1 < shots.Length && !IsSegmentStart(shots[i + 1].Id)) i++;
            end = i == shots.Length - 1 ? (track == Soundtrack.VivaldiWinter ? 61.57f : 53.06f) : shots[i].End;
        }

        private int SegmentStartIndex(int shot)
        {
            while (shot > 0 && !IsSegmentStart(Shots[shot].Id)) shot--;
            return shot;
        }

        private int SegmentEndIndex(int first)
        {
            while (first + 1 < Shots.Length && !IsSegmentStart(Shots[first + 1].Id)) first++;
            return first;
        }

        private struct Shot
        {
            public ShotId Id;
            public float Start;
            public float End;
            public float Length => End - Start;
        }

        private Shot[] Shots = ThisIsNewShots;

        private static readonly Shot[] ThisIsNewShots =
        {
            new Shot { Id = ShotId.Presents,        Start = 0f,     End = B(1) },
            new Shot { Id = ShotId.ColdDolly,       Start = B(1),   End = B(3.5f) },
            new Shot { Id = ShotId.ColdPush,        Start = B(3.5f), End = B(5) },
            new Shot { Id = ShotId.Title,           Start = B(5),   End = B(8) },     // title on the intro's last bars
            new Shot { Id = ShotId.HeroObsidian,    Start = B(8),   End = B(11) },    // the drop: song 6.06s
            new Shot { Id = ShotId.IntakeObsidian,  Start = B(11),  End = B(14) },
            new Shot { Id = ShotId.ClimbObsidian,   Start = B(14),  End = B(23) },    // scores its hopper, then climbs
            new Shot { Id = ShotId.HeroBomb,        Start = B(23),  End = B(25.5f) },
            new Shot { Id = ShotId.IntakeBomb,      Start = B(25.5f), End = B(28.5f) },
            new Shot { Id = ShotId.SoloBomb,        Start = B(28.5f), End = B(31.5f) },
            new Shot { Id = ShotId.HeroBreakaway,   Start = B(31.5f), End = B(34) },
            new Shot { Id = ShotId.TrenchBreakaway, Start = B(34),  End = B(37) },    // the dip before the chorus
            new Shot { Id = ShotId.SoloBreakaway,   Start = B(37),  End = B(40) },
            new Shot { Id = ShotId.ScorePass,       Start = B(40),  End = B(46) },    // chorus hit: song 30.06s ("yeah yeah")
            new Shot { Id = ShotId.FinaleBehind,    Start = B(46),  End = B(50) },    // second "yeah yeah"
            new Shot { Id = ShotId.Indexer,         Start = B(50),  End = B(54) },    // inside 3937's hopper, slow motion
            new Shot { Id = ShotId.FinaleCrane,     Start = B(54),  End = 53.06f },
        };

        // ---- Vivaldi, "Winter" I (guitar version), from its start. Every cut sits on a measured note attack: the
        // first note (0.86), the two loud hits (6.11, 14.69), and through the loud parts the first beat of a bar,
        // which the recording marks every 1.667s (27.19, 28.86, 30.53 ... 42.20, 43.86, 45.53, 48.87). The big
        // section arrives on its loudest accent (27.19), the score + pass on the run of accents after the breath
        // (37.18), and the end card on the strongest accent of the closing run (54.90); it ends on 61.57.
        private static readonly Shot[] VivaldiShots =
        {
            new Shot { Id = ShotId.Presents,        Start = 0f,     End = 0.86f },    // first note
            new Shot { Id = ShotId.ColdDolly,       Start = 0.86f,  End = 2.79f },
            new Shot { Id = ShotId.ColdPush,        Start = 2.79f,  End = 3.94f },
            new Shot { Id = ShotId.Title,           Start = 3.94f,  End = 6.11f },
            new Shot { Id = ShotId.HeroObsidian,    Start = 6.11f,  End = 9.33f },    // first hit; the quiet returns at 9.33
            new Shot { Id = ShotId.IntakeObsidian,  Start = 9.33f,  End = 12.62f },
            new Shot { Id = ShotId.ClimbObsidian,   Start = 12.62f, End = 19.49f },   // second hit (14.69) while it scores
            new Shot { Id = ShotId.HeroBomb,        Start = 19.49f, End = 22.11f },
            new Shot { Id = ShotId.IntakeBomb,      Start = 22.11f, End = 24.69f },
            new Shot { Id = ShotId.SoloBomb,        Start = 24.69f, End = 27.19f },   // the crescendo's accents
            new Shot { Id = ShotId.HeroBreakaway,   Start = 27.19f, End = 30.53f },   // the big section
            new Shot { Id = ShotId.TrenchBreakaway, Start = 30.53f, End = 33.87f },
            new Shot { Id = ShotId.SoloBreakaway,   Start = 33.87f, End = 37.18f },
            new Shot { Id = ShotId.ScorePass,       Start = 37.18f, End = 42.20f },   // the accents after the breath
            new Shot { Id = ShotId.FinaleBehind,    Start = 42.20f, End = 45.53f },
            new Shot { Id = ShotId.Indexer,         Start = 45.53f, End = 48.87f },   // slow motion
            new Shot { Id = ShotId.FinaleCrane,     Start = 48.87f, End = 61.57f },
        };

        // Cold-open marks (edit seconds): the drop, the title, the lineup's intakes, the fade-in.
        private float _drop = B(8), _titleIn = B(5), _swell = B(6.5f), _fadeInEnd = B(3), _coldStart = B(1);

        private void ApplyCut()
        {
            if (Track == Soundtrack.VivaldiWinter)
            {
                Shots = VivaldiShots;
                TotalDuration = 61.57f;
                EndCardStart = 54.90f;
                _drop = 6.11f; _titleIn = 3.94f; _swell = 5.22f; _fadeInEnd = 2.79f; _coldStart = 0.86f;
                YeahWords = new float[0][];
                _flashes.Clear();
                _flashes.Add((6.11f, 1.00f, 0.38f));    // first hit
                _flashes.Add((14.69f, 0.35f, 0.25f));   // second hit
                _flashes.Add((27.19f, 0.80f, 0.35f));   // the big section's loudest accent
                _flashes.Add((37.79f, 0.55f, 0.28f));   // the strongest of the accents after the breath
                _flashes.Add((EndCardStart, 0.45f, 0.30f));
            }
            else
            {
                _flashes.Clear();
                _flashes.Add((B(8), 1.00f, 0.38f));     // the drop
                _flashes.Add((B(23), 0.55f, 0.22f));
                _flashes.Add((B(31.5f), 0.55f, 0.22f));
                _flashes.Add((EndCardStart, 0.45f, 0.30f));
            }
            var last = Shots[Shots.Length - 1];
            Shots[Shots.Length - 1] = new Shot { Id = last.Id, Start = last.Start, End = TotalDuration };
        }

        private float EndCardStart = B(62);   // 46.56s, on the verse
        private float FinalFadeStart => TotalDuration - 1.0f;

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
            Idle, Lineup, Hero, HeroClimbFlex, Drive, Climb, Finale, Pass, Staged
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
            public bool Guided;             // its shots get the hub arc (see the shot guide)
            public bool Staged;             // loading off camera, hidden, for the shot StagedFor
            public ShotId StagedFor;
            public int StageSlot = -1;
            public DrivePlan Plan;
            public int PathIndex;
            public float Stalled;
            public bool Repress;            // release triggers/shoulders for a frame so held actions fire again
            public bool Planted;            // kept flat and heavy: ploughs through loose fuel instead of riding up on it
            public Rigidbody Body;
            public readonly List<GameObject> Fuel = new();
            // driven takes: replaying one, or driven live by a person (and recorded)
            public ShowcaseTake Take;
            public bool Driven;
            public float TakeStart;         // game clock when its segment started
            public int TakeCursor;          // last sample at or before the replay time
            public float MaxSpeed;          // drivetrain top speed, m/s
            public float GroundY;           // its height on the carpet when its segment started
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
        private float _camOriginalNear;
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

        // "yeah, yeah" in the song (vocal peaks): one word pops up on each
        private float[][] YeahWords = { new[] { 29.50f, 29.88f }, new[] { 35.50f, 35.88f } };
        private TextMeshProUGUI _yeah1, _yeah2;

        private Card _endCard;
        private Image _ecDim;
        private TextMeshProUGUI _ecTitle, _ecCta;

        private readonly List<(float at, float peak, float decay)> _flashes = new(); // set in ApplyCut

        // =====================================================================================

        private void Start()
        {
            _baseFixedDelta = Time.fixedDeltaTime;
            ApplyCut();
            StartCoroutine(Run());
        }

        // RobotSpawnController's spawn-complete flag only exists in the editor (#if UNITY_EDITOR), so player and
        // modpack builds wait for the normal match robots to exist instead
        private static bool InitialSpawnDone(RobotSpawnController rsc)
        {
#if UNITY_EDITOR
            return rsc.EditorInitialSpawnComplete;
#else
            return FindFirstObjectByType<RobotBase>() != null;
#endif
        }

        private IEnumerator Run()
        {
            var rsc = FindFirstObjectByType<RobotSpawnController>();
            while (rsc == null || !InitialSpawnDone(rsc))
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
                ForgetRobot(existing.gameObject);
                Destroy(existing.gameObject);
            }
            yield return null;

            SnapshotFieldFuel();
            _robotParent = rsc.transform;

            SetupCamera();
            SetupPost();
            BuildOverlay();
            SetupMusic();

            // A take runs only its segment, from a pre-roll that leaves time for its robots to load off camera.
            float t0 = 0f, endAt = TotalDuration;
            if (RunMode != Mode.Record)
            {
                int first = Array.FindIndex(Shots, s => s.Id.ToString() == TakeSegment);
                if (first < 0)
                {
                    Debug.LogError($"[ArkansasShowcase] Unknown take segment '{TakeSegment}'");
                    first = 0;
                }
                first = SegmentStartIndex(first);
                _takeGoAt = Shots[first].Start;
                endAt = Shots[SegmentEndIndex(first)].End;
                _takeEndAt = endAt;
                t0 = PreRollStart(first);
            }

            Elapsed = t0;
            int startShot = ShotAt(t0);
            int setupShot = SegmentStartIndex(startShot);
            if (setupShot != startShot) EnterShot(setupShot); // the shot it carries on from sets up its robots
            EnterShot(startShot);
            UpdateOverlay(Elapsed);

            // Let the lineup settle on the carpet, then wait for the recorder so frame 0 is beat 0.
            yield return new WaitForSeconds(0.4f);
            IsReady = true;
            float waitStart = Time.realtimeSinceStartup;
            while (WaitForRecorder && !RecorderStarted && Time.realtimeSinceStartup - waitStart < 5f)
                yield return null;

            // A driven segment with no room for the countdown in its pre-roll (the cold open) counts down first.
            if (RunMode == Mode.DriveTake)
            {
                float holdEnd = Time.realtimeSinceStartup + Mathf.Max(0f, PreRoll - (_takeGoAt - t0));
                while (Time.realtimeSinceStartup < holdEnd)
                {
                    _holdLeft = holdEnd - Time.realtimeSinceStartup;
                    _editDt = 0f;
                    UpdateCamera();
                    UpdateOverlay(Elapsed);
                    yield return null;
                }
                _holdLeft = 0f;
            }

            if (_music != null)
            {
                _music.time = Mathf.Min(MusicStart + t0, Music.length - 1f);
                _music.Play();
            }
            _gameClock = 0f;
            foreach (var a in _actors) a.SpawnGameTime = a.TakeStart = 0f;

            // Starting part way into a segment (a take's pre-roll): robots replaying takes pick them up from there.
            float into = t0 - Shots[setupShot].Start;
            if (into > 0.01f)
            {
                foreach (var a in _actors)
                {
                    if (a.Take == null || a.Go == null) continue;
                    a.TakeStart = -into;
                    while (a.TakeCursor + 1 < a.Take.Samples.Count && a.Take.Samples[a.TakeCursor + 1].T <= into) a.TakeCursor++;
                    var at = a.Take.Samples[a.TakeCursor];
                    Teleport(a, new Vector3(at.Px, 0f, at.Pz), at.Yaw);
                }
            }

            while (Elapsed < endAt)
            {
                // deltaTime is scaled by the timeScale that was set last frame; undo it for the edit clock.
                float scale = Time.timeScale > 0.0001f ? Time.timeScale : 1f;
                _editDt = Time.deltaTime / scale;
                Elapsed += _editDt;
                _gameClock += Time.deltaTime;

                RunStaging();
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
            if (RunMode == Mode.DriveTake)
            {
                if (_recording != null && _recording.Samples.Count > 10) CompletedTake = _recording;
                else Debug.LogWarning("[ArkansasShowcase] Nothing was recorded for the take");
            }
            IsFinished = true;
        }

        // =====================================================================================
        // Shots

        private int ShotAt(float t)
        {
            for (int i = 0; i < Shots.Length; i++)
                if (t < Shots[i].End) return i;
            return Shots.Length - 1;
        }

        private void UpdateShot()
        {
            int next = ShotAt(Elapsed);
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
                    var a = Deploy(ShotId.ClimbObsidian, Obsidian.Number, Script.Climb);
                    FullSpeedWhileShooting(a); // it backs in to the rung still firing
                    a.Plan = new DrivePlan { Path = new[] { _climbSpot }, Yaw = _climbYaw, Speed = 0.42f };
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

                case ShotId.SoloBomb:
                    DespawnAll();
                    Deploy(ShotId.SoloBomb, BombSquad.Number, Script.Finale);
                    break;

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
                    SpawnDriver(Breakaway.Number, BreakawayPrefab, new Vector3(4.30f, 0.02f, -3.40f), 270f, new DrivePlan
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

                case ShotId.Indexer:
                    SwapInFull(ShotId.Indexer, Breakaway.Number);
                    break;
                case ShotId.FinaleCrane:
                    SwapInFull(ShotId.FinaleCrane, Obsidian.Number);
                    SwapInFull(ShotId.FinaleCrane, BombSquad.Number);
                    SwapInFull(ShotId.FinaleCrane, Breakaway.Number);
                    break;

                case ShotId.SoloBreakaway:
                    DespawnAll();
                    Deploy(ShotId.SoloBreakaway, Breakaway.Number, Script.Finale);
                    break;

                // ---- Finale: all three open with full hoppers (loaded off camera). 5454 and 3937 drive out to the
                // corners of the alliance zone while shooting, turning half way round on the way, then park there
                // and keep shooting (the turrets track); 16 holds the middle.
                case ShotId.FinaleBehind:
                {
                    DespawnAll();
                    ResetFieldFuel();
                    var obs = Deploy(ShotId.FinaleBehind, Obsidian.Number, Script.Finale);
                    Deploy(ShotId.FinaleBehind, BombSquad.Number, Script.Finale);
                    var brk = Deploy(ShotId.FinaleBehind, Breakaway.Number, Script.Finale);
                    if (obs.Go != null)
                        obs.Plan = new DrivePlan { Path = new[] { ParkSpot(new Vector3(7.25f, 0f, 3.25f)) }, Speed = 0.62f,
                                                   From = obs.Go.transform.position, Yaw = 270f, TurnBy = 180f };
                    if (brk.Go != null)
                        brk.Plan = new DrivePlan { Path = new[] { ParkSpot(new Vector3(7.25f, 0f, -3.25f)) }, Speed = 0.62f,
                                                   From = brk.Go.transform.position, Yaw = 270f, TurnBy = -180f };
                    break;
                }

                // ---- 5454 and 16 score while 3937 roams the fuel passing to 5454, which roams where the passes land
                case ShotId.ScorePass:
                {
                    DespawnAll();
                    ResetFieldFuel();
                    var obs = Deploy(ShotId.ScorePass, Obsidian.Number, Script.Finale);
                    obs.Plan = new DrivePlan { Path = CatchLoop(), Loop = true, Speed = 0.42f, FaceTravel = true, IntakeAlways = true };
                    FullSpeedWhileShooting(obs);
                    Deploy(ShotId.ScorePass, BombSquad.Number, Script.Finale);
                    var brk = Deploy(ShotId.ScorePass, Breakaway.Number, Script.Pass);
                    brk.Guided = false; // real passes
                    brk.Planted = true; // its loop crosses the thick of the fuel, where it kept climbing onto clumps
                    FullSpeedWhileShooting(brk);
                    brk.Plan = new DrivePlan
                    {
                        Path = RoundLoop(new Vector3(0.10f, 0f, 1.30f), 0.55f, 0.55f, 10),
                        Loop = true, Speed = 0.38f, FaceTravel = true, IntakeAlways = true,
                    };
                    break;
                }
            }

            if (IsSegmentStart(shot.Id)) BeginSegment(shot.Id);
        }

        // =====================================================================================
        // Driven takes

        private const float PreRoll = 3f;           // seconds of the video before a driven segment, the countdown over them
        private const float TakeGain = 2.5f;        // 1/s: how hard a replaying robot closes on the recorded path
        private const float TakeMaxCorrection = 1.5f; // m/s
        private float _takeGoAt;                    // edit time the driven segment starts
        private float _takeEndAt;                   // and ends
        private float _holdLeft;                    // countdown before the clock starts (cold open)
        private ShowcaseTake _recording;
        private Gamepad _driverPad;

        // Driving with TakeOnlyMine: in the driven segment (its pre-roll plays as the video has it) only the driven
        // team's robot is loaded. The rest aren't spawned or staged at all: nothing invisible to bump into, and the
        // three-robot segments run much faster.
        private bool LeftOut(ShotId shot, int team)
        {
            if (RunMode != Mode.DriveTake || !TakeOnlyMine || team == TakeTeam) return false;
            float start = ShotStart(shot);
            return start >= _takeGoAt - 0.001f && start < _takeEndAt;
        }

        private float PreRollStart(int first)
        {
            var id = Shots[first].Id;
            float start = Shots[first].Start;
            float t0 = start - PreRoll;
            // early enough for every robot its first shot loads off camera
            foreach (var (shot, _) in LoadedShots)
                if (shot == id) t0 = Mathf.Min(t0, StageAt(shot, start) - 0.2f);
            return Mathf.Max(0f, t0);
        }

        // On the cut into a segment its robots pick up their takes (or, for the one being driven, start recording).
        private void BeginSegment(ShotId id)
        {
            string segment = id.ToString();
            foreach (var a in _actors)
            {
                if (a.Staged || a.Go == null) continue;
                a.Take = null;
                a.Driven = false;
                a.TakeStart = _gameClock;
                a.TakeCursor = 0;
                a.GroundY = a.Go.transform.position.y;
                if (RunMode == Mode.DriveTake && a.Team == TakeTeam && segment == TakeSegment)
                {
                    a.Driven = true;
                    _recording = new ShowcaseTake
                    {
                        Segment = segment, Team = a.Team, Track = Track.ToString(),
                        Recorded = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                    };
                }
                else if (Takes != null && Takes.TryGetValue(ShowcaseTake.Key(segment, a.Team), out var take) && take.Samples.Count > 1)
                {
                    a.Take = take;
                }
            }
        }

        // The person's controller: whichever real one (not a showcase pad) was last touched.
        private Gamepad DriverPad()
        {
            foreach (var p in Gamepad.all)
            {
                if (p == _driverPad || p.name.StartsWith("ShowcasePad_")) continue;
                if (p.leftStick.ReadUnprocessedValue().magnitude > 0.3f || p.rightStick.ReadUnprocessedValue().magnitude > 0.3f ||
                    p.leftTrigger.isPressed || p.rightTrigger.isPressed || p.buttonSouth.isPressed || p.startButton.isPressed)
                    _driverPad = p;
            }
            if (_driverPad == null || !_driverPad.added)
            {
                _driverPad = null;
                foreach (var p in Gamepad.all)
                    if (!p.name.StartsWith("ShowcasePad_")) { _driverPad = p; break; }
            }
            return _driverPad;
        }

        private GamepadState ReadDriver(Actor a)
        {
            var pad = DriverPad();
            if (pad == null) return default;
            Vector2 left = pad.leftStick.ReadUnprocessedValue();
            if (TakeFieldCentric)
            {
                // seen from the blue driver station: stick up drives toward the red end (-x), right toward +z
                Vector3 world = new Vector3(-left.y, 0f, left.x);
                Vector3 local = Quaternion.Inverse(Quaternion.Euler(0f, a.Go.transform.eulerAngles.y, 0f)) * world;
                left = new Vector2(local.x, local.z);
            }
            uint buttons = 0;
            for (int i = 0; i <= (int)GamepadButton.Select; i++)
            {
                var b = (GamepadButton)i;
                if (b == GamepadButton.Start || b == GamepadButton.Select) continue; // restart / pause the match
                if (pad[b].isPressed) buttons |= 1u << i;
            }
            return new GamepadState
            {
                leftStick = left,
                rightStick = pad.rightStick.ReadUnprocessedValue(),
                leftTrigger = pad.leftTrigger.ReadUnprocessedValue(),
                rightTrigger = pad.rightTrigger.ReadUnprocessedValue(),
                buttons = buttons,
            };
        }

        // Replays a take: the buttons and triggers as they were, and sticks that drive the recorded motion plus a
        // correction toward where the robot was at this moment, so fuel bumping it differently doesn't add up.
        private GamepadState ReplayTake(Actor a, float t)
        {
            var samples = a.Take.Samples;
            int prev = a.TakeCursor;
            while (a.TakeCursor + 1 < samples.Count && samples[a.TakeCursor + 1].T <= t) a.TakeCursor++;
            int i = a.TakeCursor;
            var s0 = samples[i];
            var s1 = samples[Mathf.Min(i + 1, samples.Count - 1)];
            float k = s1.T > s0.T ? Mathf.Clamp01((t - s0.T) / (s1.T - s0.T)) : 0f;
            bool over = t > a.Take.Duration;

            // a quick tap that started and ended between two frames still gets a frame
            uint buttons = s0.Buttons;
            for (int j = Mathf.Max(1, prev + 1); j <= i; j++) buttons |= samples[j].Buttons & ~samples[j - 1].Buttons;

            Vector2 left = over ? Vector2.zero : Vector2.Lerp(new Vector2(s0.Lx, s0.Ly), new Vector2(s1.Lx, s1.Ly), k);
            Vector2 right = over ? Vector2.zero : Vector2.Lerp(new Vector2(s0.Rx, s0.Ry), new Vector2(s1.Rx, s1.Ry), k);
            Vector3 recPos = Vector3.Lerp(new Vector3(s0.Px, s0.Py, s0.Pz), new Vector3(s1.Px, s1.Py, s1.Pz), k);
            float recYaw = Mathf.LerpAngle(s0.Yaw, s1.Yaw, k);

            var tr = a.Go.transform;
            float yaw = tr.eulerAngles.y;
            float vmax = a.MaxSpeed > 0.1f ? a.MaxSpeed : 4f;

            // Drive speed = stick^2 x top speed (exponent 2, see Spawn) after the stick deadzone. The recorded stick
            // turned back into the field velocity it asked for, plus the correction, turned into a stick again.
            Vector2 e = StickEffective(left);
            Vector3 v = Quaternion.Euler(0f, recYaw, 0f) * new Vector3(e.x, 0f, e.y) * (e.magnitude * vmax);
            Vector3 err = recPos - tr.position;
            err.y = 0f;
            v += Vector3.ClampMagnitude(err * TakeGain, TakeMaxCorrection);
            Vector3 local = Quaternion.Inverse(Quaternion.Euler(0f, yaw, 0f)) * v;
            Vector2 flat = new Vector2(local.x, local.z);
            float mag = Mathf.Sqrt(Mathf.Clamp01(flat.magnitude / vmax));
            left = StickRaw(flat.sqrMagnitude > 1e-8f ? flat.normalized * mag : Vector2.zero);

            // turning: the recorded stick plus a nudge toward the recorded heading
            float rot = AxisEffective(right.x) + Mathf.Clamp(Mathf.DeltaAngle(yaw, recYaw) / 90f, -0.35f, 0.35f);
            right.x = AxisRaw(Mathf.Clamp(rot, -1f, 1f));

            return new GamepadState { leftStick = left, rightStick = right, leftTrigger = s0.Lt, rightTrigger = s0.Rt, buttons = buttons };
        }

        private static float DeadMin => InputSystem.settings.defaultDeadzoneMin;
        private static float DeadMax => InputSystem.settings.defaultDeadzoneMax;

        private static float AxisEffective(float raw)
        {
            float m = Mathf.Abs(raw);
            return m < DeadMin ? 0f : Mathf.Sign(raw) * Mathf.Clamp01((m - DeadMin) / (DeadMax - DeadMin));
        }

        private static float AxisRaw(float effective) =>
            Mathf.Abs(effective) < 1e-4f ? 0f : Mathf.Sign(effective) * (DeadMin + Mathf.Abs(effective) * (DeadMax - DeadMin));

        private static Vector2 StickEffective(Vector2 raw)
        {
            float m = raw.magnitude;
            return m < DeadMin ? Vector2.zero : raw / m * Mathf.Clamp01((m - DeadMin) / (DeadMax - DeadMin));
        }

        private static Vector2 StickRaw(Vector2 effective)
        {
            float m = effective.magnitude;
            return m < 1e-4f ? Vector2.zero : effective / m * (DeadMin + m * (DeadMax - DeadMin));
        }

        private static TakeSample Sample(float t, GamepadState s, Transform tr) => new TakeSample
        {
            T = t,
            Lx = s.leftStick.x, Ly = s.leftStick.y, Rx = s.rightStick.x, Ry = s.rightStick.y,
            Lt = s.leftTrigger, Rt = s.rightTrigger, Buttons = s.buttons,
            Px = tr.position.x, Py = tr.position.y, Pz = tr.position.z, Yaw = tr.eulerAngles.y,
        };

        private void DriveTake(Actor a)
        {
            float t = _gameClock - a.TakeStart;
            GamepadState s;
            if (a.Driven)
            {
                s = ReadDriver(a);
                _recording?.Samples.Add(Sample(t, s, a.Go.transform));
            }
            else
            {
                s = ReplayTake(a, t);
            }

            // 5454 never passes its own aim / spin-up check here (see Drive), so the trigger fires it in manual too
            if (a.Team == Obsidian.Number && s.rightTrigger > 0.5f) s.buttons |= 1u << (int)GamepadButton.LeftShoulder;
            if (CurrentId == ShotId.ClimbObsidian) SetClimberHeight(a);

            if (a.Repress)
            {
                // same as the scripts (see Drive): triggers and manual shoot let go for a frame, sticks nudged
                a.Repress = false;
                s.leftTrigger = s.rightTrigger = 0f;
                s.buttons &= ~(1u << (int)GamepadButton.LeftShoulder);
                s.leftStick *= 0.97f;
                s.rightStick *= 0.97f;
            }
            a.State = s;
        }

        // 5454's climber raised just far enough that the low rung sits in the middle of the hook (see ClimbDrive)
        private void SetClimberHeight(Actor a)
        {
            if (!(a.Robot is Obsidian obs) || ClimberExtendField == null) return;
            float mid = a.GroundY + 0.5f * (HookFloorY + HookRoofY);
            ClimberExtendField.SetValue(obs, Mathf.Clamp((_rungY - mid) / 0.0254f, 5f, 9.5f));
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

        // ---------------------------------------------------------------- full hoppers, loaded off camera
        // Every scoring shot opens on robots whose hoppers are already full. Each one is spawned StageLead edit
        // seconds before its shot in the red alliance zone, hidden (renderers, lights and sounds off), and loaded
        // there with the intake running. On the cut it is moved, with its fuel, to its spot and shown.

        private const float StageLead = 2.6f;

        private static readonly (ShotId shot, int team)[] LoadedShots =
        {
            (ShotId.ClimbObsidian, 5454),
            (ShotId.SoloBomb, 16),
            (ShotId.SoloBreakaway, 3937),
            (ShotId.ScorePass, 5454), (ShotId.ScorePass, 16), (ShotId.ScorePass, 3937),
            (ShotId.FinaleBehind, 5454), (ShotId.FinaleBehind, 16), (ShotId.FinaleBehind, 3937),
            (ShotId.Indexer, 3937),   // a second, full 3937 swapped in on the cut into its hopper
            // and full ones for all three on the cut to the crane: by then the finale hoppers are empty
            (ShotId.FinaleCrane, 5454), (ShotId.FinaleCrane, 16), (ShotId.FinaleCrane, 3937),
        };

        // the crane's robots load while the indexer shot runs in slow motion, so they start earlier
        private static float LeadFor(ShotId shot) => shot == ShotId.FinaleCrane ? 4.6f : StageLead;

        private static readonly Vector3[] StageCandidates =
        {
            new Vector3(-5.90f, 0.02f, -2.70f), new Vector3(-5.90f, 0.02f, -1.20f), new Vector3(-5.90f, 0.02f, 1.40f),
            new Vector3(-5.90f, 0.02f, 2.80f), new Vector3(-6.60f, 0.02f, -3.10f), new Vector3(-6.60f, 0.02f, 3.10f),
        };

        private readonly bool[] _stageSlotUsed = new bool[4];
        private Vector3[] _stageSpots;
        private readonly HashSet<int> _stageCuesDone = new();

        private float ShotStart(ShotId id)
        {
            foreach (var sh in Shots) if (sh.Id == id) return sh.Start;
            return float.PositiveInfinity;
        }

        private Vector3 StageSpot(int slot)
        {
            if (_stageSpots == null)
            {
                var spots = new List<Vector3>();
                foreach (var c in StageCandidates)
                {
                    if (spots.Count == _stageSlotUsed.Length) break;
                    var hits = Physics.OverlapBox(new Vector3(c.x, 0.35f, c.z), new Vector3(0.55f, 0.25f, 0.55f), Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
                    bool clear = true;
                    foreach (var h in hits)
                        if (h.attachedRigidbody == null || h.attachedRigidbody.isKinematic) { clear = false; break; }
                    foreach (var f in _fuelSnapshots)
                        if (clear && new Vector2(f.Pos.x - c.x, f.Pos.z - c.z).magnitude < 0.9f) clear = false;
                    if (clear) spots.Add(c);
                }
                while (spots.Count < _stageSlotUsed.Length) spots.Add(StageCandidates[spots.Count]);
                _stageSpots = spots.ToArray();
                Debug.Log($"[ArkansasShowcase] Staging spots: {string.Join(", ", _stageSpots)}");
            }
            return _stageSpots[slot];
        }

        private void RunStaging()
        {
            for (int i = 0; i < LoadedShots.Length; i++)
            {
                if (_stageCuesDone.Contains(i)) continue;
                float start = ShotStart(LoadedShots[i].shot);
                if (Elapsed < StageAt(LoadedShots[i].shot, start)) continue;
                _stageCuesDone.Add(i);
                if (Elapsed >= start) continue; // too late: the shot loads its own robot
                Stage(LoadedShots[i].shot, LoadedShots[i].team);
            }
        }

        // A spawn adds a gamepad, and every robot drops its held inputs for a moment (see Spawn). The intake runs
        // hold the trigger the whole shot, and a spawn partway through one left the intake waiting a random while
        // to deploy, so a robot that would stage during one stages just before it starts instead.
        private static readonly ShotId[] NoStagingDuring = { ShotId.IntakeObsidian, ShotId.IntakeBomb, ShotId.TrenchBreakaway };

        private float StageAt(ShotId shot, float start)
        {
            float at = start - LeadFor(shot);
            foreach (var sh in Shots)
                if (Array.IndexOf(NoStagingDuring, sh.Id) >= 0 && at > sh.Start - 0.3f && at < sh.End)
                    return sh.Start - 0.3f;
            return at;
        }

        private GameObject PrefabOf(int team) =>
            team == Obsidian.Number ? ObsidianPrefab : team == BombSquad.Number ? BombSquadPrefab : BreakawayPrefab;

        private void LoadFor(Actor a)
        {
            if (a.Team == Obsidian.Number) Load(a, ObsidianColumns, FuelWaves + 1);
            else if (a.Team == BombSquad.Number) Load(a, BombSquadColumns, FuelWaves);
            else Load(a, BreakawayColumns, FuelWaves + 1);
        }

        private void Stage(ShotId shot, int team)
        {
            if (LeftOut(shot, team)) return;
            int slot = Array.IndexOf(_stageSlotUsed, false);
            if (slot < 0) { Debug.LogWarning($"[ArkansasShowcase] No free staging spot for {team} ({shot})"); return; }
            var (_, yaw) = DeployPose(shot, team);
            var a = Spawn(team, PrefabOf(team), StageSpot(slot), yaw, Script.Staged, keepPreloads: team != Obsidian.Number);
            if (a.Go == null) return;
            _stageSlotUsed[slot] = true;
            a.Staged = true;
            a.StagedFor = shot;
            a.StageSlot = slot;
            LoadFor(a);
            SetVisible(a, false);
        }

        // The staged robot for this shot, moved (fuel and all) to its spot and shown; a fresh one if none was staged.
        // The robots' own code slows the drive while firing (Obsidian: swmSettings.shootingDriveMultiplier 0.35,
        // Breakaway: shootPassDriveMultiplier 0.5), which left 5454 short of the rung and 3937 stuck in the fuel.
        // Robots that roam while firing drive at full speed instead (these instances only live for one clip).
        private static void FullSpeedWhileShooting(Actor a)
        {
            if (a.Robot == null) return;
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (a.Robot is Breakaway)
            {
                typeof(Breakaway).GetField("shootPassDriveMultiplier", F)?.SetValue(a.Robot, 1f);
                return;
            }
            if (!(a.Robot is RebuiltTurretRobot)) return;
            var field = typeof(RebuiltTurretRobot).GetField("swmSettings", F);
            var mp = field?.FieldType.GetField("shootingDriveMultiplier");
            if (mp == null) return;
            object boxed = field.GetValue(a.Robot);
            mp.SetValue(boxed, 1f);
            field.SetValue(a.Robot, boxed);
        }

        private readonly Dictionary<int, (Vector3 pos, float yaw)> _swapPose = new();

        // On a cut, a robot whose hopper has run low is replaced by a staged full one, in the same place, on the same
        // drive and script. Balls still inside the old one go with it; ones it already shot stay where they are.
        private void SwapInFull(ShotId shot, int team)
        {
            var old = FindTeam(team);
            if (old == null) return;
            var tr = old.Go.transform;
            _swapPose[team] = (tr.position, tr.eulerAngles.y);
            var plan = old.Plan;
            int pathIndex = old.PathIndex;
            var script = old.Script;
            for (int i = old.Fuel.Count - 1; i >= 0; i--)
            {
                var f = old.Fuel[i];
                if (f != null && Vector3.Distance(f.transform.position, tr.position) < 0.9f) continue; // in the hopper: removed with it
                old.Fuel.RemoveAt(i);
            }
            DespawnActor(old);
            _actors.Remove(old);
            var a = Deploy(shot, team, script);
            a.Plan = plan;
            a.PathIndex = pathIndex;
            a.ShootAt = 0f; // it was already shooting
            // a take carries on through the swap (the segment goes on)
            a.Take = old.Take;
            a.Driven = old.Driven;
            a.TakeStart = old.TakeStart;
            a.TakeCursor = old.TakeCursor;
            a.GroundY = old.GroundY;
        }

        private Actor Deploy(ShotId shot, int team, Script script)
        {
            if (LeftOut(shot, team)) return new Actor { Team = team, Script = script }; // not in _actors: no robot
            var (pos, yaw) = DeployPose(shot, team);
            Actor a = null;
            foreach (var x in _actors)
                if (x.Staged && x.Team == team && x.StagedFor == shot && x.Go != null) { a = x; break; }

            bool fresh = a == null;
            if (fresh)
            {
                Debug.LogWarning($"[ArkansasShowcase] {team} was not staged for {shot}; loading it on camera");
                a = Spawn(team, PrefabOf(team), pos, yaw, script, keepPreloads: team != Obsidian.Number);
                if (a.Go != null) LoadFor(a);
            }
            else
            {
                Teleport(a, pos, yaw);
                SetVisible(a, true);
                _stageSlotUsed[a.StageSlot] = false;
                a.Staged = false;
                a.StageSlot = -1;
                foreach (var f in a.Fuel) if (f != null) _fuelStill.Remove(f);
            }
            a.Script = script;
            a.SpawnGameTime = _gameClock;
            a.ShootAt = fresh ? ShootStart : 0.3f;
            a.Guided = true;
            a.Plan = null;
            a.PathIndex = 0;
            return a;
        }

        // where (and facing where) each loaded robot starts its shot
        private (Vector3 pos, float yaw) DeployPose(ShotId shot, int team)
        {
            switch (shot)
            {
                case ShotId.ClimbObsidian:
                    FindRung();
                    return (_climbStart, _climbYaw);
                case ShotId.SoloBomb:
                    return (new Vector3(5.55f, 0.02f, -0.55f), 90f);
                case ShotId.Indexer:
                case ShotId.FinaleCrane:
                    return _swapPose.TryGetValue(team, out var pose) ? pose : (new Vector3(6.5f, 0.02f, 0f), 90f);
                case ShotId.SoloBreakaway:
                    return (new Vector3(5.45f, 0.02f, 0.85f), 270f);
                case ShotId.ScorePass:
                    if (team == Breakaway.Number) return (PassRoamStart, 270f);
                    if (team == Obsidian.Number) return (CatchLoop()[0], 270f);
                    return (new Vector3(5.85f, 0.02f, -0.70f), 90f);
                default: // FinaleBehind
                    if (team == Obsidian.Number) return (new Vector3(5.35f, 0.02f, 1.45f), 270f);
                    if (team == BombSquad.Number) return (new Vector3(5.85f, 0.02f, 0.00f), 90f);
                    return (new Vector3(5.35f, 0.02f, -1.45f), 270f);
            }
        }

        private void Teleport(Actor a, Vector3 pos, float yaw)
        {
            var tr = a.Go.transform;
            Quaternion rot = Quaternion.Euler(0f, yaw, 0f);
            var held = new List<(Transform t, Rigidbody rb, Vector3 p, Quaternion r)>();
            foreach (var f in a.Fuel)
            {
                if (f == null) continue;
                held.Add((f.transform, f.GetComponent<Rigidbody>(), tr.InverseTransformPoint(f.transform.position),
                          Quaternion.Inverse(tr.rotation) * f.transform.rotation));
            }
            Vector3 to = new Vector3(pos.x, tr.position.y, pos.z);
            tr.SetPositionAndRotation(to, rot);
            foreach (var rb in a.Go.GetComponentsInChildren<Rigidbody>())
            {
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            var body = a.Go.GetComponent<Rigidbody>();
            if (body != null) { body.position = to; body.rotation = rot; }
            foreach (var (t, rb, p, r) in held)
            {
                Vector3 wp = tr.TransformPoint(p);
                Quaternion wr = rot * r;
                t.SetPositionAndRotation(wp, wr);
                if (rb == null) continue;
                rb.position = wp;
                rb.rotation = wr;
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            Physics.SyncTransforms();
        }

        private static void SetVisible(GameObject go, bool on)
        {
            foreach (var r in go.GetComponentsInChildren<Renderer>(true)) r.enabled = on;
            foreach (var l in go.GetComponentsInChildren<Light>(true)) l.enabled = on;
            foreach (var src in go.GetComponentsInChildren<AudioSource>(true)) src.mute = !on;
        }

        private static void SetVisible(Actor a, bool on)
        {
            if (a.Go != null) SetVisible(a.Go, on);
            foreach (var f in a.Fuel) if (f != null) SetVisible(f, on);
        }

        // ---------------------------------------------------------------- score + pass
        // 3937 loops through the +z side of the centre fuel with its intake down, passing as it goes (outside its
        // alliance zone the robot's own code aims passes at the closest pass target). 5454 loops around that target,
        // picking up what lands there while it shoots.

        private static readonly Vector3 PassRoamStart = new Vector3(1.45f, 0.02f, 1.30f);
        private Vector3? _passTarget;

        private Vector3 PassTarget()
        {
            if (_passTarget.HasValue) return _passTarget.Value;
            Vector3 best = new Vector3(6.4f, 0f, 2.2f);
            float bestD = float.PositiveInfinity;
            int layer = LayerMask.NameToLayer("AutoAngleNodes");
            var log = new System.Text.StringBuilder();
            foreach (var g in FindObjectsByType<GameObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (g.layer != layer || g.name.IndexOf("PassBlue", StringComparison.OrdinalIgnoreCase) < 0) continue;
                Vector3 q = g.transform.position;
                log.Append($" {g.name} {q:F2}");
                float d = new Vector2(q.x - PassRoamStart.x, q.z - PassRoamStart.z).magnitude;
                if (d < bestD) { bestD = d; best = q; }
            }
            _passTarget = best;
            Debug.Log($"[ArkansasShowcase] Blue pass targets:{log}; 5454 catches around {best:F2}");
            return best;
        }

        // a smooth loop (no sharp corners to crab round), counter-clockwise from the +x side
        private static Vector3[] RoundLoop(Vector3 centre, float rx, float rz, int points)
        {
            var loop = new Vector3[points];
            for (int i = 0; i < points; i++)
            {
                float a = 2f * Mathf.PI * i / points;
                loop[i] = centre + new Vector3(Mathf.Cos(a) * rx, 0f, Mathf.Sin(a) * rz);
            }
            return loop;
        }

        private Vector3[] CatchLoop()
        {
            Vector3 t = PassTarget();
            Vector3[] offs = { new Vector3(0.45f, 0f, 0.45f), new Vector3(-0.45f, 0f, 0.45f), new Vector3(-0.45f, 0f, -0.45f), new Vector3(0.45f, 0f, -0.45f) };
            var loop = new Vector3[offs.Length];
            for (int i = 0; i < offs.Length; i++)
            {
                Vector3 q = new Vector3(t.x, 0.02f, t.z) + offs[i];
                q.x = Mathf.Clamp(q.x, 4.75f, 7.60f);
                q.z = Mathf.Clamp(q.z, -3.35f, 3.35f);
                // keep clear of the tower (x > 6.4, z -1.1..1.5) and of 16 (5.85, -0.7)
                if (q.x > 6.4f && q.z > -1.1f && q.z < 1.5f) q.z = q.z > 0.2f ? 1.5f : -1.1f;
                if (Mathf.Abs(q.x - 5.85f) < 0.9f && Mathf.Abs(q.z + 0.70f) < 0.9f) q.z = -0.70f + 0.9f * Mathf.Sign(q.z + 0.70f + 0.001f);
                loop[i] = q;
            }
            return loop;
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
                case ShotId.Indexer:
                    ts = SpeedRamp(u, 0.35f);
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
            // Spawns straight from a shot (the lineup, hero and intake shots); Stage and Deploy check their own shot.
            if (script != Script.Staged && LeftOut(Shots[_shot].Id, team)) return new Actor { Team = team, Script = script };

            // Adding a device re-resolves every robot's actions, and an action whose button or stick was already held
            // then never reports it again (the value doesn't change). Robots already running let go of their
            // triggers and shoulder buttons for one frame and nudge their sticks, then carry on.
            foreach (var other in _actors) other.Repress = true;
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

            var drivetrain = go.GetComponentInChildren<RobotFramework.Controllers.Drivetrain.DriveController>();
            var actor = new Actor
            {
                MaxSpeed = drivetrain != null ? drivetrain.GetMaxVelocity() : 4f,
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
                        UnlistFromStabilizer(go, preload);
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
                RemoveFuel(f);
            }
            a.Fuel.Clear();
            if (a.Go != null)
            {
                // Deactivate first: Destroy is deferred, and a robot spawned this frame on the same spot
                // would otherwise share a physics step with it.
                a.Go.SetActive(false);
                ForgetRobot(a.Go);
                Destroy(a.Go);
            }
            if (a.Pad != null && a.Pad.added) InputSystem.RemoveDevice(a.Pad);
        }

        // Outposts list their alliance's robots when each one starts and never drop one that is destroyed: take it off
        // by hand, or every outpost throws on every physics step from then on (and the frame rate goes with it).
        private static void ForgetRobot(GameObject go)
        {
            var root = go.transform;
            foreach (var o in FindObjectsByType<Games.Rebuilt.FieldScripts.Outpost>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                o.Robots?.RemoveAll(r => r == null || r.transform.IsChildOf(root));
        }

        private static readonly System.Reflection.FieldInfo StabilizerBodies =
            typeof(RobotFramework.Components.JointStackStabilizer).GetField("rigidbodies",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        // A robot's JointStackStabilizer lists every rigidbody under it when it wakes, preload fuel included, and sets
        // each one on every physics step: a destroyed preload left on that list throws every step. Kept preloads stay
        // on it, because it also holds them at 12 / 8 solver iterations (the project default is 4 / 1): without that
        // they push through the hopper. They are only destroyed together with their robot (DespawnActor).
        private static void UnlistFromStabilizer(GameObject robot, GameObject ball)
        {
            var rb = ball.GetComponent<Rigidbody>();
            if (rb == null || StabilizerBodies == null) return;
            foreach (var stab in robot.GetComponentsInChildren<RobotFramework.Components.JointStackStabilizer>(true))
                if (StabilizerBodies.GetValue(stab) is List<Rigidbody> bodies) bodies.Remove(rb);
        }

        // Fuel the showcase takes away is switched off now and destroyed a moment later. Each hub's scorer remembers the
        // balls inside it and reads each one again the frame it leaves: a ball destroyed while in the hub threw there,
        // before the scorer could forget it, on every frame after. Switched off, it reads fine and is dropped.
        // (5454's preloads are still destroyed at once in Spawn: they never reach the hub, and a switched-off one
        // still under the robot would be caught by RobotBase.Start's rigidbody list.)
        private const float FuelRemoveDelay = 0.5f;

        private static void RemoveFuel(GameObject f)
        {
            f.SetActive(false);
            Destroy(f, FuelRemoveDelay);
        }

        private void DespawnAll(bool includeStaged = false)
        {
            for (int i = _actors.Count - 1; i >= 0; i--)
            {
                var a = _actors[i];
                if (a.Staged && !includeStaged) continue;
                if (a.Staged) _stageSlotUsed[a.StageSlot] = false;
                DespawnActor(a);
                _actors.RemoveAt(i);
            }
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
        private const float ClimbShootEnd = 2.4f;    // game seconds of standing still scoring before it starts lining up (it keeps shooting)
        private const float ClimbExtendAt = 0.10f;   // seconds into the climb: climber up
        private const float ClimbDriveAt = 0.75f;    // start backing in once it is up
        private const float ClimbPullLatest = 3.30f; // pull in by now even if it hasn't quite reached the spot
        private const float ClimbApproach = 0.32f;   // m it backs in along the rung (starts close to the upright)
        // the hook's opening, robot-local, with the climber down: between the plate under it and the top of the arch
        private const float HookFloorY = 0.434f, HookRoofY = 0.510f;
        private float _rungY = 0.686f;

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

        // Fuel that leaves the field is normally teleported back onto it after 3 s, which shows on camera as balls
        // popping in at the walls. While the video records the countdown is held, so it simply stays where it went.
        private static readonly System.Reflection.FieldInfo ReturnCountersField =
            typeof(RebuiltGamePieceManager).GetField("ReturnCounters", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

        private void HoldFuelReturns()
        {
            var mgr = RebuiltGamePieceManager.Instance;
            if (mgr == null || ReturnCountersField == null) return;
            if (ReturnCountersField.GetValue(mgr) is float[] counters)
                for (int i = 0; i < counters.Length; i++) counters[i] = 3f;
        }

        // A planted robot weighs 2.5x (extra gravity on its chassis) and, once it tips more than a degree and a
        // half, is turned back toward flat with its roll/pitch spin damped, so a ball under the bumper is pushed
        // aside or rolled over instead of lifting a wheel off the carpet.
        private void KeepPlanted()
        {
            foreach (var a in _actors)
            {
                if (!a.Planted || a.Staged || a.Go == null) continue;
                var rb = a.Body != null ? a.Body : (a.Body = a.Go.GetComponent<Rigidbody>());
                if (rb == null || rb.isKinematic) continue;
                rb.AddForce(Physics.gravity * 1.5f, ForceMode.Acceleration);
                Vector3 up = rb.transform.up;
                float tilt = Vector3.Angle(up, Vector3.up);
                if (tilt < 1.5f) continue;
                Vector3 w = rb.angularVelocity;
                rb.angularVelocity = Vector3.Lerp(w, Vector3.Project(w, Vector3.up), 0.5f);
                Vector3 axis = Vector3.Cross(up, Vector3.up).normalized;
                rb.AddTorque(axis * (tilt * Mathf.Deg2Rad * 80f), ForceMode.Acceleration);
                rb.AddForce(Physics.gravity * Mathf.Clamp01(tilt / 10f), ForceMode.Acceleration);
            }
        }

        private void FixedUpdate()
        {
            HoldFuelReturns();
            KeepPlanted();
            if (_actors.Count == 0) return;
            bool any = false;
            foreach (var a in _actors)
                if (a.Guided && a.Go != null) { any = true; break; }
            if (!any) { _guided.Clear(); return; }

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
                    if (!a.Guided || a.Go == null || a.ShooterTop <= 0f) continue;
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

        private void Load(Actor a, Vector3[] columns, int waves)
        {
            a.Shooter = true;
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
                {
                    _fuelStill[f] = (prev.local, prev.still + dt);
                    if (a.Team == Obsidian.Number && !a.Staged && prev.still + dt > 1.2f && _gameClock - a.SpawnGameTime > a.ShootAt + 1f)
                        LogStuck(a, f, local);
                }
                else
                    _fuelStill[f] = (local, 0f);
            }
        }

        // Diagnostics for the Obsidian prefab fix: where a ball sits still in the robot while it shoots, and what it
        // is resting against (robot-local), logged once per ball, at most 16 times a run.
        private readonly HashSet<GameObject> _stuckLogged = new();

        private void LogStuck(Actor a, GameObject ball, Vector3 local)
        {
            if (_stuckLogged.Count >= 16 || !_stuckLogged.Add(ball)) return;
            var tr = a.Go.transform;
            var sb = new System.Text.StringBuilder();
            sb.Append($"[ArkansasShowcase] STUCK 5454 ball in {CurrentId} at robot-local {local:F3}; touching:");
            foreach (var c in Physics.OverlapSphere(ball.transform.position, 0.085f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (c.GetComponentInParent<RebuiltGamePieceController>() != null) { sb.Append(" [fuel]"); continue; }
                Vector3 cp = tr.InverseTransformPoint(c.ClosestPoint(ball.transform.position));
                string path = c.transform == tr ? c.name : c.transform.parent != null ? c.transform.parent.name + "/" + c.name : c.name;
                sb.Append($"\n    {c.GetType().Name} '{path}' contact {cp:F3} bounds-local {tr.InverseTransformPoint(c.bounds.center):F3} size {c.bounds.size:F3}");
            }
            Debug.Log(sb.ToString());
        }

        private void RemoveStuckFuel()
        {
            foreach (var a in _actors)
            {
                if (!a.Shooter || a.Staged || a.Go == null || a.Team != Obsidian.Number) continue;
                if (_gameClock - a.SpawnGameTime < a.ShootAt + 0.5f) continue;
                for (int i = a.Fuel.Count - 1; i >= 0; i--)
                {
                    var f = a.Fuel[i];
                    if (f == null || !_fuelStill.TryGetValue(f, out var st)) continue;
                    // Only balls riding high on the robot: fuel resting on the hopper floor waits its turn.
                    if (st.still < 0.8f || st.local.y < 0.30f || st.local.magnitude > 0.8f) continue;
                    RemoveFuel(f);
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
                if (a.Staged) SetVisible(fuel, false);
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

                if (a.Robot != null) a.Robot.IsFieldCentric = false;
                Drive(a, st);
                InputSystem.QueueStateEvent(a.Pad, a.State);
            }
        }

        private void Drive(Actor a, float st)
        {
            if (a.Driven || a.Take != null)
            {
                DriveTake(a);
                return;
            }

            bool intake = false, shoot = false, dpadUp = false, dpadDown = false, manual = false;
            Vector2 stick = Vector2.zero;
            float rot = 0f;

            switch (a.Script)
            {
                case Script.Lineup:
                    // Every intake drops together on the riser into the drop.
                    intake = Elapsed >= _swell;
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

                case Script.Staged:
                    intake = true; // agitates the fuel down into the hopper while it loads
                    break;

                case Script.Climb:
                    // scores from beside the tower, keeps shooting while it raises the climber and backs in,
                    // and stops only once it pulls itself up
                    if (st >= ClimbShootEnd) (stick, rot, dpadDown) = ClimbDrive(a, st - ClimbShootEnd);
                    shoot = st >= a.ShootAt && !a.ClimbPullSent;
                    manual = shoot;
                    break;

                case Script.Finale:
                case Script.Pass:
                    shoot = st >= a.ShootAt;
                    intake = st < a.ShootAt || (a.Plan != null && a.Plan.IntakeAlways);
                    if (shoot && a.Plan != null) (stick, rot, _) = Cruise(a);
                    // 5454 never passed its own aim / spin-up check here, so it fires in manual mode
                    // (which skips the check); the shot guide puts every ball in the hub regardless.
                    manual = shoot && a.Team == Obsidian.Number;
                    break;
            }

            if (a.Repress)
            {
                a.Repress = false;
                intake = shoot = manual = false; // dpad presses stay: the climber toggles on them
                // a stick held at a steady value is dropped the same way and never read again, so it changes
                // slightly for this frame (too small to see) and the robot picks it up on the next
                stick *= 0.97f;
                rot *= 0.97f;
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
            if (plan.Loop)
            {
                var body = a.Go.GetComponent<Rigidbody>();
                float v = body != null ? new Vector2(body.velocity.x, body.velocity.z).magnitude : 1f;
                a.Stalled = v < 0.10f ? a.Stalled + Time.deltaTime : 0f;
            }
            // On a car-like approach (steering held near the plan's heading) a waypoint it can't quite reach is
            // counted once it has driven past it, so it still starts its U-turn instead of carrying on downfield.
            bool passed = plan.Swing > 0f && a.PathIndex < plan.TurnBackFrom && Vector3.Dot(delta, a.Go.transform.forward) < 0f;
            if (!last && (delta.magnitude < (plan.Swing > 0f ? 0.6f : 0.35f) || a.Stalled > 0.5f || passed))
            {
                a.PathIndex = plan.Loop ? (a.PathIndex + 1) % plan.Path.Length : a.PathIndex + 1;
                a.Stalled = 0f;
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
                if (plan.FaceTravel)
                {
                    // intake first: crabbing sideways into fuel rides the bumper up onto it, so it eases off until
                    // it has turned to face where it is going
                    float off = Mathf.Abs(Mathf.DeltaAngle(a.Go.transform.eulerAngles.y, Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg));
                    speed *= Mathf.Lerp(1f, 0.3f, Mathf.InverseLerp(15f, 60f, off));
                }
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

        private Actor FindTeam(int team)
        {
            foreach (var a in _actors)
                if (a.Team == team && !a.Staged && a.Go != null) return a;
            return null;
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
            _camOriginalNear = cam.nearClipPlane;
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

            if (RunMode != Mode.Record && Keyboard.current != null && Keyboard.current.cKey.wasPressedThisFrame)
            {
                TakeCamera = (TakeCam)(((int)TakeCamera + 1) % 3);
                _snapCamera = true;
            }
            var c = RunMode == Mode.Record ? ComputeShot()
                : TakeCamera == TakeCam.DriverStation ? DriverStationShot()
                : TakeCamera == TakeCam.Robot ? RobotShot()
                : ComputeShot();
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
            bool inside = CurrentId == ShotId.Indexer;
            _cam.nearClipPlane = inside ? 0.01f : _camOriginalNear;
            Vector3 drift = new Vector3(Mathf.PerlinNoise(n, 1.3f) - 0.5f, Mathf.PerlinNoise(2.1f, n) - 0.5f, Mathf.PerlinNoise(n, 4.7f) - 0.5f) * (inside ? 0.004f : 0.03f);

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
                bool cold = Elapsed < _drop;
                _vignette.intensity.overrideState = cold || Elapsed >= EndCardStart;
                _vignette.intensity.value = cold ? Mathf.Lerp(0.55f, 0.38f, Mathf.InverseLerp(_coldStart, _drop, Elapsed)) : 0.42f;
            }
        }

        // Drive view for takes: from over the blue driver station wall, panning part way toward the driven robot.
        private CamShot DriverStationShot()
        {
            Vector3 look = new Vector3(2.5f, 0.3f, 0f);
            var a = CamTarget();
            if (a != null) look = Vector3.Lerp(look, a.Go.transform.position, 0.6f);
            return new CamShot { Pos = new Vector3(9.6f, 2.6f, 0f), Look = look, Fov = 62f, Follow = 0.3f };
        }

        // The robot the take cameras watch: the one being driven (before GO, the one that will be), or in a preview
        // the first robot replaying a take. Robots loading off camera don't count.
        private Actor CamTarget()
        {
            Actor pick = null;
            foreach (var a in _actors)
            {
                if (a.Go == null || a.Staged) continue;
                if (a.Driven) return a;
                if (pick == null && (RunMode == Mode.DriveTake ? a.Team == TakeTeam : a.Take != null)) pick = a;
            }
            return pick;
        }

        private const float ChaseBack = 3.0f, ChaseHeight = 1.5f, ChaseLookAhead = 1.6f, ChaseTurnTime = 0.25f;
        private float _chaseYaw, _chaseYawVel;
        private readonly RaycastHit[] _chaseHits = new RaycastHit[64]; // room for loose fuel along the ray

        // Drive view for takes, robot-centric: behind the robot, turning with it (a little behind its turns so the
        // physics wobble doesn't shake the picture). Pulled in when a wall or the trench is between the camera and it.
        private CamShot RobotShot()
        {
            var a = CamTarget();
            if (a == null) return ComputeShot();
            var tr = a.Go.transform;
            float yaw = tr.eulerAngles.y;
            _chaseYaw = _snapCamera ? yaw : Mathf.SmoothDampAngle(_chaseYaw, yaw, ref _chaseYawVel, ChaseTurnTime, Mathf.Infinity, _editDt);
            if (_snapCamera) _chaseYawVel = 0f;

            Vector3 fwd = Quaternion.Euler(0f, _chaseYaw, 0f) * Vector3.forward;
            Vector3 pivot = tr.position + Vector3.up * 0.5f;
            Vector3 pos = tr.position - fwd * ChaseBack + Vector3.up * ChaseHeight;

            // Only the field itself blocks the view: robots and fuel all carry rigidbodies.
            Vector3 d = pos - pivot;
            float len = d.magnitude, clear = len;
            int n = Physics.RaycastNonAlloc(pivot, d / len, _chaseHits, len, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
                if (_chaseHits[i].collider.attachedRigidbody == null && _chaseHits[i].distance < clear) clear = _chaseHits[i].distance;
            if (clear < len) pos = pivot + d / len * Mathf.Max(0.5f, clear - 0.2f);

            Vector3 look = tr.position + fwd * ChaseLookAhead + Vector3.up * 0.35f;
            return new CamShot { Pos = pos, Look = look, Fov = 70f, Follow = 0.08f };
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

                // ---------------------------------------------------- 5454 climb: scoring from the side, then the climb
                case ShotId.ClimbObsidian:
                {
                    Vector3 p = PosOf(Script.Climb, _climbStart);
                    Vector3 hub = HubTarget();
                    // scoring: wide, from past the rung's end, the arcs crossing to the hub
                    Vector3 shootPos = p + new Vector3(Mathf.Lerp(-1.55f, -1.30f, s), 1.05f, _climbSide * 2.40f);
                    Vector3 shootLook = Vector3.Lerp(p + Vector3.up * 0.6f, hub, 0.40f);
                    // climbing: from the field side, square to the rung: the hook rides up, the rung slides in, it lifts
                    Vector3 hook = new Vector3(p.x, 0f, _climbSpot.z) + new Vector3(0f, 0f, -_climbSide * 0.29f);
                    Vector3 climbPos = hook + new Vector3(-1.85f, 0.55f, _climbSide * 0.80f);
                    Vector3 climbLook = new Vector3(hook.x, p.y + 0.55f, Mathf.Lerp(p.z, hook.z, 0.6f));
                    float k = Smooth((ShotTime - (ClimbShootEnd - 0.3f)) / 1.1f);
                    c.Pos = Vector3.Lerp(shootPos, climbPos, k);
                    c.Look = Vector3.Lerp(shootLook, climbLook, k);
                    c.Fov = Mathf.Lerp(50f, 38f, k);
                    c.Focus = Vector3.Lerp(p + Vector3.up * 0.5f, hook + Vector3.up * 0.6f, k);
                    c.Aperture = Mathf.Lerp(8f, 3.5f, k);
                    c.FocalLength = 55f;
                    c.Follow = 0.15f;
                    break;
                }

                // ---------------------------------------------------- solo scoring
                case ShotId.SoloBomb:
                {
                    // from behind 16, low: the stream arcs away over the robot into the hub
                    Vector3 p = PosOf(Script.Finale, new Vector3(5.55f, 0f, -0.55f));
                    Vector3 hub = HubTarget();
                    c.Pos = p + Vector3.Lerp(new Vector3(1.55f, 0.42f, -1.65f), new Vector3(1.20f, 0.55f, -1.30f), s);
                    c.Look = Vector3.Lerp(p + Vector3.up * 0.55f, hub, Mathf.Lerp(0.35f, 0.50f, s));
                    c.Fov = 50f;
                    c.Focus = p + Vector3.up * 0.4f;
                    c.Aperture = 6f;
                    c.FocalLength = 40f;
                    break;
                }
                case ShotId.SoloBreakaway:
                {
                    // from beside the hub, looking back at 3937: the shots come at us and drop in past the lens
                    Vector3 p = PosOf(Script.Finale, new Vector3(5.45f, 0f, 0.85f));
                    Vector3 hub = HubTarget();
                    c.Pos = Vector3.Lerp(hub + new Vector3(0.90f, -1.45f, 1.90f), hub + new Vector3(0.75f, -1.30f, 1.55f), s);
                    c.Look = Vector3.Lerp(p + Vector3.up * 0.6f, hub, 0.25f);
                    c.Fov = 50f;
                    c.Focus = p + Vector3.up * 0.4f;
                    c.Aperture = 6f;
                    c.FocalLength = 40f;
                    break;
                }

                // ---------------------------------------------------- score + pass: over the -z sideline, below the rafters, all three in
                case ShotId.ScorePass:
                {
                    Vector3 sum = Vector3.zero;
                    int n = 0;
                    foreach (var a in _actors)
                    {
                        if (a.Staged || a.Go == null) continue;
                        sum += a.Go.transform.position;
                        n++;
                    }
                    Vector3 mid = n > 0 ? sum / n : new Vector3(4.2f, 0f, 0.5f);
                    c.Pos = Vector3.Lerp(new Vector3(5.40f, 3.60f, -5.70f), new Vector3(4.70f, 3.40f, -5.40f), s);
                    c.Look = mid + Vector3.up * 0.5f;
                    c.Fov = 56f;
                    c.Follow = 0.45f;
                    break;
                }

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
                    // high over the -z sideline: 5454 drives away to the far corner, 3937 toward us to the near one
                    c.Pos = Vector3.Lerp(new Vector3(5.20f, 2.30f, -5.40f), new Vector3(6.00f, 2.10f, -5.20f), s);
                    c.Look = Vector3.Lerp(new Vector3(5.80f, 0.60f, 1.30f), new Vector3(6.10f, 0.60f, 1.60f), s);
                    c.Fov = 54f;
                    break;

                case ShotId.Indexer:
                {
                    // inside 3937's hopper, looking down the feed into the indexer, riding with the robot
                    var brk = FindTeam(Breakaway.Number);
                    if (brk == null) goto case ShotId.FinaleBehind;
                    var tr = brk.Go.transform;
                    c.Pos = tr.TransformPoint(new Vector3(0f, 0.47f, Mathf.Lerp(0.46f, 0.40f, s)));
                    c.Look = tr.TransformPoint(new Vector3(0.05f, 0.24f, 0.02f));
                    c.Fov = 78f;
                    break;
                }

                case ShotId.FinaleCrane:
                {
                    // from just behind the hub, rising and pulling back on the field's axis: both corners stay in
                    float uc = Smooth(Mathf.Clamp01(ShotTime / 8f));
                    c.Pos = Vector3.Lerp(new Vector3(3.00f, 2.70f, 0.90f), new Vector3(1.40f, 4.40f, -0.40f), uc);
                    c.Look = Vector3.Lerp(new Vector3(6.50f, 0.80f, 0.50f), new Vector3(6.20f, 0.30f, 0.00f), uc);
                    c.Fov = 56f;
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

            _yeah1 = MakeText("Yeah1", 230f, Color.white, TextAlignmentOptions.Center, 8f);
            _yeah2 = MakeText("Yeah2", 230f, Color.white, TextAlignmentOptions.Center, 8f);
            foreach (var (t, x) in new[] { (_yeah1, -330f), (_yeah2, 330f) })
            {
                t.text = "YEAH";
                var rt = t.rectTransform;
                rt.SetParent(root, false);
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(800f, 280f);
                rt.anchoredPosition = new Vector2(x, 0f);
                SetAlpha(t, 0f);
            }

            _flash = FullScreen(root, "Flash", Color.white);
            _finalFade = FullScreen(root, "FinalFade", Color.black);
            if (RunMode != Mode.Record) BuildTakeHud(root);
        }

        private TextMeshProUGUI _hudInfo, _hudTime, _hudCount, _hudHelp;

        private void BuildTakeHud(Transform root)
        {
            TextMeshProUGUI Hud(string name, float size, TextAlignmentOptions align, Vector2 anchor, Vector2 pos, Vector2 box)
            {
                var t = MakeText(name, size, Color.white, align, 2f);
                var rt = t.rectTransform;
                rt.SetParent(root, false);
                rt.anchorMin = rt.anchorMax = rt.pivot = anchor;
                rt.sizeDelta = box;
                rt.anchoredPosition = pos;
                return t;
            }
            _hudInfo = Hud("TakeInfo", 30f, TextAlignmentOptions.TopLeft, new Vector2(0f, 1f), new Vector2(40f, -16f), new Vector2(1500f, 50f));
            _hudTime = Hud("TakeTime", 30f, TextAlignmentOptions.TopRight, new Vector2(1f, 1f), new Vector2(-40f, -16f), new Vector2(600f, 50f));
            _hudCount = Hud("TakeCount", 260f, TextAlignmentOptions.Center, new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(900f, 320f));
            _hudHelp = Hud("TakeHelp", 24f, TextAlignmentOptions.BottomLeft, Vector2.zero, new Vector2(40f, 14f), new Vector2(1700f, 40f));
        }

        private void UpdateTakeHud(float t)
        {
            string label = TakeSegment;
            foreach (var seg in Segments)
                if (seg.shot.ToString() == TakeSegment) label = seg.label;
            bool driving = RunMode == Mode.DriveTake;
            float toGo = _holdLeft + (_takeGoAt - t);
            bool live = toGo <= 0f;
            string noPad = driving && DriverPad() == null ? "   <color=#ff4060>NO CONTROLLER FOUND</color>" : "";
            _hudInfo.text = driving
                ? $"{(live ? "<color=#ff2040>REC</color>" : "READY")}   DRIVING {TakeTeam}  |  {label.ToUpper()}{noPad}"
                : $"PREVIEW  |  {label.ToUpper()}";
            _hudTime.text = live ? $"{Mathf.Max(0f, _takeEndAt - t):F1}s LEFT" : "";
            _hudCount.text = !driving ? "" : toGo > 0f ? Mathf.CeilToInt(toGo).ToString() : "GO";
            SetAlpha(_hudCount, toGo > 0f ? 0.9f : Mathf.Clamp01((toGo + 0.6f) / 0.3f));
            string Cam(TakeCam cam, string name) => TakeCamera == cam ? $"<color=#ffd040>[{name}]</color>" : name;
            string cams = $"C: CAMERA  {Cam(TakeCam.Shot, "SHOT")}  {Cam(TakeCam.DriverStation, "DRIVER STATION")}  {Cam(TakeCam.Robot, "ROBOT")}";
            _hudHelp.text = driving ? cams + "      STOP PLAY MODE TO THROW THE TAKE AWAY" : cams;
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

            // team names in white (navy 16 vanished on the dark field), each over a bar in its team colour
            var teams = new[] { Obsidian, BombSquad, Breakaway };
            for (int i = 0; i < teams.Length; i++)
            {
                float x = (i - 1) * 560f;
                var name = MakeText("Team" + teams[i].Number, 46f, Color.white, TextAlignmentOptions.Center, 10f);
                name.text = $"{teams[i].Number} {teams[i].Name}";
                name.fontStyle = FontStyles.Bold;
                name.fontMaterial.SetColor("_UnderlayColor", new Color(0f, 0f, 0f, 0.9f));
                AddElement(_endCard, name.gameObject, center, center, new Vector2(x, -92f), new Vector2(540f, 60f), 0.3f + 0.08f * i, 0f);
                var bar = MakeImage("TeamBar" + teams[i].Number, teams[i].Accent, out _);
                AddElement(_endCard, bar, center, center, new Vector2(x, -130f), new Vector2(380f, 9f), 0.36f + 0.08f * i, 0f);
            }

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
            float bars = t < _drop ? coldBars
                : t < EndCardStart ? Mathf.Lerp(coldBars, actionBars, EaseOutCubic(Mathf.Clamp01((t - _drop) / 0.5f)))
                : Mathf.Lerp(actionBars, coldBars, EaseOutCubic(Mathf.Clamp01((t - EndCardStart) / 0.8f)));
            _barTop.sizeDelta = new Vector2(0f, bars);
            _barBottom.sizeDelta = new Vector2(0f, bars);

            // Fade: opens on black and fades in through the cold open.
            float fade = t < _drop ? Mathf.Lerp(1f, 0f, Smooth(Mathf.InverseLerp(0.15f, _fadeInEnd, t))) : 0f;
            SetAlpha(_fade, fade);

            SetAlpha(_finalFade, Mathf.Clamp01((t - FinalFadeStart) / (TotalDuration - FinalFadeStart - 0.05f)));

            float flash = 0f;
            foreach (var (at, peak, decay) in _flashes)
            {
                if (t < at) continue;
                flash = Mathf.Max(flash, peak * (1f - Mathf.Clamp01((t - at - 0.02f) / decay)));
            }
            SetAlpha(_flash, flash);

            float y1 = 0f, y2 = 0f, s1 = 1f, s2 = 1f;
            foreach (var w in YeahWords)
            {
                float outAt = w[1] + 0.55f;
                if (t < w[0] || t > outAt + 0.25f) continue;
                float o = 1f - Mathf.Clamp01((t - outAt) / 0.25f);
                y1 = Mathf.Clamp01((t - w[0]) / 0.04f) * o;
                y2 = Mathf.Clamp01((t - w[1]) / 0.04f) * o;
                s1 = Mathf.Lerp(1.35f, 1f, EaseOutCubic((t - w[0]) / 0.16f));
                s2 = Mathf.Lerp(1.35f, 1f, EaseOutCubic((t - w[1]) / 0.16f));
            }
            SetAlpha(_yeah1, y1);
            SetAlpha(_yeah2, y2);
            _yeah1.rectTransform.localScale = Vector3.one * s1;
            _yeah2.rectTransform.localScale = Vector3.one * s2;

            // Title sequence
            bool titleOn = t >= 0.35f && t < _drop;
            if (_title.Root.activeSelf != titleOn) _title.Root.SetActive(titleOn);
            if (titleOn)
            {
                _title.Elements[0].Group.alpha = 0f; // no opening text: the video just fades in

                float main = EaseOutCubic(Mathf.Clamp01((t - _titleIn) / 0.9f));
                float mainOut = Mathf.Clamp01((_drop - 0.05f - t) / 0.12f);
                _title.Elements[1].Group.alpha = main * mainOut;
                _tiMain.characterSpacing = Mathf.Lerp(70f, 10f, main);
                _title.Elements[1].Rect.localScale = Vector3.one * Mathf.Lerp(1.08f, 1f, main) * Mathf.Lerp(1f, 1.04f, Mathf.InverseLerp(_swell, _drop, t));

                float sub = EaseOutCubic(Mathf.Clamp01((t - _titleIn - 0.45f) / 0.7f));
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
                SetAlpha(_ecDim, Mathf.Lerp(0f, 0.68f, Smooth(Mathf.Clamp01(lt / 1.0f))));
                foreach (var el in _endCard.Elements)
                {
                    float a = EaseOutCubic(Mathf.Clamp01((lt - el.Delay) / 0.7f));
                    el.Group.alpha = a;
                    el.Rect.localScale = Vector3.one * Mathf.Lerp(1.06f, 1f, a);
                }
                _ecTitle.characterSpacing = Mathf.Lerp(40f, 8f, EaseOutCubic(Mathf.Clamp01((lt - 0.12f) / 0.9f)));
            }

            if (_hudInfo != null) UpdateTakeHud(t);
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
            if (_cam != null) { _cam.fieldOfView = _camOriginalFov; _cam.nearClipPlane = _camOriginalNear; }
            if (_camData != null) _camData.renderPostProcessing = _camDataHadPost;
            if (_gameGui != null) _gameGui.SetActive(_gameGuiWasActive);
            if (_uiRoot != null) Destroy(_uiRoot);
            if (_volumeGo != null) Destroy(_volumeGo);
            if (_profile != null) Destroy(_profile);
            DespawnAll(includeStaged: true);
        }
    }
}
