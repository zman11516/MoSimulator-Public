using MoSimLib;
using UnityEngine;

/// <summary>
/// A NetSolver takes its rest shape (every rest length) from wherever its corners and anchors are when it builds,
/// which is the moment it is enabled. When some of those pins ride on an intake arm, the net was authored with the
/// arm in its CAD (deployed) pose, but the prefab now holds the arm stowed, so the net would build folded up and
/// then be stretched far past its rest size whenever the arm deploys.
///
/// On Start this turns the arm (and any parts resting on it) to the authored pose for a moment, rebuilds the nets,
/// and turns them straight back. Nothing simulates in between, so the arm itself never moves; the nets just keep the
/// shape they were authored in, exactly as when the prefab held the arm deployed.
/// </summary>
public class IntakeNetRestPose : MonoBehaviour
{
    [SerializeField] private NetSolver[] nets;
    [SerializeField] private Transform arm;
    [Tooltip("Pivot point in the arm's local space (the intake joint's anchor).")]
    [SerializeField] private Vector3 armPivot;
    [Tooltip("Degrees to turn the arm about its parent's X axis to reach the pose the nets were authored in " +
             "(intakeDeployedAngle - intakePrefabAngle).")]
    [SerializeField] private float restAngle;
    [Tooltip("Parts that rest on the arm without being its children (e.g. pivot plates) and turn with it.")]
    [SerializeField] private Transform[] riders = new Transform[0];

    private void Start()
    {
        if (arm == null || nets == null || nets.Length == 0 || Mathf.Abs(restAngle) < 0.01f) return;

        Vector3 armPos = arm.localPosition;
        Quaternion armRot = arm.localRotation;
        var riderPos = new Vector3[riders.Length];
        var riderRot = new Quaternion[riders.Length];
        for (int i = 0; i < riders.Length; i++)
        {
            if (riders[i] == null) continue;
            riderPos[i] = riders[i].localPosition;
            riderRot[i] = riders[i].localRotation;
        }

        Vector3 pivot = arm.TransformPoint(armPivot);
        Vector3 axis = arm.parent != null ? arm.parent.TransformDirection(Vector3.right) : arm.right;
        Quaternion turn = Quaternion.AngleAxis(restAngle, axis);
        Turn(arm, pivot, turn);
        foreach (var r in riders) if (r != null) Turn(r, pivot, turn);

        foreach (var net in nets)
            if (net != null && net.isActiveAndEnabled) net.Rebuild();

        arm.localPosition = armPos;
        arm.localRotation = armRot;
        for (int i = 0; i < riders.Length; i++)
        {
            if (riders[i] == null) continue;
            riders[i].localPosition = riderPos[i];
            riders[i].localRotation = riderRot[i];
        }
    }

    private static void Turn(Transform t, Vector3 pivot, Quaternion turn)
    {
        t.SetPositionAndRotation(pivot + turn * (t.position - pivot), turn * t.rotation);
    }
}
