// Temporary: checks the pose math of NorthStar.ControllerHandFallback. Writes Logs/HandFallbackCheck.txt.
// Batch: Unity -batchmode -quit -executeMethod HandFallbackCheck.Run
using System.IO;
using System.Reflection;
using System.Text;
using NorthStar;
using Oculus.Interaction.Input;
using UnityEngine;

public static class HandFallbackCheck
{
    public static void Run()
    {
        var sb = new StringBuilder();
        var ok = true;
        var type = typeof(ControllerHandFallback);
        var flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var wristRot = type.GetMethod("WristInControllerSpace", flags);
        var wristOff = type.GetMethod("WristOffset", flags);
        var build = type.GetMethod("BuildJoints", flags);

        foreach (var hand in new[] { Handedness.Left, Handedness.Right })
        {
            var skeleton = HandSkeletonOVR.CreateSkeletonData(hand);
            var open = new Quaternion[Constants.NUM_HAND_JOINTS];
            var closed = new Quaternion[Constants.NUM_HAND_JOINTS];
            var slight = new Quaternion[Constants.NUM_HAND_JOINTS];
            build.Invoke(null, new object[] { skeleton, open, 0f, 0f, 0f, 0f, 0f });
            build.Invoke(null, new object[] { skeleton, closed, 1f, 1f, 1f, 1f, 1f });
            build.Invoke(null, new object[] { skeleton, slight, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f });

            // Controller at the origin, identity rotation: forward +Z, up +Y, right +X.
            var wrist = (Quaternion)wristRot.Invoke(null, new object[] { hand });
            var root = new Pose((Vector3)wristOff.Invoke(null, new object[] { hand }), wrist * Quaternion.Inverse(FromOVRHandDataSource.WristFixupRotation));

            var po = Fk(skeleton, open, root);
            var pc = Fk(skeleton, closed, root);
            var ps = Fk(skeleton, slight, root);
            var w = po[(int)HandJointId.HandWristRoot];
            var indexTip = po[(int)HandJointId.HandIndexTip];
            var middleTip = po[(int)HandJointId.HandMiddleTip];
            var thumbTip = po[(int)HandJointId.HandThumbTip];
            var index1 = po[(int)HandJointId.HandIndex1];
            var pinky1 = po[(int)HandJointId.HandPinky1];
            var palmInward = hand == Handedness.Right ? Vector3.left : Vector3.right;

            var fingersForward = Vector3.Dot((middleTip - w).normalized, Vector3.forward);
            var thumbUp = Vector3.Dot((index1 - pinky1).normalized, Vector3.up);
            var curlToPalm = Vector3.Dot((ps[(int)HandJointId.HandMiddleTip] - middleTip).normalized, palmInward);
            var indexCurl = Vector3.Dot((ps[(int)HandJointId.HandIndexTip] - indexTip).normalized, palmInward);
            var tipToWristOpen = Vector3.Distance(middleTip, w);
            var tipToWristClosed = Vector3.Distance(pc[(int)HandJointId.HandMiddleTip], w);

            sb.AppendLine($"{hand}: fingersForward={fingersForward:F2} thumbSideUp={thumbUp:F2} middleCurlToPalm={curlToPalm:F2} indexCurlToPalm={indexCurl:F2} " +
                          $"middleTipToWrist open={tipToWristOpen:F3} closed={tipToWristClosed:F3} thumbTip={thumbTip} wrist={w}");
            ok &= fingersForward > 0.6f && thumbUp > 0.5f && curlToPalm > 0.3f && indexCurl > 0.3f && tipToWristClosed < tipToWristOpen;
        }
        sb.AppendLine(ok ? "RESULT PASS" : "RESULT FAIL");
        var path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "HandFallbackCheck.txt"));
        File.WriteAllText(path, sb.ToString());
        Debug.Log(sb.ToString());
    }

    private static Vector3[] Fk(HandSkeleton skeleton, Quaternion[] joints, Pose root)
    {
        var n = skeleton.joints.Length;
        var world = new Pose[n];
        var result = new Vector3[n];
        for (var i = 0; i < n; i++)
        {
            var parent = skeleton.joints[i].parent;
            var local = new Pose(i == 0 ? Vector3.zero : skeleton.joints[i].pose.position, i < joints.Length ? joints[i] : skeleton.joints[i].pose.rotation);
            var p = parent < 0 || i == 0 ? root : world[parent];
            world[i] = new Pose(p.position + p.rotation * local.position, p.rotation * local.rotation);
            result[i] = world[i].position;
        }
        return result;
    }
}
