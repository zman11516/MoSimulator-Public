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

        /// <summary>A recording's cuts, for the edit timeline: each clip's name and the frame it starts on
        /// (Time.renderedFrameCount, which the recorder turns into frames of the video). One per shot, and the end card.</summary>
        public readonly List<(string name, int renderedFrame)> Cuts = new();
        private bool _endCardCut;

        /// <summary>A shot's name in the edit timeline.</summary>
        public static string ShotLabel(ShotId id) => id switch
        {
            ShotId.Presents => "Cold open - 5454 presents",
            ShotId.ColdDolly => "Cold open - lineup dolly",
            ShotId.ColdPush => "Cold open - push in",
            ShotId.Title => "Title",
            ShotId.HeroObsidian => "5454 hero orbit",
            ShotId.IntakeObsidian => "5454 intake run",
            ShotId.ClimbObsidian => "5454 score + climb",
            ShotId.HeroBomb => "16 hero orbit",
            ShotId.IntakeBomb => "16 intake run",
            ShotId.SoloBomb => "16 scoring",
            ShotId.HeroBreakaway => "3937 hero orbit",
            ShotId.TrenchBreakaway => "3937 trench run",
            ShotId.SoloBreakaway => "3937 scoring",
            ShotId.ScorePass => "Score + pass",
            ShotId.FinaleBehind => "Finale - fuel follow",
            ShotId.Indexer => "Finale - indexer (slow motion)",
            ShotId.FinaleCrane => "Finale - crane",
            _ => id.ToString(),
        };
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
        private static readonly ShotId[] SegmentContinuations = { ShotId.ColdDolly, ShotId.ColdPush, ShotId.Title }; // the last three clips are driven apart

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
            (ShotId.FinaleBehind,    "Fuel follow (16)",          new[] { 16 }),
            (ShotId.Indexer,         "Finale indexer",            new[] { 3937 }),
            (ShotId.FinaleCrane,     "Finale crane",              new[] { 5454, 16, 3937 }),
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
            new Shot { Id = ShotId.ColdDolly,       Start = B(1),   End = B(5) },     // (the push-in after it is cut)
            new Shot { Id = ShotId.Title,           Start = B(5),   End = B(8) },     // title on the intro's last bars
            new Shot { Id = ShotId.HeroObsidian,    Start = B(8),   End = B(10) },    // the drop: song 6.06s
            new Shot { Id = ShotId.IntakeObsidian,  Start = B(10),  End = B(13) },
            new Shot { Id = ShotId.ClimbObsidian,   Start = B(13),  End = B(22) },    // scores its hopper, then climbs
            new Shot { Id = ShotId.HeroBomb,        Start = B(22),  End = B(24) },
            new Shot { Id = ShotId.IntakeBomb,      Start = B(24),  End = B(27) },
            new Shot { Id = ShotId.SoloBomb,        Start = B(27),  End = B(30) },
            new Shot { Id = ShotId.HeroBreakaway,   Start = B(30),  End = B(32) },
            new Shot { Id = ShotId.TrenchBreakaway, Start = B(32),  End = B(35) },
            new Shot { Id = ShotId.SoloBreakaway,   Start = B(35),  End = B(38) },
            new Shot { Id = ShotId.ScorePass,       Start = B(38),  End = B(44) },
            new Shot { Id = ShotId.FinaleBehind,    Start = B(44),  End = B(50) + 2.5f }, // + 2.5 s from the crane    // the fuel follow (hero time moved here)
            new Shot { Id = ShotId.Indexer,         Start = B(50) + 2.5f, End = B(54) + 2.5f },    // inside 3937's hopper, slow motion
            new Shot { Id = ShotId.FinaleCrane,     Start = B(54) + 2.5f, End = 53.06f },
        };

        // ---- Vivaldi, "Winter" I (guitar version), from its start. Every cut sits on a measured note attack: the
        // first note (0.86), the two loud hits (6.11, 14.69), and through the loud parts the first beat of a bar,
        // which the recording marks every 1.667s (27.19, 28.86, 30.53 ... 42.20, 43.86, 45.53, 48.87). The big
        // section arrives on its loudest accent (27.19), the score + pass on the run of accents after the breath
        // (37.18), and the end card on the strongest accent of the closing run (54.90); it ends on 61.57.
        private static readonly Shot[] VivaldiShots =
        {
            new Shot { Id = ShotId.Presents,        Start = 0f,     End = 0.86f },    // first note
            new Shot { Id = ShotId.ColdDolly,       Start = 0.86f,  End = 3.94f },
            new Shot { Id = ShotId.Title,           Start = 3.94f,  End = 6.11f },
            new Shot { Id = ShotId.HeroObsidian,    Start = 6.11f,  End = 8.50f },    // first hit
            new Shot { Id = ShotId.IntakeObsidian,  Start = 8.50f,  End = 11.79f },
            new Shot { Id = ShotId.ClimbObsidian,   Start = 11.79f, End = 18.66f },   // second hit (14.69) while it scores
            new Shot { Id = ShotId.HeroBomb,        Start = 18.66f, End = 20.68f },
            new Shot { Id = ShotId.IntakeBomb,      Start = 20.68f, End = 23.26f },
            new Shot { Id = ShotId.SoloBomb,        Start = 23.26f, End = 25.76f },
            new Shot { Id = ShotId.HeroBreakaway,   Start = 25.76f, End = 28.30f },
            new Shot { Id = ShotId.TrenchBreakaway, Start = 28.30f, End = 31.64f },
            new Shot { Id = ShotId.SoloBreakaway,   Start = 31.64f, End = 34.95f },
            new Shot { Id = ShotId.ScorePass,       Start = 34.95f, End = 39.97f },
            new Shot { Id = ShotId.FinaleBehind,    Start = 39.97f, End = 48.03f },   // the fuel follow (hero time moved here)
            new Shot { Id = ShotId.Indexer,         Start = 48.03f, End = 51.37f },   // slow motion
            new Shot { Id = ShotId.FinaleCrane,     Start = 51.37f, End = 61.57f },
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
                _flashes.Add((B(22), 0.55f, 0.22f));
                _flashes.Add((B(30), 0.55f, 0.22f));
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
            Idle, Lineup, Hero, HeroClimbFlex, Drive, Climb, Finale, Pass, Staged,
            ToTower,    // 5454 in the finale, hopper empty: on its way to the climb spot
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
            public float FinishBy;          // edit time: a path that doesn't loop is paced to end by then (0 = Speed throughout)
            public float Reach = 0.35f;     // m: a waypoint counts as reached this close (below 0.35, also once driven past)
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
            public float EmptyFor;          // 5454 finale: game seconds with no fuel left aboard
            public float StowedAt = -1f;    // 5454 last clip: when it pulled its intake in to climb (st)
            public bool IntakeOut;          // 5454 in the score + pass: intake arm held out the whole clip (KeepIntakeOut)
            public bool HoldLoad;           // staged: its fuel waits until the intake arm is out (see Stage)
            public float IntakeLostFor;     // game seconds the robot hasn't seen an intake trigger held for it
            public int IntakeLostFrames;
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
        private readonly HashSet<Rigidbody> _fieldFuel = new(); // the bodies in _fuelSnapshots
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
                // The game detached its preloads into the field fuel where it started (RebuiltSpawnInitializer):
                // left there they'd be a clump on the field in every shot (and snapshotted as field fuel).
                if (existing is RebuiltRobotBase rebuiltExisting && rebuiltExisting.preloads != null)
                    foreach (var preload in rebuiltExisting.preloads)
                    {
                        if (preload == null || preload.transform.IsChildOf(existing.transform)) continue;
                        preload.SetActive(false);
                        Destroy(preload);
                    }
                existing.gameObject.SetActive(false);
                ForgetRobot(existing.gameObject);
                Destroy(existing.gameObject);
            }
            yield return null;

            SnapshotFieldFuel();
            _robotParent = rsc.transform;

            SetupCamera();
            SetupPost();
            SetupLightShow();
            BuildOverlay();
            SetupMusic();
            AudioListener.pause = true; // only the music is heard (see UpdateMusic)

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
            UpdateLightShow();

            // Let the lineup settle on the carpet, then wait for the recorder so frame 0 is beat 0.
            yield return new WaitForSeconds(0.4f);
            // The song's audio data has to be decoded before it plays: the clip isn't preloaded, and played straight
            // away it ran silent (in time, but with no sound) for the first 6 seconds of the recording.
            if (Music != null && Music.loadState != AudioDataLoadState.Loaded)
            {
                Music.LoadAudioData();
                float loadStart = Time.realtimeSinceStartup;
                while (Music.loadState != AudioDataLoadState.Loaded && Music.loadState != AudioDataLoadState.Failed &&
                       Time.realtimeSinceStartup - loadStart < 20f)
                    yield return null;
                if (Music.loadState != AudioDataLoadState.Loaded)
                    Debug.LogWarning($"[ArkansasShowcase] The music didn't load ({Music.loadState}): the start may be silent");
            }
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
                    UpdateLightShow();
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
                if (RunMode == Mode.Record && !_endCardCut && Elapsed >= EndCardStart)
                {
                    _endCardCut = true;
                    Cuts.Add(("End card", Time.renderedFrameCount));
                }
                RunPending();
                UpdateTimeScale();
                QuietOutposts();
                UpdateFuelFollow();
                FreezeFarFuel();
                UpdateActors();
                UpdateCamera();
                UpdateLightShow();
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
            ThawFuel();
            RemoveStuckFuel();
            _shot = index;
            _snapCamera = true;
            var shot = Shots[index];
            if (RunMode == Mode.Record) Cuts.Add((ShotLabel(shot.Id), Time.renderedFrameCount));
            if (shot.Id != ShotId.ScorePass) RemoveZoneFuel();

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
                    Deploy(ShotId.HeroObsidian, Obsidian.Number, Script.HeroClimbFlex);
                    break;
                case ShotId.IntakeObsidian:
                {
                    // curves in from the +z side toward the field's centre line, deep through the middle of the fuel
                    var f = FuelArea();
                    float e = f.extents.z;
                    SpawnDriver(ShotId.IntakeObsidian, Obsidian.Number, new DrivePlan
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
                    Deploy(ShotId.HeroBomb, BombSquad.Number, Script.Hero);
                    break;
                case ShotId.IntakeBomb:
                {
                    // curves in from the -z side toward the centre line, deep through the middle of the fuel
                    var f = FuelArea();
                    float e = f.extents.z;
                    var bomb = SpawnDriver(ShotId.IntakeBomb, BombSquad.Number, new DrivePlan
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
                    if (bomb != null) bomb.Planted = true; // it beached itself on a clump of fuel in the middle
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
                    Deploy(ShotId.HeroBreakaway, Breakaway.Number, Script.Hero);
                    break;
                case ShotId.TrenchBreakaway:
                {
                    // straight through the trench, then curving in toward the centre line, deep into the fuel
                    var f = FuelArea();
                    float e = f.extents.z;
                    SpawnDriver(ShotId.TrenchBreakaway, Breakaway.Number, new DrivePlan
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
                {
                    // 16 from the fuel follow leaves with the cut: the crane brings a full one in at its own spot
                    var followBomb = FindTeam(BombSquad.Number);
                    if (followBomb != null) { DespawnActor(followBomb); _actors.Remove(followBomb); }
                    _swapPose.Remove(BombSquad.Number);
                }
                    SwapInFull(ShotId.Indexer, Breakaway.Number);
                    break;
                case ShotId.FinaleCrane:
                    // all three swapped for full ones where they stand; 5454 shoots its fresh hopper empty, then
                    // drives to the tower and climbs (FinaleClimb)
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
                    // 16 starts empty in the neutral zone, drives into the followed ball at the edge of the centre
                    // fuel, and fires it at the hub as it backs away (UpdateFuelFollow); the camera rides the ball
                    _followBall = PickFollowBall();
                    var bomb = Deploy(ShotId.FinaleBehind, BombSquad.Number, Script.Drive);
                    if (bomb.Go != null && _followBall != null)
                    {
                        Vector3 b = _followBall.transform.position;
                        bomb.Plan = new DrivePlan
                        {
                            // into the followed ball, on deep through the fuel filling its hopper, a step across,
                            // then back out toward the hub, firing (UpdateFuelFollow)
                            // then back over the bump into the alliance zone, and it scores from beside the hub
                            Path = FuelFollowPath(b),
                            Yaw = 270f, IntakeAlways = true, Speed = 0.8f, Reach = 0.2f, // about 2.6 m/s (it was 0.5, ~1 m/s: too slow)
                        };
                        bomb.ShootAt = float.PositiveInfinity;
                        bomb.Guided = true; // into the hub
                        bomb.Planted = true; // ploughs through the fuel instead of riding up on it
                    }
                    break;
                }

                // ---- 5454 and 16 score while 3937 roams the fuel passing to 5454, which roams where the passes land
                case ShotId.ScorePass:
                {
                    DespawnAll();
                    ResetFieldFuel();
                    var obs = Deploy(ShotId.ScorePass, Obsidian.Number, Script.Finale);
                    obs.IntakeOut = true; // out the whole clip, rollers running
                    obs.Planted = true;   // the first leg runs into the zone fuel, where it rode up on the balls
                    obs.Plan = new DrivePlan
                    {
                        Path = ScorePassRoute, Yaw = 270f, FaceTravel = true, IntakeAlways = true,
                        Reach = 0.15f, // keeps to the drawn line instead of cutting inside it
                        FinishBy = shot.End - 0.3f, // the whole route in the clip, parked by the tower as it ends
                    };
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
                    ScatterZoneFuel();
                    break;
                }
            }

            if (IsSegmentStart(shot.Id)) BeginSegment(shot.Id);
        }

        // =====================================================================================
        // Driven takes
        // A take whose robot never moved (no stick, no triggers: saved without being driven) is left out, so the
        // robot runs its script instead of standing still the whole clip.
        private static bool Moves(ShowcaseTake take)
        {
            foreach (var x in take.Samples)
                if (Mathf.Abs(x.Lx) > 0.05f || Mathf.Abs(x.Ly) > 0.05f || Mathf.Abs(x.Rx) > 0.05f || x.Lt > 0.1f || x.Rt > 0.1f) return true;
            Debug.LogWarning($"[ArkansasShowcase] Take {take.Segment}_{take.Team} has no driving in it; the robot runs its script instead");
            return false;
        }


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
                else if (Takes != null && Takes.TryGetValue(ShowcaseTake.Key(segment, a.Team), out var take) && take.Samples.Count > 1 && Moves(take))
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
            if (CurrentId == ShotId.ClimbObsidian || IsFinaleShot(CurrentId)) SetClimberHeight(a);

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
            FindRung();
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
            // the hero and intake clips start empty, but their robots are still spawned off camera first, so they
            // have landed and settled before the cut (spawned on camera, they dropped onto the field)
            (ShotId.HeroObsidian, 5454), (ShotId.IntakeObsidian, 5454),
            (ShotId.HeroBomb, 16), (ShotId.IntakeBomb, 16),
            (ShotId.HeroBreakaway, 3937), (ShotId.TrenchBreakaway, 3937),
            (ShotId.ClimbObsidian, 5454),
            (ShotId.SoloBomb, 16),
            (ShotId.SoloBreakaway, 3937),
            (ShotId.ScorePass, 5454), (ShotId.ScorePass, 16), (ShotId.ScorePass, 3937),
            (ShotId.FinaleBehind, 16), // the fuel follow: 16 alone (5454 and 3937 come back for the indexer and the crane)
            (ShotId.Indexer, 3937),   // a second, full 3937 swapped in on the cut into its hopper
            // and full ones for all three on the cut to the crane: by then the finale hoppers are low
            (ShotId.FinaleCrane, 5454), (ShotId.FinaleCrane, 16), (ShotId.FinaleCrane, 3937),
        };

        // the crane's robots load while the indexer shot runs in slow motion, so they start earlier
        private static bool StartsEmpty(ShotId s) =>
            s == ShotId.HeroObsidian || s == ShotId.IntakeObsidian || s == ShotId.HeroBomb || s == ShotId.IntakeBomb ||
            s == ShotId.HeroBreakaway || s == ShotId.TrenchBreakaway;

        // the hero and intake clips, and 16 in the fuel follow (it picks up the followed ball from empty)
        private static bool Empty(ShotId s, int team) => StartsEmpty(s) || (s == ShotId.FinaleBehind && team == BombSquad.Number);

        private static float LeadFor(ShotId shot) => shot == ShotId.FinaleCrane ? 4.6f : StageLead;

        private static readonly Vector3[] StageCandidates =
        {
            new Vector3(-5.90f, 0.02f, -2.70f), new Vector3(-5.90f, 0.02f, -1.20f), new Vector3(-5.90f, 0.02f, 1.40f),
            new Vector3(-5.90f, 0.02f, 2.80f), new Vector3(-6.60f, 0.02f, -3.10f), new Vector3(-6.60f, 0.02f, 3.10f),
        };

        private readonly bool[] _stageSlotUsed = new bool[6];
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
            else if (a.Team == BombSquad.Number) Load(a, BombSquadColumns, FuelWaves + 2); // it came out short of full (a wave only fills empty slots, so extra waves can't overfill)
            else Load(a, BreakawayColumns, a.StagedFor == ShotId.Indexer ? FuelWaves - 1 : FuelWaves + 1); // the indexer close-up: packed full it jammed
        }

        private void Stage(ShotId shot, int team)
        {
            if (LeftOut(shot, team)) return;
            int slot = Array.IndexOf(_stageSlotUsed, false);
            if (slot < 0) { Debug.LogWarning($"[ArkansasShowcase] No free staging spot for {team} ({shot})"); return; }
            var (_, yaw) = DeployPose(shot, team);
            bool empty = Empty(shot, team);
            var a = Spawn(team, PrefabOf(team), StageSpot(slot), yaw, Script.Staged, keepPreloads: team != Obsidian.Number && !empty);
            if (a.Go == null) return;
            _stageSlotUsed[slot] = true;
            a.Staged = true;
            a.StagedFor = shot;
            a.StageSlot = slot;
            if (!empty) LoadFor(a);
            // 5454's arm slides out under its hopper: loaded first, the fuel jammed it nearly stowed and it stayed
            // there through the clip. So the arm goes out first and the fuel drops in once it is there.
            if (IntakeOutFor(shot, team))
            {
                a.IntakeOut = true;
                a.HoldLoad = true;
            }
            SetVisible(a, false);
        }

        private static bool IntakeOutFor(ShotId shot, int team) => shot == ShotId.ScorePass && team == Obsidian.Number;

        private const float HoldLoadMax = 1.0f; // game seconds a staged robot's fuel waits for the arm at most

        private static readonly System.Reflection.FieldInfo BombSquadIntakeDeployedField =
            typeof(BombSquad).GetField("_intakeDeployed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo BreakawayIntakeDeployedField =
            typeof(Breakaway).GetField("_intakeDeployed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo ObsidianTurretField =
            typeof(Obsidian).GetField("turret", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo IntakeDeployedField =
            typeof(Obsidian).GetField("_intakeDeployed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo AgitateField =
            typeof(Obsidian).GetField("agitateWhileShooting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo IntakeDeployedDistanceField =
            typeof(Obsidian).GetField("intakeDeployedDistance", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.MethodInfo IntakePositionMethod =
            typeof(Obsidian).GetMethod("IntakePosition", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // Every frame (the robot's Init clears it after the spawn): 5454's arm stays deployed whatever happens to
        // the intake trigger, and it doesn't agitate (stroking the arm back in while it shoots without the trigger).
        private static void KeepIntakeOut(Actor a)
        {
            if (!(a.Robot is Obsidian obs)) return;
            IntakeDeployedField?.SetValue(obs, true);
            AgitateField?.SetValue(obs, false);
        }

        // The last clip: 5454 agitates its hopper while it shoots out what's left (the arm out, stroking in and
        // out), so the balls in the pockets roll back to the rollers before it leaves to climb.
        private static void AgitateHopper(Actor a)
        {
            if (!(a.Robot is Obsidian obs)) return;
            IntakeDeployedField?.SetValue(obs, true);
            AgitateField?.SetValue(obs, true);
        }

        private static bool IntakeArmOut(Actor a)
        {
            if (!(a.Robot is Obsidian obs) || IntakePositionMethod == null) return true;
            float pos = (float)IntakePositionMethod.Invoke(obs, null);
            float deployed = IntakeDeployedDistanceField != null ? (float)IntakeDeployedDistanceField.GetValue(obs) : 0f;
            return Mathf.Abs(pos - deployed) < 1.5f; // inches
        }

        // A held trigger is lost at times when another robot spawns (see Spawn), and the robot never reads it again.
        // A robot that should be intaking but hasn't seen the trigger for a moment lets go for a frame and presses
        // again. Counted in frames too, so a slow preview doesn't keep letting go before the press arrives.
        private static void WatchIntake(Actor a)
        {
            if (a.Repress || !(a.Robot is RebuiltRobotBase rr) || rr.IntakeAction == null) return;
            if (rr.IntakeAction.IsPressed())
            {
                a.IntakeLostFor = 0f;
                a.IntakeLostFrames = 0;
                return;
            }
            a.IntakeLostFor += Time.deltaTime;
            a.IntakeLostFrames++;
            if (a.IntakeLostFor < 0.2f || a.IntakeLostFrames < 4) return;
            a.IntakeLostFor = 0f;
            a.IntakeLostFrames = 0;
            a.Repress = true;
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
            if (old == null)
            {
                // not in the clip before (the fuel follow is 16 alone): a full one comes in at its own spot, shooting
                var fresh = Deploy(shot, team, Script.Finale);
                fresh.ShootAt = 0f;
                return;
            }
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
            // a 5454 that had already left for the tower: the full one shoots first (it heads off again once empty)
            if (team == Obsidian.Number && script == Script.ToTower) { script = Script.Finale; plan = null; }
            var a = Deploy(shot, team, script);
            if (shot == ShotId.FinaleCrane && team == Obsidian.Number) FullSpeedWhileShooting(a); // it lines up on the rung still firing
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
                a = Spawn(team, PrefabOf(team), pos, yaw, script, keepPreloads: team != Obsidian.Number && !Empty(shot, team));
                if (a.Go != null && !Empty(shot, team)) LoadFor(a);
            }
            else
            {
                if (a.HoldLoad)
                {
                    a.HoldLoad = false;
                    a.NextWaveAt = 0f; // the clock restarts below
                }
                ClearFuelAt(pos, yaw);
                Teleport(a, pos, yaw);
                SetVisible(a, true);
                _stageSlotUsed[a.StageSlot] = false;
                a.Staged = false;
                a.StageSlot = -1;
                foreach (var f in a.Fuel) if (f != null) _fuelStill.Remove(f);
            }
            a.Script = script;
            a.SpawnGameTime = _gameClock;
            a.ShootAt = fresh || Empty(shot, team) ? ShootStart : 0.3f;
            a.Guided = !Empty(shot, team);
            a.Plan = null;
            a.PathIndex = 0;
            return a;
        }

        // where (and facing where) each loaded robot starts its shot
        private (Vector3 pos, float yaw) DeployPose(ShotId shot, int team)
        {
            switch (shot)
            {
                case ShotId.HeroObsidian:
                case ShotId.HeroBomb:
                case ShotId.HeroBreakaway:
                    return (HeroSpot, HeroYaw);
                case ShotId.IntakeObsidian:
                    return (new Vector3(1.90f, 0.02f, FuelArea().center.z + 0.55f * FuelArea().extents.z), 270f);
                case ShotId.IntakeBomb:
                    return (new Vector3(1.90f, 0.02f, FuelArea().center.z - 0.50f * FuelArea().extents.z), 270f);
                case ShotId.TrenchBreakaway:
                    return (new Vector3(4.30f, 0.02f, -3.40f), 270f);
                case ShotId.ClimbObsidian:
                    FindRung();
                    return (_climbStart, _climbYaw);
                case ShotId.SoloBomb:
                    return (new Vector3(5.55f, 0.02f, -0.55f), 90f);
                case ShotId.Indexer:
                case ShotId.FinaleCrane:
                    if (_swapPose.TryGetValue(team, out var pose)) return pose;
                    // where the old finale parked them: the two corners of the alliance zone, 16 in the middle
                    return team == Obsidian.Number ? (new Vector3(6.85f, 0.02f, 2.85f), 90f)
                         : team == Breakaway.Number ? (new Vector3(6.85f, 0.02f, -2.85f), 90f)
                         : (new Vector3(6.5f, 0.02f, 0f), 90f);
                case ShotId.SoloBreakaway:
                    return (new Vector3(5.45f, 0.02f, 0.85f), 270f);
                case ShotId.ScorePass:
                    if (team == Breakaway.Number) return (PassRoamStart, 270f);
                    if (team == Obsidian.Number) return (ScorePassRoute[0], 90f); // facing along the side wall (+x)
                    return (new Vector3(5.85f, 0.02f, -0.70f), 90f);
                default: // FinaleBehind
                    if (team == BombSquad.Number)
                    {
                        Vector3 b = _followBall != null ? _followBall.transform.position : new Vector3(0.60f, 0f, -0.40f);
                        return (new Vector3(b.x + 1.05f, 0.02f, b.z), 270f);
                    }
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
            float above = tr.position.y - GroundBelow(tr.position + Vector3.up * 0.3f, tr);
            var settledBody = a.Go.GetComponent<Rigidbody>();
            float restGap = settledBody != null ? GapBelow(settledBody) : -1f; // chassis to floor where it has settled
            Vector3 to = new Vector3(pos.x, GroundBelow(new Vector3(pos.x, 0.3f, pos.z), tr) + Mathf.Clamp(above, -0.05f, 0.25f), pos.z);
            tr.SetPositionAndRotation(to, rot);
            foreach (var rb in a.Go.GetComponentsInChildren<Rigidbody>())
            {
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            var body = a.Go.GetComponent<Rigidbody>();
            if (body != null) { body.position = to; body.rotation = rot; }
            // set it down: sweep the robot's own shape straight down and lower it onto whatever it would land on, so
            // it doesn't drop the last few cm on camera (3937 did, under the trench)
            if (body != null && restGap >= 0f)
            {
                Physics.SyncTransforms();
                float gap = GapBelow(body); // the same gap at the new spot: it should match the settled one
                if (gap >= 0f && Mathf.Abs(gap - restGap) > 0.003f)
                {
                    to.y -= gap - restGap;
                    tr.position = to;
                    body.position = to;
                }
            }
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

        // how far the robot's colliders would fall before touching something fixed (-1: nothing within 0.5 m)
        private static float GapBelow(Rigidbody body)
        {
            float gap = -1f;
            foreach (var h in body.SweepTestAll(Vector3.down, 0.5f, QueryTriggerInteraction.Ignore))
            {
                if (h.rigidbody != null && !h.rigidbody.isKinematic) continue; // loose fuel
                if (gap < 0f || h.distance < gap) gap = h.distance;
            }
            return gap;
        }

        // height of the floor (static or kinematic colliders) below p, skipping the robot itself and loose fuel;
        // cast from low down so the trench roof doesn't count
        private static float GroundBelow(Vector3 p, Transform self)
        {
            float best = 0f; bool any = false;
            foreach (var h in Physics.RaycastAll(p, Vector3.down, 2f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (h.transform.IsChildOf(self)) continue;
                if (h.rigidbody != null && !h.rigidbody.isKinematic) continue;
                if (!any || h.point.y > best) { best = h.point.y; any = true; }
            }
            return any ? best : 0f;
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
        // alliance zone the robot's own code aims passes at the closest pass target, around (5.91, 1.68)). 5454
        // starts by the +z side wall at the alliance zone's edge (just past the trench), facing along the wall, and
        // drives a set route round the +z corner of the alliance zone, shooting, intake first (the line drawn on
        // the field picture): straight along the side wall, round the corner and down the alliance wall, then a
        // wide curve in to beside the tower, ending facing the hub. As close to the walls as the robot fits with
        // its intake out (its sides about 0.18 m off both walls), and on the tower's clear side.

        private static readonly Vector3 PassRoamStart = new Vector3(1.45f, 0.02f, 1.30f);

        private const float RouteTopZ = 3.42f;                          // along the +z side wall
        private const float RouteStartX = 4.41f, RouteStartZ = RouteTopZ; // the circle on the picture (0.28 m past the trench)
        private const float RouteRightX = 7.66f;                        // down the alliance wall
        private const float RouteCornerR = 0.65f;                       // the two corners by the walls
        private const float RouteCurveZ = 2.42f;                        // where the curve in to the tower starts
        private const float RouteEndX = 7.10f, RouteEndZ = 1.59f;       // parked beside the tower
        private const float RouteStep = 0.25f, RouteArcStep = 0.15f;

        // Points every quarter metre on the straights and closer round the curves, taken within 0.15 m (the plan's
        // Reach), so the robot keeps to the line instead of cutting inside it. How close to the walls it goes is
        // set by the corners: half way round each, the front corner of its deployed intake comes within about
        // 6 cm of the wall (the robot is 0.85 m square and its intake reaches 0.27 m past the bumper).
        private static readonly Vector3[] ScorePassRoute = BuildScorePassRoute();

        private static Vector3[] BuildScorePassRoute()
        {
            var pts = new List<Vector3> { new Vector3(RouteStartX, 0.02f, RouteStartZ) };
            Vector2 at = new Vector2(RouteStartX, RouteStartZ);

            void LineTo(float x, float z)
            {
                var to = new Vector2(x, z);
                int n = Mathf.Max(1, Mathf.CeilToInt(Vector2.Distance(at, to) / RouteStep));
                for (int i = 1; i <= n; i++)
                {
                    var q = Vector2.Lerp(at, to, (float)i / n);
                    pts.Add(new Vector3(q.x, 0.02f, q.y));
                }
                at = to;
            }

            // an elliptical arc round (cx, cz), angles in degrees from +x toward +z
            void ArcTo(float cx, float cz, float rx, float rz, float fromDeg, float toDeg)
            {
                float length = Mathf.Abs(toDeg - fromDeg) * Mathf.Deg2Rad * 0.5f * (rx + rz);
                int n = Mathf.Max(2, Mathf.CeilToInt(length / RouteArcStep));
                for (int i = 1; i <= n; i++)
                {
                    float a = Mathf.Lerp(fromDeg, toDeg, (float)i / n) * Mathf.Deg2Rad;
                    pts.Add(new Vector3(cx + rx * Mathf.Cos(a), 0.02f, cz + rz * Mathf.Sin(a)));
                }
                at = new Vector2(pts[pts.Count - 1].x, pts[pts.Count - 1].z);
            }

            float r = RouteCornerR;
            LineTo(RouteRightX - r, RouteTopZ);                                    // along the side wall
            ArcTo(RouteRightX - r, RouteTopZ - r, r, r, 90f, 0f);                 // round onto the alliance wall
            LineTo(RouteRightX, RouteCurveZ);                                      // down it
            ArcTo(RouteEndX, RouteCurveZ, RouteRightX - RouteEndX, RouteCurveZ - RouteEndZ, 0f, -90f); // in to the tower
            return pts.ToArray();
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

        private Actor SpawnDriver(ShotId shot, int team, DrivePlan plan)
        {
            DespawnAll();
            var a = Deploy(shot, team, Script.Drive);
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
            if (script != Script.Staged) ClearFuelAt(pos, yawDeg);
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

            if (robot is Obsidian && ObsidianTurretField?.GetValue(robot) is RobotFramework.Components.GenericTurret turret)
                turret.UseNoWrap(false); // with its travel limit it kept unwinding round and round in the climb clip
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

        private readonly Collider[] _spotOverlap = new Collider[256];

        // Robots appear on a cut. Loose fuel where one is about to appear goes first, so it never loads on top of
        // balls (they'd sit under the frame or ride on the bumpers). Field fuel is hidden until the next field reset
        // puts it back where it started; any other loose ball is removed. Fuel the robots carry is left alone, in
        // case a neighbour's hopper reaches into the spot.
        private void ClearFuelAt(Vector3 pos, float yawDeg)
        {
            int n = Physics.OverlapBoxNonAlloc(new Vector3(pos.x, 0.35f, pos.z), new Vector3(0.62f, 0.35f, 0.62f), _spotOverlap,
                Quaternion.Euler(0f, yawDeg, 0f), ~0, QueryTriggerInteraction.Ignore);
            if (n == 0) return;
            var carried = new HashSet<GameObject>();
            foreach (var a in _actors) foreach (var f in a.Fuel) if (f != null) carried.Add(f);
            for (int i = 0; i < n; i++)
            {
                var gp = _spotOverlap[i] != null ? _spotOverlap[i].GetComponentInParent<RebuiltGamePieceController>() : null;
                if (gp == null || !gp.gameObject.activeInHierarchy || carried.Contains(gp.gameObject)) continue;
                var rb = gp.GetComponent<Rigidbody>();
                if (rb != null && _fieldFuel.Contains(rb)) gp.gameObject.SetActive(false);
                else RemoveFuel(gp.gameObject);
            }
        }

        // ---------------------------------------------------------------- score + pass: loose fuel in the alliance zone
        // 50 balls scattered over the blue alliance zone, resting on the carpet, put down on the cut into score + pass
        // (the shot before looks at that zone, so they can't go down earlier without being seen). Same layout every
        // run (fixed seed); never inside a robot, the tower, a wall or another ball. They go on the next cut: the
        // finale starts from a reset field.
        private const int ZoneFuelCount = 50;
        private const float ZoneMinX = 4.65f, ZoneMaxX = 7.85f, ZoneHalfZ = 3.65f; // blue alliance zone, off the walls
        private const float ZoneFuelSpacing = 0.30f;
        private readonly List<GameObject> _zoneFuel = new();

        private void ScatterZoneFuel()
        {
            RemoveZoneFuel();
            if (FuelPrefab == null) return;
            Physics.SyncTransforms(); // robots just teleported in
            const float r = 0.075f;
            var rng = new System.Random(5454);
            var placed = new List<Vector3>();
            for (int attempt = 0; attempt < 3000 && placed.Count < ZoneFuelCount; attempt++)
            {
                float x = Mathf.Lerp(ZoneMinX, ZoneMaxX, (float)rng.NextDouble());
                float z = Mathf.Lerp(-ZoneHalfZ, ZoneHalfZ, (float)rng.NextDouble());
                bool clear = true;
                foreach (var q in placed)
                    if ((q.x - x) * (q.x - x) + (q.z - z) * (q.z - z) < ZoneFuelSpacing * ZoneFuelSpacing) { clear = false; break; }
                if (!clear) continue;

                // flat carpet right here (not a robot, a bump or the tower base)
                if (!Physics.Raycast(new Vector3(x, 2f, z), Vector3.down, out var floor, 3f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if ((floor.rigidbody != null && !floor.rigidbody.isKinematic) || floor.point.y > 0.08f) continue;
                Vector3 pos = new Vector3(x, floor.point.y + r + 0.002f, z);
                // nothing solid in the ball's place or close around it (robots get a little room)
                if (Physics.CheckSphere(pos + Vector3.up * 0.03f, r + 0.02f, ~0, QueryTriggerInteraction.Ignore)) continue;
                placed.Add(pos);
            }

            foreach (var pos in placed)
            {
                var fuel = Instantiate(FuelPrefab, pos, Quaternion.identity, FuelParent());
                var rb = fuel.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    rb.Sleep(); // at rest from the first frame
                }
                _zoneFuel.Add(fuel);
            }
            Physics.SyncTransforms();
            if (placed.Count < ZoneFuelCount)
                Debug.LogWarning($"[ArkansasShowcase] Only found room for {placed.Count} of {ZoneFuelCount} alliance zone fuel");
        }

        private void RemoveZoneFuel()
        {
            foreach (var f in _zoneFuel) if (f != null) RemoveFuel(f);
            _zoneFuel.Clear();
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

        private (Vector2 stick, float rot, bool dpadDown) ClimbDrive(Actor a, float st, bool mayPull = true)
        {
            Vector2 stick = Vector2.zero;
            float rot = 0f;
            bool arrived = false;
            var tr = a.Go.transform;
            Vector3 target = CraneClimb(a) ? _climbSpot + new Vector3(0.015f, 0f, -_climbSide * 0.02f) : _climbSpot;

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
                // the last clip aims where the driven climb in 5454's own clip pulled up (it climbed): about 2 cm
                // deeper along the rung than the computed spot. Pulls 6 and 10 cm short of the spot missed.
                Vector3 local = tr.InverseTransformDirection(target - tr.position);
                local.y = 0f;
                float speed = a.Go.GetComponent<Rigidbody>() is Rigidbody rb ? new Vector2(rb.velocity.x, rb.velocity.z).magnitude : 1f;
                // stalled against the upright (bumper on it): that's where it climbs from
                a.ClimbStill = st > ClimbDriveAt + 0.5f && speed < 0.03f ? a.ClimbStill + Time.deltaTime : 0f;
                // (the last clip holds the pull: it keeps squaring up on the spot instead of timing out)
                float yawOff = Mathf.DeltaAngle(tr.eulerAngles.y, _climbYaw);
                bool crane = CraneClimb(a);
                if (crane)
                {
                    // the last clip: it stalled 11 cm short (still shooting, slowed) and pulled with the hook past the
                    // stub's end. It only counts as there on the spot and square (or stalled within a few cm of it),
                    // and keeps steering until then; a last resort pulls 1.5 s after the intake is in.
                    arrived = (Mathf.Abs(local.z) < 0.02f && Mathf.Abs(yawOff) < 2f) || (a.ClimbStill > 0.4f && Mathf.Abs(local.z) < 0.02f) ||
                              (mayPull && Elapsed >= Shots[_shot].End - 0.6f); // last resort, just before the cut
                }
                else
                    arrived = Mathf.Abs(local.z) < 0.02f || a.ClimbStill > 0.25f || (st >= ClimbPullLatest && mayPull);
                if (!arrived)
                {
                    // straight back along the rung, steady, squaring up sideways as it goes
                    float back = Mathf.Sign(local.z) * Mathf.Clamp(Mathf.Abs(local.z) * 2.5f, crane && Mathf.Abs(local.z) < 0.015f ? 0f : 0.24f, 0.34f);
                    stick = new Vector2(Mathf.Clamp(local.x * 3f, -0.25f, 0.25f), back);
                    float yawErr = Mathf.DeltaAngle(tr.eulerAngles.y, _climbYaw);
                    rot = Mathf.Abs(yawErr) < 1f ? 0f : Mathf.Clamp(yawErr / 60f, crane ? -0.15f : -0.3f, crane ? 0.15f : 0.3f);
                    if (crane && Mathf.Abs(yawErr) >= 1f) rot = Mathf.Sign(rot) * Mathf.Max(Mathf.Abs(rot), 0.08f);
                }
            }
            // each press needs a released frame before it (the climber toggles on the press)
            bool press = false;
            if (!a.PrevDpadDown)
            {
                if (!a.ClimbExtended && st >= ClimbExtendAt) { a.ClimbExtended = true; press = true; }
                else if (arrived && mayPull)
                {
                    a.ClimbPullSent = true;
                    press = true;
                    Vector3 off = tr.InverseTransformDirection(target - tr.position);
                    Debug.Log($"[ArkansasShowcase] {a.Team} pulls up in {CurrentId}: {off.z * 100f:F1} cm from the spot along the rung, " +
                              $"{off.x * 100f:F1} cm across, yaw off {Mathf.DeltaAngle(tr.eulerAngles.y, _climbYaw):F1}");
                }
            }
            return (stick, rot, press);
        }

        // ---------------------------------------------------------------- 5454 finale climb
        // In the finale 5454 shoots from its corner. On the cut to the crane it is swapped for a full one, which puts
        // its arm out, then drives to the climb spot beside the tower shooting on the move (agitating), raises the
        // climber and lines up on the rung, and keeps shooting until the hopper is empty or the clip is nearly over;
        // then it pulls the intake in and pulls itself up. Wedged balls are knocked loose (ShakeLoose).
        private const int FinaleClimbBelow = 6;       // last clip: climbs once fewer than this many balls are aboard
        private const float FinaleEmptyHold = 0.6f;   // game s with nothing aboard before it calls the hopper empty
        private const float FinalePullBeforeEnd = 2.5f; // last clip: pull up by this long before it ends, empty or not
        private const float FinaleStowTime = 0.4f;      // last clip: game s for the intake to come in before the pull

        // 5454 in the last clip: drives to the tower shooting, lines up, waits, then stows and pulls (see Drive)
        private bool CraneClimb(Actor a) => a.Team == Obsidian.Number && CurrentId == ShotId.FinaleCrane;

        private static void StowIntake(Actor a)
        {
            if (!(a.Robot is Obsidian obs)) return;
            AgitateField?.SetValue(obs, false);
            IntakeDeployedField?.SetValue(obs, false);
        }
        private const float FinaleTowerSpeed = 0.6f;  // stick: about 1.4 m/s, slowing into the spot

        private static bool IsFinaleShot(ShotId id) => id == ShotId.FinaleBehind || id == ShotId.Indexer || id == ShotId.FinaleCrane;

        private void FinaleClimb(Actor a, ref float st)
        {
            if (a.Script == Script.Finale)
            {
                bool loaded = a.WavesLeft == 0 && st > a.ShootAt + 0.5f;
                a.EmptyFor = loaded && FuelAboard(a) == 0 ? a.EmptyFor + Time.deltaTime : 0f;
                // the last clip: off to the tower as soon as its arm is out, shooting on the way (see CraneClimb)
                bool crane = CurrentId == ShotId.FinaleCrane;
                if (!(crane && ShotTime >= 0.5f) && a.EmptyFor < FinaleEmptyHold) return;
                FindRung();
                a.Script = Script.ToTower;
                if (!crane)
                {
                    if (a.Robot is Obsidian leaving) IntakeDeployedField?.SetValue(leaving, false); // arm in for the drive
                    a.ShootAt = float.PositiveInfinity; // nothing left to fire
                }
                a.StowedAt = -1f;
                a.EmptyFor = 0f;
                a.Plan = new DrivePlan { Path = new[] { _climbStart }, Yaw = _climbYaw, Speed = FinaleTowerSpeed };
                a.PathIndex = 0;
                a.SpawnGameTime = _gameClock;       // st = time on the way
                st = 0f;
                return;
            }

            // at the climb spot, squared up: straight into lining up on the rung (ClimbDrive)
            var tr = a.Go.transform;
            Vector3 d = _climbStart - tr.position;
            d.y = 0f;
            float yawErr = Mathf.Abs(Mathf.DeltaAngle(tr.eulerAngles.y, _climbYaw));
            bool there = (d.magnitude < 0.06f && yawErr < 3f) || (st > 4f && d.magnitude < 0.3f && yawErr < 10f) || st > 6f;
            if (!there) return;
            a.Script = Script.Climb;
            a.Plan = null;
            a.ClimbExtended = a.ClimbPullSent = false;
            a.ClimbStill = 0f;
            a.SpawnGameTime = _gameClock - ClimbShootEnd; // Script.Climb shoots for ClimbShootEnd first: skip that
            st = ClimbShootEnd;
        }

        // fuel still in the robot (not ones it shot, nor balls on the carpet around it)
        private static int FuelAboard(Actor a)
        {
            var tr = a.Go.transform;
            int n = 0;
            foreach (var f in a.Fuel)
            {
                if (f == null || !f.activeInHierarchy) continue;
                Vector3 l = tr.InverseTransformPoint(f.transform.position);
                if (Mathf.Abs(l.x) < 0.5f && Mathf.Abs(l.z) < 0.5f && l.y > 0.13f && l.y < 1.2f) n++;
            }
            return n;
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

        // 5454's hopper leaves balls in pockets its rollers don't reach (the front-left corner by the intake's side
        // plates, the shelf on the intake cover, the trough on the bumper), so it never quite runs empty. While it
        // shoots, a ball aboard that hasn't moved for WedgedAfter is knocked up and in toward the middle of the
        // hopper, where the spindexer picks it up: a small hop, like the arm's agitation. Balls at the kicker are
        // left alone (the robot's own anti-jam handles those).
        private const float WedgedAfter = 0.8f;                         // game s
        private static readonly Vector3 KickerEntryLocal = new(-0.08f, 0f, -0.09f);

        private void ShakeLoose(Actor a)
        {
            var tr = a.Go.transform;
            foreach (var f in a.Fuel)
            {
                if (f == null || !f.activeInHierarchy || !_fuelStill.TryGetValue(f, out var st) || st.still < WedgedAfter) continue;
                Vector3 l = st.local;
                if (Mathf.Abs(l.x) > 0.5f || Mathf.Abs(l.z) > 0.5f || l.y < 0.13f || l.y > 1.2f) continue; // not aboard
                if (a.Team == Obsidian.Number && st.still < 1.5f && new Vector2(l.x - KickerEntryLocal.x, l.z - KickerEntryLocal.z).magnitude < 0.13f) continue;
                var rb = f.GetComponent<Rigidbody>();
                if (rb == null || rb.isKinematic) continue;
                Vector3 inward = tr.TransformDirection(new Vector3(-l.x, 0f, -l.z));
                inward = inward.sqrMagnitude > 1e-4f ? inward.normalized : Vector3.zero;
                rb.velocity = inward * 0.8f + tr.up * 1.0f;
                rb.WakeUp();
                _fuelStill[f] = (l, 0f); // give it time to move before the next knock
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

                if (a.IntakeOut) KeepIntakeOut(a);
                // 16 opens its intake while it waits off camera, so it starts each clip with it already open
                if (a.Robot is BombSquad bs && (a.Staged || st < 0.5f)) BombSquadIntakeDeployedField?.SetValue(bs, true);
                // 3937 too, except for the trench run, where it goes under the trench stowed
                if (a.Robot is Breakaway bk && (a.Staged || st < 0.5f) && (a.Staged ? a.StagedFor : CurrentId) != ShotId.TrenchBreakaway)
                    BreakawayIntakeDeployedField?.SetValue(bk, true);
                if (a.HoldLoad && (IntakeArmOut(a) || st >= HoldLoadMax))
                {
                    a.HoldLoad = false;
                    a.NextWaveAt = st;
                }

                if (a.WavesLeft > 0 && !a.HoldLoad && st >= a.NextWaveAt)
                {
                    FillHopper(a, 8, a.WaveColumns[a.WavesDone % a.WaveColumns.Length]);
                    a.WavesDone++;
                    a.WavesLeft--;
                    a.NextWaveAt += WaveInterval;
                }
                TrackStill(a);
                // A staged robot stays hidden every frame: the robot's own start-up turned parts of it back on (its
                // bumpers showed in the background of the 3937 hero orbit and the 5454 intake run).
                if (a.Staged) SetVisible(a, false);
                if (a.Team == Obsidian.Number && a.State.rightTrigger > 0.5f) ShakeLoose(a);
                else if (a.Team == Breakaway.Number && CurrentId == ShotId.Indexer && !a.Staged) ShakeLoose(a);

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

            if (a.Team == Obsidian.Number && (a.Script == Script.Finale || a.Script == Script.ToTower) && IsFinaleShot(CurrentId))
                FinaleClimb(a, ref st);

            bool intake = false, shoot = false, dpadUp = false, dpadDown = false, manual = false;
            Vector2 stick = Vector2.zero;
            float rot = 0f;

            switch (a.Script)
            {
                case Script.ToTower:
                    (stick, rot, _) = Cruise(a); // intake up, not firing
                    if (CraneClimb(a))
                    {
                        // the last clip: shooting on the move all the way, arm out and agitating
                        AgitateHopper(a);
                        shoot = manual = true;
                    }
                    break;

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
                    intake = !Empty(a.StagedFor, a.Team); // agitates the fuel down into the hopper while it loads
                    break;

                case Script.Climb:
                    // scores from beside the tower, keeps shooting while it raises the climber and backs in,
                    // and stops only once it pulls itself up
                {
                    bool mayPull = true;
                    if (CraneClimb(a))
                    {
                        // the last clip: climber up and lined up on the rung, still shooting and agitating, until the
                        // hopper is empty or the clip is nearly over; then the intake comes in and it pulls itself up
                        a.EmptyFor = FuelAboard(a) < FinaleClimbBelow ? a.EmptyFor + Time.deltaTime : 0f; // fewer than 6 left counts as empty
                        bool done = a.EmptyFor >= FinaleEmptyHold || Elapsed >= Shots[_shot].End - FinalePullBeforeEnd;
                        if (done && a.StowedAt < 0f) a.StowedAt = st;
                        // no agitating here: the arm stroking rocked the robot off the rung it was lining up on
                        if (a.StowedAt >= 0f) StowIntake(a);
                        else if (a.Robot is Obsidian o) { IntakeDeployedField?.SetValue(o, true); AgitateField?.SetValue(o, false); }
                        mayPull = a.StowedAt >= 0f && st >= a.StowedAt + FinaleStowTime;
                    }
                    if (st >= ClimbShootEnd) (stick, rot, dpadDown) = ClimbDrive(a, st - ClimbShootEnd, mayPull);
                    shoot = st >= a.ShootAt && !a.ClimbPullSent && !(CraneClimb(a) && a.StowedAt >= 0f);
                    manual = shoot;
                    break;
                }

                case Script.Finale:
                case Script.Pass:
                    shoot = st >= a.ShootAt;
                    intake = st < a.ShootAt || (a.Plan != null && a.Plan.IntakeAlways);
                    if (a.Team == Obsidian.Number && a.Script == Script.Finale && CurrentId == ShotId.FinaleCrane)
                    {
                        AgitateHopper(a);
                        // The robot decides once, when it starts shooting, whether to agitate, and only if its arm is
                        // out then. It had been shooting since the finale began with the arm in, so it never did:
                        // the first half second of the shot puts the arm out (trigger held, shooting released), then
                        // it fires again and agitates.
                        if (ShotTime < 0.5f) { shoot = false; intake = true; }
                    }
                    if (a.Plan != null && a.Plan.IntakeAlways) WatchIntake(a);
                    if (a.Script == Script.Pass && a.Robot is Breakaway pb) BreakawayIntakeDeployedField?.SetValue(pb, true); // it stayed stowed in the pass clip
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
            // A path that keeps to its line (close waypoints, a small reach) takes a waypoint it went by without
            // getting that close too: past it, the next one is nearer than it is to that one.
            if (!last && plan.Reach < 0.35f && plan.Swing <= 0f)
            {
                Vector3 next = plan.Path[a.PathIndex + 1] - pos, step = plan.Path[a.PathIndex + 1] - target;
                next.y = step.y = 0f;
                if (next.magnitude < step.magnitude) passed = true;
            }
            if (!last && (delta.magnitude < (plan.Swing > 0f ? 0.6f : plan.Reach) || a.Stalled > 0.5f || passed))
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
                float cruise = plan.Speed;
                if (plan.FinishBy > 0f && !plan.Loop)
                {
                    // paced to reach the end as the shot ends: the corners slow it, the straights make it up
                    float left = dist;
                    for (int i = a.PathIndex; i + 1 < plan.Path.Length; i++)
                        left += Vector2.Distance(new Vector2(plan.Path[i].x, plan.Path[i].z), new Vector2(plan.Path[i + 1].x, plan.Path[i + 1].z));
                    float vmax = a.MaxSpeed > 0.1f ? a.MaxSpeed : 4f;
                    float need = left / Mathf.Max(0.4f, plan.FinishBy - Elapsed);      // m/s
                    cruise = Mathf.Clamp(AxisRaw(Mathf.Sqrt(Mathf.Clamp01(need / vmax))), 0.3f, 1f); // speed = stick^2 x top speed
                }
                float speed = last ? Mathf.Clamp(dist * 1.2f, 0.2f, cruise) : cruise;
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
            _fieldFuel.Clear();
            foreach (var gp in FindObjectsByType<RebuiltGamePieceController>(FindObjectsSortMode.None))
            {
                var rb = gp.GetComponent<Rigidbody>();
                if (rb == null) continue;
                _fuelSnapshots.Add(new FuelSnapshot { Rb = rb, Pos = gp.transform.position, Rot = gp.transform.rotation });
                _fieldFuel.Add(rb);
            }
        }

        // ---------------------------------------------------------------- outposts: no human player, doors shut
        private Games.Rebuilt.FieldScripts.Outpost[] _outposts;
        private static readonly System.Reflection.FieldInfo OutpostForceClose =
            typeof(Games.Rebuilt.FieldScripts.Outpost).GetField("forceClose", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private void QuietOutposts()
        {
            _outposts ??= FindObjectsByType<Games.Rebuilt.FieldScripts.Outpost>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var o in _outposts)
            {
                if (o == null) continue;
                o.SetHumanPlayerActive(false);
                OutpostForceClose?.SetValue(o, true);
            }
        }

        // ---------------------------------------------------------------- the fuel follow
        private GameObject _followBall;
        private bool _followShot;

        // a ball on the +x edge of the centre fuel, a little to the -z side, with clear floor in front of it
        private GameObject PickFollowBall()
        {
            _followShot = false;
            GameObject best = null;
            float bestScore = float.PositiveInfinity;
            foreach (var f in _fuelSnapshots)
            {
                if (f.Rb == null || f.Pos.y > 0.15f) continue; // on the carpet, not stacked
                float score = Mathf.Abs(f.Pos.z + 0.40f) + 2f * Mathf.Max(0f, 0.70f - f.Pos.x);
                if (f.Pos.x > 1.2f) continue;
                if (score < bestScore) { bestScore = score; best = f.Rb.gameObject; }
            }
            return best;
        }

        // Driving the fuel follow live, 16 ploughs into the centre pile and the frame rate fell apart. While it is
        // driven, resting field fuel more than FreezeRange from 16 is made kinematic (it is off camera behind the
        // ball anyway) and comes back to life as 16 nears it; all of it thaws on the next cut.
        private const float FreezeRange = 1.4f;
        private readonly HashSet<Rigidbody> _frozenFuel = new();
        private float _freezeCheckAt;

        private void FreezeFarFuel()
        {
            if (CurrentId != ShotId.FinaleBehind || RunMode != Mode.DriveTake) return;
            if (Elapsed < _freezeCheckAt) return;
            _freezeCheckAt = Elapsed + 0.1f;
            var a = FindTeam(BombSquad.Number);
            if (a == null || a.Go == null) return;
            Vector3 c = a.Go.transform.position;
            foreach (var rb in _fieldFuel)
            {
                if (rb == null || !rb.gameObject.activeInHierarchy) continue;
                float d = new Vector2(rb.position.x - c.x, rb.position.z - c.z).magnitude;
                if (_frozenFuel.Contains(rb))
                {
                    if (d >= FreezeRange - 0.2f) continue;
                    rb.isKinematic = false;
                    rb.WakeUp();
                    _frozenFuel.Remove(rb);
                }
                else if (d > FreezeRange && !rb.isKinematic && rb.velocity.sqrMagnitude < 0.0025f && rb.position.y < 0.3f)
                {
                    rb.isKinematic = true;
                    _frozenFuel.Add(rb);
                }
            }
        }

        private void ThawFuel()
        {
            foreach (var rb in _frozenFuel)
                if (rb != null) { rb.isKinematic = false; rb.WakeUp(); }
            _frozenFuel.Clear();
            _freezeCheckAt = 0f;
        }

        // 0 into the ball, 1 deep in the fuel, 2 a step across, 3 lined up on the bump, 4 over it, 5 beside the hub
        private Vector3[] FuelFollowPath(Vector3 b)
        {
            Bounds? bump = null;
            foreach (var col in FindObjectsByType<Collider>(FindObjectsSortMode.None))
            {
                if (col.isTrigger || col.attachedRigidbody != null && !col.attachedRigidbody.isKinematic) continue;
                var t = col.transform;
                bool named = false;
                for (int i = 0; i < 4 && t != null; i++, t = t.parent)
                    if (t.name.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0 && t.name.IndexOf("Bumper", StringComparison.OrdinalIgnoreCase) < 0) { named = true; break; }
                if (!named || col.bounds.center.x < 1.5f) continue; // the blue side (+x)
                var cb = col.bounds;
                if (bump == null) { bump = cb; continue; }
                var bb = bump.Value;
                if (Mathf.Abs(cb.center.z - b.z) < Mathf.Abs(bb.center.z - b.z) - 0.5f) bump = cb;
                else if (Mathf.Abs(cb.center.z - bb.center.z) < 0.5f) { bb.Encapsulate(cb); bump = bb; }
            }
            float bz, x0, x1;
            if (bump is Bounds bmp)
            {
                bz = bmp.center.z; x0 = bmp.min.x - 0.75f; x1 = bmp.max.x + 0.75f;
                Debug.Log($"[ArkansasShowcase] Fuel follow: 16 comes home over the bump at {bmp.center:F2} (size {bmp.size:F2})");
            }
            else
            {
                bz = b.z < 0f ? -2.2f : 2.2f; x0 = 3.6f; x1 = 5.6f;
                Debug.LogWarning("[ArkansasShowcase] Fuel follow: no bump found; 16 comes home past the hub's side instead");
            }
            float side = Mathf.Sign(bz - b.z);
            return new[]
            {
                new Vector3(b.x + 0.15f, 0f, b.z), new Vector3(-0.45f, 0f, b.z),
                new Vector3(-0.45f, 0f, b.z + side * 0.55f),
                new Vector3(x0, 0f, bz), new Vector3(x1, 0f, bz),
                new Vector3(x1 + 0.4f, 0f, bz * 0.8f),
            };
        }

        private const int FollowFull = 30; // balls aboard that count as a full hopper for 16 in the fuel follow

        private int FieldFuelAboard(Actor a)
        {
            var tr = a.Go.transform;
            int n = 0;
            foreach (var rb in _fieldFuel)
            {
                if (rb == null || !rb.gameObject.activeInHierarchy) continue;
                Vector3 l = tr.InverseTransformPoint(rb.position);
                if (Mathf.Abs(l.x) < 0.5f && Mathf.Abs(l.z) < 0.5f && l.y > 0.13f && l.y < 1.2f) n++;
            }
            return n;
        }

        // 16 holds fire until the followed ball is aboard (or it has driven past it), then shoots while backing away
        private void UpdateFuelFollow()
        {
            if (CurrentId != ShotId.FinaleBehind) return;
            var a = FindTeam(BombSquad.Number);
            if (a == null || a.Go == null || a.Script != Script.Drive) return;
            // full: out of the fuel and off home (over the bump); it fires once it is over, or when time runs short
            if (a.PathIndex < 3 && FieldFuelAboard(a) >= FollowFull) a.PathIndex = 3;
            if (a.PathIndex >= 3) a.Planted = false; // the extra weight would hold it back on the bump
            if (a.PathIndex < 5 && ShotTime < Shots[_shot].Length - 1.4f) return;
            a.Script = Script.Finale; // keeps the plan: it backs off toward the hub as it fires
            a.ShootAt = _gameClock - a.SpawnGameTime + 0.15f;
        }

        private void ResetFieldFuel()
        {
            foreach (var f in _fuelSnapshots)
            {
                if (f.Rb == null) continue;
                f.Rb.transform.SetPositionAndRotation(f.Pos, f.Rot);
                if (!f.Rb.gameObject.activeSelf) f.Rb.gameObject.SetActive(true); // cleared off a robot's spot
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
                    // camera about 0.4 m up rising to 0.5 m, aimed at 3937 with only a lean toward the hub
                    c.Pos = Vector3.Lerp(hub + new Vector3(0.90f, -1.55f, 1.90f), hub + new Vector3(0.75f, -1.45f, 1.55f), s);
                    c.Look = Vector3.Lerp(p + Vector3.up * 0.45f, hub, 0.12f);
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
                {
                    // rides one ball: low on the carpet as 16 comes at it, swallowed up, then fired at the hub; the
                    // camera trails it from the -x, -z side (16 carries it toward +x, the hub is further +x)
                    var bomb = FindTeam(BombSquad.Number);
                    Vector3 ball = _followBall != null && _followBall.activeInHierarchy ? _followBall.transform.position
                                 : bomb != null ? bomb.Go.transform.position + Vector3.up * 0.3f : new Vector3(0.6f, 0.1f, -0.4f);
                    if (bomb != null && _followBall != null)
                    {
                        Vector3 l = bomb.Go.transform.InverseTransformPoint(ball);
                        if (l.y > 0.9f || Mathf.Abs(l.x) > 0.6f || Mathf.Abs(l.z) > 0.6f) { if (l.y > 0.9f) _followShot = true; }
                    }
                    Vector3 back = _followShot ? new Vector3(-1.6f, 0.5f, -1.2f) : new Vector3(-0.95f, 0.40f, -0.85f);
                    c.Pos = ball + back;
                    c.Pos.y = Mathf.Max(c.Pos.y, 0.25f);
                    c.Look = ball;
                    c.Fov = _followShot ? 50f : 44f;
                    c.Focus = ball;
                    c.Aperture = 2.8f;
                    c.FocalLength = 50f;
                    c.Follow = _followShot ? 0.18f : 0.12f;
                    break;
                }

                case ShotId.Indexer:
                {
                    // inside 3937's hopper, looking down the feed into the indexer, riding with the robot
                    var brk = FindTeam(Breakaway.Number);
                    if (brk == null) { c.Pos = new Vector3(5.2f, 2.3f, -5.4f); c.Look = new Vector3(5.8f, 0.6f, 1.3f); c.Fov = 54f; break; }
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
        // Light show: stage moving heads. Two banks of real spot lights hang high over the field's sides, behind the
        // robots as the cameras see them. In the cold open and the hero orbits they sweep coloured beams slowly across
        // the robots and the carpet, changing colour as they go; in every other shot each one follows a robot, in its
        // own colour. The sun and the ambient light dim while they're on (less in the follow shots), and
        // the arena's own coloured point lights switch off, so the spots get the per-object light slots (URP Forward
        // lights each object with at most 6 to 8 of them). Each spot carries a visible beam mesh and a lens glow,
        // because URP has no volumetric light.

        public Shader BeamShader; // set by the recorder; in the editor it falls back to Shader.Find

        private const int HeadsPerBank = 3;
        private const float HeadHeight = 3.9f, BankZ = 3.1f, BankX0 = 1.2f, BankXStep = 0.7f;
        private const float HeadIntensity = 70f, HeadRange = 15f, HeadSpotAngle = 26f, HeadInnerAngle = 12f;
        private const float BeamHalfAngle = 7f, BeamMaxLength = 12f, BeamIntensity = 0.35f;
        private const float FlareSize = 0.7f, FlareIntensity = 0.9f;
        private const float SweepPeriod = 7.2f, ColorHold = 3.2f; // seconds per sweep, per colour (was 3.6, 1.6)
        private const float ShowSunScale = 0.45f, ShowAmbientScale = 0.45f;
        // The other shots: each head follows a robot (see FollowAim), with the arena dimmed less so the action reads.
        private const float FollowSunScale = 0.7f, FollowAmbientScale = 0.7f;
        private const float FollowRate = 8f;      // how quickly a beam catches up with its robot (1/s)
        private const float FollowSpread = 0.2f;  // m: the beams on one robot land a little apart, around it
        private const float FollowHeight = 0.3f;  // m: aimed at the robot's middle, not its wheels

        private static readonly Color[] ShowColors =
        {
            new Color(0.55f, 0.20f, 1.00f), // violet
            new Color(0.15f, 0.35f, 1.00f), // blue
            new Color(0.10f, 1.00f, 0.40f), // green
            new Color(1.00f, 0.62f, 0.08f), // amber
            new Color(1.00f, 0.14f, 0.12f), // red
            new Color(1.00f, 0.22f, 0.80f), // magenta
        };

        private static readonly int BeamColorId = Shader.PropertyToID("_Color");
        private static readonly int BeamIntensityId = Shader.PropertyToID("_Intensity");

        private class MovingHead
        {
            public Transform Tr;
            public Light Light;
            public Transform Beam, Flare;
            public Renderer BeamRenderer, FlareRenderer;
            public float Side;      // the bank's side of the field: +1 is +z
            public float Phase;
            public int ColorOffset;
            public int K;               // its place in the bank, 0 nearest the middle of the field
            public int Bank;            // 0 +z sideline, 1 -z sideline, 2 over the middle (follow shots only)
            public Vector3 Fallback;    // where it points in a follow shot with no robot in it
            public Vector3 Aim;         // where it points now, in a follow shot
            public bool AimSet;
        }

        private readonly List<MovingHead> _heads = new();
        private GameObject _showRoot;
        private Material _beamMat, _flareMat;
        private Mesh _beamMesh, _flareMesh;
        private MaterialPropertyBlock _showBlock;
        private readonly List<(Light light, bool enabled, float intensity)> _sceneLights = new();
        private Color _ambientLight;
        private float _ambientIntensity;
        private bool _showOn, _showFollow;
        private float _lastShowTime;
        private int _lastShowShot = -1;
        private readonly List<Actor> _showRobots = new();
        private static readonly int[] ShowTeams = { Obsidian.Number, BombSquad.Number, Breakaway.Number };
        private readonly RaycastHit[] _beamHits = new RaycastHit[32];

        // The moving show: the cold open, the title and the hero shots. In every other shot the heads follow the robots.
        private static bool LightShowShot(ShotId id) =>
            id == ShotId.Presents || id == ShotId.ColdDolly || id == ShotId.ColdPush || id == ShotId.Title ||
            id == ShotId.HeroObsidian || id == ShotId.HeroBomb || id == ShotId.HeroBreakaway;

        private void SetupLightShow()
        {
            // the arena's lights as they are now (the robots are gone, so none of theirs)
            foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None))
                _sceneLights.Add((l, l.enabled, l.intensity));
            _ambientLight = RenderSettings.ambientLight;
            _ambientIntensity = RenderSettings.ambientIntensity;

            _showRoot = new GameObject("ShowcaseLightShow");
            _showBlock = new MaterialPropertyBlock();

            var shader = BeamShader;
#if UNITY_EDITOR
            if (shader == null) shader = Shader.Find("MoSim/Showcase/LightBeam");
#endif
            if (shader == null)
            {
                Debug.LogWarning("[ArkansasShowcase] Light beam shader not found: the light show runs without its visible beams");
            }
            else
            {
                _beamMat = new Material(shader) { name = "ShowcaseBeam" };
                _flareMat = new Material(shader) { name = "ShowcaseFlare" };
                _flareMat.SetFloat("_Radial", 1f);
                _beamMesh = BuildBeamMesh();
                _flareMesh = BuildFlareMesh();
            }

            // banks 0 and 1 over the two sidelines; bank 2 over the middle, only for the follow shots, so with three
            // robots each one gets three lights (one from each bank)
            for (int bank = 0; bank < 3; bank++)
            {
                float side = bank == 0 ? 1f : bank == 1 ? -1f : 0f;
                for (int k = 0; k < HeadsPerBank; k++)
                {
                    var go = new GameObject($"MovingHead {(bank == 0 ? "+z" : bank == 1 ? "-z" : "mid")} {k}");
                    go.transform.SetParent(_showRoot.transform, false);
                    go.transform.position = bank < 2
                        ? new Vector3(BankX0 + BankXStep * k, HeadHeight, side * BankZ)
                        : new Vector3(BankX0 + BankXStep * k, HeadHeight + 0.4f, 0f);

                    var light = go.AddComponent<Light>();
                    light.type = LightType.Spot;
                    light.range = HeadRange;
                    light.spotAngle = HeadSpotAngle;
                    light.innerSpotAngle = HeadInnerAngle;
                    light.intensity = HeadIntensity;
                    light.shadows = LightShadows.None;
                    light.renderMode = LightRenderMode.ForcePixel;

                    var h = new MovingHead
                    {
                        Tr = go.transform, Light = light, Side = side, Bank = bank,
                        Phase = k * 2.1f + bank * 0.9f,
                        ColorOffset = bank == 2 ? 1 + k * 2 : bank * 3 + k * 2, // +z: violet, green, red; -z: amber, magenta, blue
                        K = k,
                        // no robot to follow: a fan, each beam across the middle to the far side, crossing
                        Fallback = bank < 2 ? new Vector3(4.2f + 1.2f * k, 0f, -side * (1.8f - 0.8f * k)) : new Vector3(4.8f + k, 0f, 0f),
                    };
                    if (_beamMat != null)
                    {
                        h.Beam = MakeShowMesh("Beam", go.transform, _beamMesh, _beamMat, out h.BeamRenderer);
                        h.Flare = MakeShowMesh("Glow", go.transform, _flareMesh, _flareMat, out h.FlareRenderer);
                    }
                    _heads.Add(h);
                }
            }
            _showRoot.SetActive(false);
        }

        private static Transform MakeShowMesh(string name, Transform parent, Mesh mesh, Material mat, out Renderer renderer)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer = mr;
            return go.transform;
        }

        // An open cone along +z: the lens (a small ring) at z = 0, radius 1 at z = 1. Scaled per frame to the beam.
        private static Mesh BuildBeamMesh()
        {
            const int seg = 24, rings = 10;
            const float lens = 0.05f;
            var verts = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();
            for (int r = 0; r <= rings; r++)
            {
                float z = (float)r / rings;
                float radius = Mathf.Lerp(lens, 1f, z);
                for (int s = 0; s <= seg; s++)
                {
                    float a = s * Mathf.PI * 2f / seg;
                    var radial = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
                    verts.Add(radial * radius + new Vector3(0f, 0f, z));
                    normals.Add(new Vector3(radial.x, radial.y, -(1f - lens)).normalized);
                    uvs.Add(new Vector2((float)s / seg, z));
                }
            }
            for (int r = 0; r < rings; r++)
                for (int s = 0; s < seg; s++)
                {
                    int i0 = r * (seg + 1) + s, i1 = i0 + 1, i2 = i0 + seg + 1, i3 = i2 + 1;
                    tris.Add(i0); tris.Add(i2); tris.Add(i1);
                    tris.Add(i1); tris.Add(i2); tris.Add(i3);
                }
            var mesh = new Mesh { name = "ShowcaseBeam" };
            mesh.SetVertices(verts);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildFlareMesh()
        {
            var mesh = new Mesh { name = "ShowcaseGlow" };
            mesh.SetVertices(new List<Vector3> { new(-0.5f, -0.5f, 0f), new(0.5f, -0.5f, 0f), new(-0.5f, 0.5f, 0f), new(0.5f, 0.5f, 0f) });
            mesh.SetNormals(new List<Vector3> { Vector3.back, Vector3.back, Vector3.back, Vector3.back });
            mesh.SetUVs(0, new List<Vector2> { new(0f, 0f), new(1f, 0f), new(0f, 1f), new(1f, 1f) });
            mesh.SetTriangles(new[] { 0, 2, 1, 1, 2, 3 }, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private void UpdateLightShow()
        {
            if (_showRoot == null) return;
            bool on = _shot >= 0;
            bool follow = on && !LightShowShot(CurrentId);
            if (on != _showOn || follow != _showFollow) SetLightShow(on, follow);
            if (!on) return;

            // On the edit clock, so slow motion doesn't slow it and every run is the same.
            float t = Elapsed;
            float dt = Mathf.Max(0f, t - _lastShowTime);
            _lastShowTime = t;
            bool cut = _shot != _lastShowShot; // a new shot: the beams start on their robots instead of swinging over
            _lastShowShot = _shot;
            float w = Mathf.PI * 2f / SweepPeriod;
            float burst = !follow && t >= _drop ? 1f + 0.9f * Mathf.Exp(-(t - _drop) * 3.5f) : 1f; // a flare-up on the drop
            Vector3 camPos = _cam != null ? _cam.transform.position : Vector3.zero;

            if (follow)
            {
                _showRobots.Clear();
                foreach (int team in ShowTeams)
                {
                    var a = FindTeam(team);
                    if (a != null && a.Go.activeInHierarchy) _showRobots.Add(a);
                }
            }

            int robots = _showRobots.Count;
            foreach (var h in _heads)
            {
                // follow shots: three lights per robot (head K of each bank on robot K); the moving show: the sideline banks
                bool lit = follow ? (robots == 0 ? h.Bank < 2 : h.K < robots) : h.Bank < 2;
                if (h.Tr.gameObject.activeSelf != lit) h.Tr.gameObject.SetActive(lit);
                if (!lit) { h.AimSet = false; continue; }
                Vector3 target;
                if (follow)
                {
                    Vector3 want = FollowAim(h);
                    h.Aim = !h.AimSet || cut ? want : Vector3.Lerp(h.Aim, want, 1f - Mathf.Exp(-dt * FollowRate));
                    h.AimSet = true;
                    target = h.Aim;
                }
                else
                {
                    // Each beam's spot wanders over the carpet around the robots, from its own side across to the
                    // other, so the two banks' beams cross.
                    target = new Vector3(
                        5.3f + 1.3f * Mathf.Sin(w * 0.77f * t + h.Phase * 1.7f),
                        0f,
                        -h.Side * 0.5f + 2.1f * Mathf.Sin(w * t + h.Phase));
                    h.AimSet = false;
                }
                Vector3 dir = (target - h.Tr.position).normalized;
                h.Tr.rotation = Quaternion.LookRotation(dir);

                // follow: its own colour on a lone robot; with more than one robot each bank's lights match, every
                // bank a different colour, changing shot to shot
                Color col = ShowColor(!follow ? t / ColorHold + h.ColorOffset
                    : robots > 1 ? _shot + 2 * h.Bank : h.ColorOffset);
                h.Light.color = col;
                h.Light.intensity = HeadIntensity * burst;

                if (h.Beam == null) continue;
                float len = BeamLength(h.Tr.position, dir);
                float r = len * Mathf.Tan(BeamHalfAngle * Mathf.Deg2Rad);
                h.Beam.localScale = new Vector3(r, r, len);
                _showBlock.SetColor(BeamColorId, col);
                _showBlock.SetFloat(BeamIntensityId, BeamIntensity * burst);
                h.BeamRenderer.SetPropertyBlock(_showBlock);

                h.Flare.rotation = Quaternion.LookRotation(h.Flare.position - camPos);
                h.Flare.localScale = Vector3.one * FlareSize;
                _showBlock.SetFloat(BeamIntensityId, FlareIntensity * burst);
                h.FlareRenderer.SetPropertyBlock(_showBlock);
            }
        }

        // The robot a head follows: robot K gets head K of each bank, three lights each. The beams on a robot land a
        // little apart around its middle.
        private Vector3 FollowAim(MovingHead h)
        {
            int n = _showRobots.Count;
            if (n == 0) return h.Fallback;
            int i = Mathf.Min(h.K, n - 1);
            float a = (h.Bank * 120f + h.K * 40f) * Mathf.Deg2Rad;
            Vector3 p = _showRobots[i].Go.transform.position;
            return new Vector3(p.x + FollowSpread * Mathf.Cos(a), FollowHeight, p.z + FollowSpread * Mathf.Sin(a));
        }

        // Holds each colour, then blends into the next.
        private static Color ShowColor(float x)
        {
            int n = ShowColors.Length;
            float f = Mathf.Repeat(x, n);
            int i = Mathf.FloorToInt(f);
            float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((f - i - 0.6f) / 0.4f));
            return Color.Lerp(ShowColors[i % n], ShowColors[(i + 1) % n], k);
        }

        // To the first piece of the field in the way (the carpet, the hub): robots and fuel don't stop it.
        private float BeamLength(Vector3 from, Vector3 dir)
        {
            float len = BeamMaxLength;
            int n = Physics.RaycastNonAlloc(from, dir, _beamHits, BeamMaxLength, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
                if (_beamHits[i].collider.attachedRigidbody == null && _beamHits[i].distance < len) len = _beamHits[i].distance;
            return Mathf.Max(0.5f, len);
        }

        private void SetLightShow(bool on, bool follow = false)
        {
            _showOn = on;
            _showFollow = on && follow;
            float sun = _showFollow ? FollowSunScale : ShowSunScale, ambient = _showFollow ? FollowAmbientScale : ShowAmbientScale;
            if (_showRoot != null) _showRoot.SetActive(on);
            foreach (var (light, enabled, intensity) in _sceneLights)
            {
                if (light == null) continue;
                if (light.type == LightType.Directional)
                {
                    light.enabled = enabled;
                    light.intensity = on ? intensity * sun : intensity;
                }
                else
                {
                    light.enabled = enabled && !on;
                }
            }
            RenderSettings.ambientLight = on ? _ambientLight * ambient : _ambientLight;
            if (RenderSettings.ambientMode == AmbientMode.Skybox)
                RenderSettings.ambientIntensity = on ? _ambientIntensity * ambient : _ambientIntensity;
        }

        private void CleanUpLightShow()
        {
            if (_showOn) SetLightShow(false);
            if (_showRoot != null) Destroy(_showRoot);
            if (_beamMat != null) Destroy(_beamMat);
            if (_flareMat != null) Destroy(_flareMat);
            if (_beamMesh != null) Destroy(_beamMesh);
            if (_flareMesh != null) Destroy(_flareMesh);
        }

        // =====================================================================================
        // Music

        private void SetupMusic()
        {
            if (Music == null) return;
            // The music was silent until the drop (in time, so playing): with the lineup's three robots and the
            // staged ones, each with ~24 sound sources, there were more sources than real voices (32), and the music
            // was among those made virtual (silent). It came back when the hero shot left one robot. More voices
            // keeps every source real; this resets the audio system, so it's done before anything plays.
            var config = AudioSettings.GetConfiguration();
            if (config.numRealVoices < 255)
            {
                config.numRealVoices = 255;
                config.numVirtualVoices = Mathf.Max(config.numVirtualVoices, 1024);
                if (!AudioSettings.Reset(config))
                    Debug.LogWarning("[ArkansasShowcase] Couldn't raise the real voice count: the music may drop out");
            }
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
            // Robot sounds (motors, shooters, climbers, some made on the fly) stay out of the video: the listener is
            // paused, which silences every source but the music (ignoreListenerPause), sounds started later included.
            AudioListener.pause = true;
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
            if (SeparateOverlay) SetupSeparateOverlay(canvas);
        }

        // ---- the overlay on its own layer (recordings): instead of over the picture, the canvas draws into
        // OverlayTexture, a clear 1920x1080 texture the recorder writes to a file of its own with transparency, so in
        // the edit the title, name cards, bars, fades and end card are a track over a clean picture.
        public bool SeparateOverlay;       // set by the recorder
        public Shader OverlayUIShader;     // set by the recorder (MoSim/Showcase/OverlayUI)
        public Shader UnpremultiplyShader; // set by the recorder (Hidden/MoSim/Showcase/Unpremultiply)
        /// <summary>The overlay alone, straight alpha, sRGB, 1920x1080: null unless <see cref="SeparateOverlay"/>.</summary>
        public RenderTexture OverlayTexture { get; private set; }
        private RenderTexture _overlayPremul;
        private Camera _overlayCam;
        private Material _overlayImageMat, _unpremulMat;
        private const int OverlayWidth = 1920, OverlayHeight = 1080;

        private void SetupSeparateOverlay(Canvas canvas)
        {
            var uiShader = OverlayUIShader != null ? OverlayUIShader : Shader.Find("MoSim/Showcase/OverlayUI");
            var unpremul = UnpremultiplyShader != null ? UnpremultiplyShader : Shader.Find("Hidden/MoSim/Showcase/Unpremultiply");
            if (uiShader == null || unpremul == null)
            {
                Debug.LogWarning("[ArkansasShowcase] The overlay shaders are missing: the overlay stays in the picture");
                return;
            }

            // Drawn premultiplied (UI and TextMeshPro both blend that way), in half floats so faint edges keep their
            // colour through the divide; then turned to straight alpha in OverlayTexture each frame.
            _overlayPremul = new RenderTexture(OverlayWidth, OverlayHeight,
                UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat,
                UnityEngine.Experimental.Rendering.GraphicsFormat.D24_UNorm_S8_UInt) { name = "ShowcaseOverlayPremultiplied" };
            _overlayPremul.Create();
            OverlayTexture = new RenderTexture(OverlayWidth, OverlayHeight,
                UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB,
                UnityEngine.Experimental.Rendering.GraphicsFormat.None) { name = "ShowcaseOverlay" };
            OverlayTexture.Create();
            _overlayImageMat = new Material(uiShader) { name = "ShowcaseOverlayUI", hideFlags = HideFlags.HideAndDontSave };
            _unpremulMat = new Material(unpremul) { name = "ShowcaseUnpremultiply", hideFlags = HideFlags.HideAndDontSave };

            int layer = LayerMask.NameToLayer("UI");
            if (layer < 0) layer = 5;

            // A camera of its own, far below the field so the canvas is all it sees, clearing to transparent.
            var go = new GameObject("ShowcaseOverlayCamera");
            go.transform.SetPositionAndRotation(new Vector3(0f, -5000f, 0f), Quaternion.identity);
            _overlayCam = go.AddComponent<Camera>();
            _overlayCam.clearFlags = CameraClearFlags.SolidColor;
            _overlayCam.backgroundColor = Color.clear;
            _overlayCam.cullingMask = 1 << layer;
            _overlayCam.orthographic = true;
            _overlayCam.nearClipPlane = 0.1f;
            _overlayCam.farClipPlane = 10f;
            _overlayCam.allowHDR = false;
            _overlayCam.allowMSAA = false;
            _overlayCam.useOcclusionCulling = false;
            _overlayCam.depth = -50f;
            _overlayCam.targetTexture = _overlayPremul;
            var data = _overlayCam.GetUniversalAdditionalCameraData();
            data.renderType = CameraRenderType.Base;
            data.renderPostProcessing = false;
            data.antialiasing = AntialiasingMode.None;
            data.renderShadows = false;
            data.requiresColorOption = CameraOverrideOption.Off;
            data.requiresDepthOption = CameraOverrideOption.Off;

            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = _overlayCam;
            canvas.planeDistance = 1f;
            foreach (var t in _uiRoot.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;
            foreach (var img in _uiRoot.GetComponentsInChildren<Image>(true)) img.material = _overlayImageMat;

            RenderPipelineManager.endCameraRendering += OnOverlayCameraRendered;
            Debug.Log("[ArkansasShowcase] The overlay is on its own layer: the picture is recorded without it");
        }

        private void OnOverlayCameraRendered(ScriptableRenderContext context, Camera camera)
        {
            if (camera != _overlayCam || OverlayTexture == null) return;
            var cmd = new CommandBuffer { name = "Showcase overlay: unpremultiply" };
            cmd.Blit(_overlayPremul, OverlayTexture, _unpremulMat);
            context.ExecuteCommandBuffer(cmd);
            context.Submit();
            cmd.Release();
        }

        private void CleanUpSeparateOverlay()
        {
            RenderPipelineManager.endCameraRendering -= OnOverlayCameraRendered;
            if (_overlayCam != null) Destroy(_overlayCam.gameObject);
            if (_overlayPremul != null) { _overlayPremul.Release(); Destroy(_overlayPremul); }
            if (OverlayTexture != null) { OverlayTexture.Release(); Destroy(OverlayTexture); }
            if (_overlayImageMat != null) Destroy(_overlayImageMat);
            if (_unpremulMat != null) Destroy(_unpremulMat);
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
            AudioListener.pause = false;
            RestoreTime();
            if (_disabledBrain != null) _disabledBrain.enabled = true;
            if (_cam != null) { _cam.fieldOfView = _camOriginalFov; _cam.nearClipPlane = _camOriginalNear; }
            if (_camData != null) _camData.renderPostProcessing = _camDataHadPost;
            if (_gameGui != null) _gameGui.SetActive(_gameGuiWasActive);
            if (_uiRoot != null) Destroy(_uiRoot);
            if (_volumeGo != null) Destroy(_volumeGo);
            if (_profile != null) Destroy(_profile);
            CleanUpLightShow();
            CleanUpSeparateOverlay();
            DespawnAll(includeStaged: true);
        }
    }
}
