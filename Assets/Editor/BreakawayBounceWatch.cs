// Editor-only: passive bounce recorder for Breakaway (3937). In every play session it attaches to any Breakaway
// robot and, while you drive normally, logs each chassis jolt with what the robot was touching at that moment.
//   MoSim.EditorTools.BreakawayBounceWatch.Report  - the biggest jolts, newest session
//   MoSim.EditorTools.BreakawayBounceWatch.Clear
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace MoSim.EditorTools
{
    [InitializeOnLoad]
    internal static class BreakawayBounceWatch
    {
        private static float _nextFind;
        internal static readonly List<BounceWatcher.Jolt> Jolts = new();
        internal static float SessionStart;

        static BreakawayBounceWatch()
        {
            EditorApplication.update += () =>
            {
                if (!EditorApplication.isPlaying || Time.realtimeSinceStartup < _nextFind) return;
                _nextFind = Time.realtimeSinceStartup + 1f;
                foreach (var m in Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                {
                    if (m == null || m.GetType().Name != "Breakaway" || m.GetComponent<BounceWatcher>() != null) continue;
                    if (m.GetComponent<BounceRecorder>() != null) continue;
                    m.gameObject.AddComponent<BounceWatcher>();
                    Debug.Log($"[BounceWatch] watching {m.name}");
                }
            };
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) { Jolts.Clear(); SessionStart = Time.realtimeSinceStartup; }
            };
        }

        public static string Clear() { Jolts.Clear(); return "cleared"; }

        public static string Report()
        {
            var sb = new StringBuilder($"{Jolts.Count} jolts recorded\n");
            foreach (var j in Jolts.OrderByDescending(j => j.score).Take(12).OrderBy(j => j.time))
            {
                sb.AppendLine($"--- t={j.time:F2}s vy={j.vy:+0.00;-0.00} tilt rate={j.tilt:F2} rad/s (pitch {j.pitch:+0.0;-0.0}, roll {j.roll:+0.0;-0.0}) score {j.score:F2}");
                sb.AppendLine($"    {j.state}");
                foreach (var c in j.world) sb.AppendLine($"    world: {c}");
                foreach (var c in j.fuel) sb.AppendLine($"    fuel: {c}");
            }
            return sb.ToString();
        }
    }

    internal class BounceWatcher : MonoBehaviour
    {
        internal class Jolt
        {
            public float time, vy, tilt, pitch, roll, score;
            public string state;
            public List<string> world = new(), fuel = new();
        }

        private Rigidbody _rb;
        private MonoBehaviour _bot;
        private int _fuelMask;
        private readonly Collider[] _buf = new Collider[64];
        private readonly Collider[] _buf2 = new Collider[32];
        private readonly Dictionary<string, float> _worldThisStep = new();
        private float _lastJolt = -1f;
        private Vector3 _lastVel;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _bot = GetComponents<MonoBehaviour>().First(m => m.GetType().Name == "Breakaway");
            _fuelMask = LayerMask.GetMask("GamePiece1", "GamePiece2");
        }

        private void OnCollisionStay(Collision c) => World(c);
        private void OnCollisionEnter(Collision c) => World(c);

        private void World(Collision c)
        {
            if (c.collider == null || ((1 << c.collider.gameObject.layer) & _fuelMask) != 0) return;
            if (c.collider.transform.IsChildOf(transform)) return;
            var cp = c.GetContact(0);
            string key = $"{Path(cp.thisCollider.transform)} vs {c.collider.name}";
            _worldThisStep.TryGetValue(key, out float imp);
            _worldThisStep[key] = imp + c.impulse.magnitude;
        }

        private void FixedUpdate()
        {
            // judged on the previous step (collision callbacks for it have arrived by now)
            Vector3 lav = transform.InverseTransformDirection(_rb.angularVelocity);
            float tilt = new Vector2(lav.x, lav.z).magnitude;
            float vy = _rb.velocity.y;
            float accY = Mathf.Abs(vy - _lastVel.y) / Time.fixedDeltaTime;
            _lastVel = _rb.velocity;
            float score = Mathf.Abs(vy) * 4f + tilt + accY * 0.05f;
            if (score > 1.2f && Time.time - _lastJolt > 0.05f)
            {
                _lastJolt = Time.time;
                Vector3 e = transform.eulerAngles;
                var j = new Jolt
                {
                    time = Time.realtimeSinceStartup - BreakawayBounceWatch.SessionStart, vy = vy, tilt = tilt,
                    pitch = Mathf.DeltaAngle(0, e.x), roll = Mathf.DeltaAngle(0, e.z), score = score, state = State()
                };
                foreach (var kv in _worldThisStep.OrderByDescending(k => k.Value).Take(6)) j.world.Add($"{kv.Key} impulse {kv.Value:F1}");
                FuelTouches(j.fuel);
                BreakawayBounceWatch.Jolts.Add(j);
                if (BreakawayBounceWatch.Jolts.Count > 2000) BreakawayBounceWatch.Jolts.RemoveAt(0);
            }
            _worldThisStep.Clear();
        }

        private void FuelTouches(List<string> outList)
        {
            int n = Physics.OverlapSphereNonAlloc(transform.position + Vector3.up * 0.3f, 1.3f, _buf, _fuelMask, QueryTriggerInteraction.Ignore);
            var seen = new HashSet<Rigidbody>();
            for (int i = 0; i < n; i++)
            {
                var b = _buf[i].attachedRigidbody;
                if (b == null || !seen.Add(b)) continue;
                float r = _buf[i] is SphereCollider sc ? sc.radius * b.transform.lossyScale.x : 0.075f;
                int m = Physics.OverlapSphereNonAlloc(b.position, r + 0.004f, _buf2, ~_fuelMask, QueryTriggerInteraction.Ignore);
                var robot = new List<string>();
                bool floor = false;
                for (int k = 0; k < m; k++)
                {
                    if (_buf2[k].transform.IsChildOf(transform)) robot.Add(Path(_buf2[k].transform));
                    else if (_buf2[k].attachedRigidbody == null) floor = true;
                }
                if (robot.Count == 0) continue;
                Vector3 l = transform.InverseTransformPoint(b.position);
                Vector3 rv = transform.InverseTransformDirection(b.velocity - _rb.GetPointVelocity(b.position));
                outList.Add($"ball at ({l.x:F2},{l.y:F2},{l.z:F2}) relvel ({rv.x:F1},{rv.y:F1},{rv.z:F1}){(floor ? " ON FLOOR" : "")} touching {string.Join(" | ", robot)}");
            }
        }

        private string State()
        {
            object F(string name) => _bot.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_bot);
            object M(string name) => _bot.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(_bot, null);
            Vector3 v = transform.InverseTransformDirection(_rb.velocity);
            return $"deployed={F("_intakeDeployed")} arm={M("ArmAngle"):0}/{F("_intakeTarget"):0} hopper={M("HopperAngle"):0} agitating={F("_agitating")} " +
                   $"robot vel local ({v.x:F1},{v.y:F2},{v.z:F1}) yawrate {_rb.angularVelocity.y:F1}";
        }

        private string Path(Transform t)
        {
            var parts = new List<string>();
            for (var p = t; p != null && p != transform; p = p.parent) parts.Add(p.name);
            parts.Reverse();
            return parts.Count > 4 ? string.Join("/", parts.Take(2)) + "/.../" + string.Join("/", parts.Skip(parts.Count - 2)) : string.Join("/", parts);
        }
    }
}
