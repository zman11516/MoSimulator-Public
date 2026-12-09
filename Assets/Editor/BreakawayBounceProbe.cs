// Editor-only diagnostics: why Breakaway (3937) bounces when its intake deploys. Through UnityLiveBridge:
//   MoSim.EditorTools.BreakawayBounceProbe.Begin   - opens Rebuilt, enters play, swaps the spawned robot for 3937,
//                                                    deploys the intake at 2 s, rollers on at 5 s, stows at 8 s
//   MoSim.EditorTools.BreakawayBounceProbe.Report  - chassis motion per phase and the robot parts touching the field
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using RobotFramework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace MoSim.EditorTools
{
    [InitializeOnLoad]
    internal static class BreakawayBounceProbe
    {
        private const string PendingKey = "MoSim.BreakawayBounceProbe.Pending";
        private const string ScenePath = "Assets/Scenes/Rebuilt/Rebuilt.unity";
        private const string PrefabPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/Breakaway.prefab";

        private static GameObject _robot;
        private static BounceRecorder _rec;
        private static float _spawnAt = -1f;

        static BreakawayBounceProbe()
        {
            EditorApplication.update += Tick;
        }

        public static string Begin()
        {
            if (EditorApplication.isPlaying) return "Stop play mode first";
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().path != ScenePath)
                EditorSceneManager.OpenScene(ScenePath);
            SessionState.SetBool(PendingKey, true);
            _robot = null;
            _rec = null;
            _spawnAt = -1f;
            _playAt = EditorApplication.timeSinceStartup + 1.0;
            return "Entering play mode";
        }

        public static string StopPlay()
        {
            EditorApplication.isPlaying = false;
            return "Stopping";
        }

        private static double _playAt = -1;

        private static void Tick()
        {
            if (_playAt > 0 && EditorApplication.timeSinceStartup >= _playAt && !EditorApplication.isCompiling)
            {
                _playAt = -1;
                EditorApplication.EnterPlaymode();
            }
            if (!EditorApplication.isPlaying || !SessionState.GetBool(PendingKey, false)) return;
            if (_robot != null) return;
            var existing = Object.FindObjectsByType<RobotBase>(FindObjectsSortMode.None);
            if (existing.Length == 0) return;
            if (_spawnAt < 0f) { _spawnAt = Time.time + 1.5f; return; }
            if (Time.time < _spawnAt) return;

            SessionState.SetBool(PendingKey, false);
            var first = existing[0];
            Vector3 pos = OpenSpot(first.transform.position) + Vector3.up * 0.05f;
            float yaw = 0f;
            Transform parent = first.transform.parent;
            foreach (var r in existing) { r.gameObject.SetActive(false); Object.Destroy(r.gameObject); }

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            _robot = Object.Instantiate(prefab, pos, Quaternion.Euler(0f, yaw, 0f), parent);
            _robot.name = "Bounce Probe 3937";
            var rb = _robot.GetComponent<RobotBase>();
            rb.TeamNumber = 3937;
            rb.SetGameplayInputEnabled(false);
            if (rb is Games.Rebuilt.Robots.RebuiltRobotBase rebuilt && rebuilt.preloads != null)
                foreach (var p in rebuilt.preloads) if (p != null) Object.Destroy(p);
            BounceRecorder.FuelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Games/Rebuilt/Fuel.prefab");
            _rec = _robot.AddComponent<BounceRecorder>();
            Debug.Log($"[BounceProbe] spawned 3937 at {pos}");
        }

        // flat carpet with nothing (field, fuel) in a 1.6 x 2.4 m box above it, nearest the default spawn
        private static Vector3 OpenSpot(Vector3 near)
        {
            Vector3 best = near;
            float bestD = float.MaxValue;
            for (float x = -8f; x <= 8f; x += 0.25f)
            for (float z = -4f; z <= 4f; z += 0.25f)
            {
                if (!Physics.Raycast(new Vector3(x, 3f, z), Vector3.down, out var hit, 5f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (Vector3.Angle(hit.normal, Vector3.up) > 0.5f || hit.point.y > 0.05f) continue;
                if (Physics.CheckBox(hit.point + Vector3.up * 1.2f, new Vector3(0.8f, 1.15f, 1.2f), Quaternion.identity, ~0, QueryTriggerInteraction.Ignore)) continue;
                bool flat = true;
                foreach (var o in new[] { new Vector3(0.7f, 0, 1.1f), new Vector3(-0.7f, 0, 1.1f), new Vector3(0.7f, 0, -1.1f), new Vector3(-0.7f, 0, -1.1f) })
                    if (!Physics.Raycast(new Vector3(x, 3f, z) + o, Vector3.down, out var h2, 5f, ~0, QueryTriggerInteraction.Ignore) ||
                        Mathf.Abs(h2.point.y - hit.point.y) > 0.005f) flat = false;
                if (!flat) continue;
                float d = (hit.point - near).sqrMagnitude;
                if (d < bestD) { bestD = d; best = hit.point; }
            }
            Debug.Log($"[BounceProbe] open spot {best} ({Mathf.Sqrt(bestD):F1} m from the default spawn)");
            return best;
        }

        public static string Rollers()
        {
            if (_robot == null) return "no robot";
            var bot = _robot.GetComponents<MonoBehaviour>().First(m => m.GetType().Name == "Breakaway");
            var arm = bot.GetType().GetMethod("ArmAngle", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(bot, null);
            var sb = new StringBuilder($"arm {arm}, robot y {_robot.transform.position.y:F3}\n");
            foreach (var r in _robot.GetComponentsInChildren<RobotFramework.Components.InteractionRoller>())
            {
                if (!r.name.Contains("Intake") && r.name != "Roller") continue;
                Vector3 l = _robot.transform.InverseTransformPoint(r.transform.position);
                sb.AppendLine($"{r.name}: local ({l.x:F3},{l.y:F3},{l.z:F3}) r {r.EditorRadius:F3} core {r.EditorCoreRadius:F3} bottom of soft zone {l.y - r.EditorRadius:F3} core bottom {l.y - r.EditorCoreRadius:F3} parent {r.GetComponentInParent<Rigidbody>().name}");
            }
            // lowest arm colliders
            var joint = bot.GetType().GetField("intakeJoint", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(bot) as Component;
            foreach (var c in joint.GetComponentsInChildren<Collider>().Where(c => !c.isTrigger).OrderBy(c => c.bounds.min.y).Take(6))
                sb.AppendLine($"  low arm collider {c.name} ({c.transform.parent.name}) bottom y {c.bounds.min.y - _robot.transform.position.y:F3} front z {_robot.transform.InverseTransformPoint(c.bounds.center).z:F3}");
            var names = (string[])bot.GetType().GetField("bumperGuideNames", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bot);
            foreach (var c in joint.GetComponentsInChildren<Collider>().Where(c => !c.isTrigger))
            {
                bool guide = names.Any(n => c.transform.IsChildOf(joint.transform) && (c.name == n || HasAncestor(c.transform, n) || HasAncestor(c.transform, "collider-complex-" + n)));
                if (!guide) continue;
                Vector3 mn = _robot.transform.InverseTransformPoint(c.bounds.min), mx = _robot.transform.InverseTransformPoint(c.bounds.max);
                sb.AppendLine($"  guide {c.transform.parent.name}/{c.name}: x {Mathf.Min(mn.x, mx.x):F3}..{Mathf.Max(mn.x, mx.x):F3} y {Mathf.Min(mn.y, mx.y):F3}..{Mathf.Max(mn.y, mx.y):F3} z {Mathf.Min(mn.z, mx.z):F3}..{Mathf.Max(mn.z, mx.z):F3} layer {LayerMask.LayerToName(c.gameObject.layer)}");
            }
            return sb.ToString();
        }

        private static bool HasAncestor(Transform t, string n)
        {
            for (var p = t; p != null; p = p.parent) if (p.name == n) return true;
            return false;
        }

        public static string DeployNow()
        {
            var bot = _robot.GetComponents<MonoBehaviour>().First(m => m.GetType().Name == "Breakaway");
            Object.Destroy(_robot.GetComponent<BounceRecorder>());
            bot.GetType().GetField("_intakeDeployed", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(bot, true);
            return "deploying";
        }

        public static string Report() => _rec == null || !_rec ? "No recorder (not started?)" : _rec.Report();
    }

    internal class BounceRecorder : MonoBehaviour
    {
        private Rigidbody _rb;
        private MonoBehaviour _bot;
        private FieldInfo _deployed;
        private float _t0;
        private int _gamePieceMask;

        private class Phase
        {
            public string name;
            public float minY = float.MaxValue, maxY = float.MinValue, maxPitch, maxRoll, maxAng, maxVy;
            public int samples;
            public readonly Dictionary<string, (int n, float impulse, float maxDepth)> contacts = new();
            public readonly List<string> trace = new();
            public readonly Dictionary<string, int> selfHits = new();
            public readonly Dictionary<string, int> touches = new();
        }

        private readonly List<Phase> _phases = new();
        private Phase _cur;

        private void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _bot = GetComponents<MonoBehaviour>().First(m => m.GetType().Name == "Breakaway");
            _deployed = _bot.GetType().GetField("_intakeDeployed", BindingFlags.Instance | BindingFlags.NonPublic);
            _t0 = Time.time;
            _gamePieceMask = LayerMask.GetMask("GamePiece1", "GamePiece2", "GamePiece3", "GamePiece4");
            NewPhase("settle (stowed)");
        }

        private void NewPhase(string n) { _cur = new Phase { name = n }; _phases.Add(_cur); }

        private float _lastTrace;

        private void FixedUpdate()
        {
            float t = Time.time - _t0;
            if (_phases.Count == 1 && t > 2f) NewPhase("deploying / deployed");
            if (_phases.Count == 2 && t > 5f) { NewPhase("INTAKE HELD (rollers running)"); PressIntake(true); }
            if (_phases.Count == 3 && t > 10f) { NewPhase("intake released, stowing"); PressIntake(false); }
            if (_phases.Count >= 2 && _phases.Count < 4) _deployed.SetValue(_bot, true);
            if (_phases.Count >= 4) _deployed.SetValue(_bot, false);
            if (_pad != null) UnityEngine.InputSystem.LowLevel.InputState.Change(_pad.rightTrigger, _pressed ? 1f : 0f);
            if (t > 13f) return;
            if (_cur.samples % 10 == 0) SelfOverlaps();
            FuelTouches(Mathf.Abs(_rb.velocity.y) > 0.04f || _rb.angularVelocity.magnitude > 0.2f);
            if (_phases.Count == 3 && t > 5.5f && _fed < 20 && t > _nextFeed) Feed();

            Vector3 e = transform.eulerAngles;
            float pitch = Mathf.Abs(Mathf.DeltaAngle(0, e.x)), roll = Mathf.Abs(Mathf.DeltaAngle(0, e.z));
            float y = _rb.position.y;
            _cur.samples++;
            _cur.minY = Mathf.Min(_cur.minY, y);
            _cur.maxY = Mathf.Max(_cur.maxY, y);
            _cur.maxPitch = Mathf.Max(_cur.maxPitch, pitch);
            _cur.maxRoll = Mathf.Max(_cur.maxRoll, roll);
            Vector3 lav = transform.InverseTransformDirection(_rb.angularVelocity);
            _cur.maxAng = Mathf.Max(_cur.maxAng, new Vector2(lav.x, lav.z).magnitude);
            _cur.maxVy = Mathf.Max(_cur.maxVy, Mathf.Abs(_rb.velocity.y));
            if (t - _lastTrace >= 0.1f || Mathf.Abs(_rb.velocity.y) > 0.05f || new Vector2(lav.x, lav.z).magnitude > 0.3f)
            {
                _lastTrace = t;
                _cur.trace.Add($"t={t:F1} y={y:F3} pitch={Mathf.DeltaAngle(0, e.x):F1} roll={Mathf.DeltaAngle(0, e.z):F1} vy={_rb.velocity.y:F2} " +
                               $"angvel(local x,z)=({lav.x:F2},{lav.z:F2}) arm={ArmState()}" + FuelState());
            }
        }

        private readonly Collider[] _tbuf = new Collider[32];

        // robot colliders each fed fuel is touching; tallied separately for the steps where the chassis jolts
        private void FuelTouches(bool jolt)
        {
            foreach (var b in _fuel)
            {
                if (b == null) continue;
                var sc = b.GetComponentInChildren<SphereCollider>();
                float r = sc ? sc.radius * b.transform.lossyScale.x : 0.075f;
                int n = Physics.OverlapSphereNonAlloc(b.position, r + 0.004f, _tbuf, ~0, QueryTriggerInteraction.Ignore);
                bool floor = false;
                var robotHits = new List<string>();
                for (int i = 0; i < n; i++)
                {
                    var c = _tbuf[i];
                    if (c.attachedRigidbody == b) continue;
                    if (c.transform.IsChildOf(transform)) robotHits.Add(Path(c.transform));
                    else if (c.attachedRigidbody == null) floor = true;
                }
                foreach (var h in robotHits)
                {
                    string key = (jolt ? "JOLT " : "calm ") + h + (floor ? " +floor" : "") + (robotHits.Count > 1 ? $" +{robotHits.Count - 1} more robot" : "");
                    _cur.touches.TryGetValue(key, out int c);
                    _cur.touches[key] = c + 1;
                }
            }
        }

        private int _fed;
        private readonly List<Rigidbody> _fuel = new();
        private float _nextFeed;
        internal static GameObject FuelPrefab;

        // rolls a fuel along the carpet into the front of the intake
        private void Feed()
        {
            _nextFeed = Time.time - _t0 + 0.2f;
            if (FuelPrefab == null) return;
            float x = (_fed % 4 - 1.5f) * 0.14f;
            Vector3 pos = transform.TransformPoint(new Vector3(x, 0f, 0.95f));
            pos.y = transform.position.y + 0.09f;
            var go = Instantiate(FuelPrefab, pos, Quaternion.identity);
            var body = go.GetComponentInChildren<Rigidbody>();
            if (body != null) body.velocity = -transform.forward * 3.5f;
            _fuel.Add(body);
            _fed++;
        }

        private UnityEngine.InputSystem.Gamepad _pad;
        private bool _pressed;

        // swaps the robot's Intake input for one bound to a virtual pad, so the probe can hold it
        private void PressIntake(bool on)
        {
            _pressed = on;
            if (_pad != null) return;
            _pad = UnityEngine.InputSystem.InputSystem.AddDevice<UnityEngine.InputSystem.Gamepad>("BounceProbePad");
            var action = new UnityEngine.InputSystem.InputAction("ProbeIntake", binding: _pad.rightTrigger.path);
            action.Enable();
            var input = new MoSimLib.MoSimInput(action);
            for (var ty = _bot.GetType(); ty != null; ty = ty.BaseType)
            {
                var f = ty.GetField("<IntakeAction>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null && f.FieldType == typeof(MoSimLib.MoSimInput)) f.SetValue(_bot, input);
            }
        }

        // robot bodies (other than the roller's own) that each roller's overlap query finds: a roller grabs them
        private void SelfOverlaps()
        {
            var buf = new Collider[64];
            foreach (var roller in GetComponentsInChildren<RobotFramework.Components.InteractionRoller>())
            {
                var self = roller.GetComponentInParent<Rigidbody>();
                float r = roller.EditorRadius, len = roller.EditorLength;
                Vector3 a = roller.transform.right * Mathf.Max(0f, len * 0.5f - r);
                int n = Physics.OverlapCapsuleNonAlloc(roller.transform.position - a, roller.transform.position + a, r, buf, ~0, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < n; i++)
                {
                    var body = buf[i].attachedRigidbody;
                    if (body == null || body == self || body.isKinematic || !body.transform.IsChildOf(transform)) continue;
                    string key = $"{Path(roller.transform)} [rpm {roller.realRpm:F0}] grabs {Path(buf[i].transform)} (body {body.name})";
                    _cur.selfHits.TryGetValue(key, out int c);
                    _cur.selfHits[key] = c + 1;
                }
            }
        }

        private string FuelState()
        {
            if (_fuel.Count == 0) return "";
            var sb = new StringBuilder(" fuel:");
            foreach (var b in _fuel)
            {
                if (b == null) { sb.Append(" gone"); continue; }
                Vector3 l = transform.InverseTransformPoint(b.position);
                if (l.z > 0.9f) continue;
                sb.Append($" ({l.x:F2},{l.y:F2},{l.z:F2})");
            }
            return sb.ToString();
        }

        private string ArmState()
        {
            var m = _bot.GetType().GetMethod("ArmAngle", BindingFlags.Instance | BindingFlags.NonPublic);
            var h = _bot.GetType().GetMethod("HopperAngle", BindingFlags.Instance | BindingFlags.NonPublic);
            return $"{m?.Invoke(_bot, null):0}/{h?.Invoke(_bot, null):0}";
        }

        private void OnCollisionStay(Collision c) => Record(c);
        private void OnCollisionEnter(Collision c) => Record(c);

        private void Record(Collision c)
        {
            if (_cur == null || c.collider == null) return;
            if (((1 << c.collider.gameObject.layer) & _gamePieceMask) != 0) return;
            if (c.collider.transform.IsChildOf(transform)) return;
            int n = c.contactCount;
            for (int i = 0; i < n; i++)
            {
                var cp = c.GetContact(i);
                string key = $"{Path(cp.thisCollider.transform)} ({cp.thisCollider.GetType().Name}) vs {c.collider.name}";
                _cur.contacts.TryGetValue(key, out var v);
                _cur.contacts[key] = (v.n + 1, v.impulse + c.impulse.magnitude / n, Mathf.Max(v.maxDepth, -cp.separation));
            }
        }

        private string Path(Transform t)
        {
            var parts = new List<string>();
            for (var p = t; p != null && p != transform; p = p.parent) parts.Add(p.name);
            parts.Reverse();
            return parts.Count > 4 ? string.Join("/", parts.Take(2)) + "/.../" + string.Join("/", parts.Skip(parts.Count - 2)) : string.Join("/", parts);
        }

        public string Report()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"t={Time.time - _t0:F1}s mass {_rb.mass} inertia {_rb.inertiaTensor} com {_rb.centerOfMass}");
            foreach (var p in _phases)
            {
                sb.AppendLine($"== {p.name}: y {p.minY:F3}..{p.maxY:F3} (range {(p.maxY - p.minY) * 100f:F1} cm) maxPitch {p.maxPitch:F1} maxRoll {p.maxRoll:F1} " +
                              $"maxTiltRate {p.maxAng:F2} rad/s maxVy {p.maxVy:F2}");
                foreach (var kv in p.contacts.OrderByDescending(k => k.Value.impulse).Take(12))
                    sb.AppendLine($"   {kv.Value.n,5}x impulse {kv.Value.impulse:F1} depth {kv.Value.maxDepth * 1000f:F1}mm  {kv.Key}");
                foreach (var kv in p.touches.OrderByDescending(k => k.Key.StartsWith("JOLT")).ThenByDescending(k => k.Value).Take(25)) sb.AppendLine($"   FUEL {kv.Value}x {kv.Key}");
                foreach (var kv in p.selfHits.OrderByDescending(k => k.Value).Take(15)) sb.AppendLine($"   SELF {kv.Value}x {kv.Key}");
                foreach (var line in p.trace.Where((_, i) => p.name.StartsWith("INTAKE") || i % 3 == 0).Take(60)) sb.AppendLine("   " + line);
            }
            return sb.ToString();
        }
    }
}
