using Unity.Scripting.LifecycleManagement;
using System.Collections.Generic;
using Basis.Scripts.BasisSdk.Players;
using Basis.Scripts.Device_Management;
using Basis.Scripts.Device_Management.Devices;
using Basis.Scripts.Drivers;
using Basis.Scripts.TransformBinders.BoneControl;
using UnityEngine;
namespace Basis.Scripts.Avatar
{
    [AutoStaticsCleanup]
    public static partial class BasisCalibrationLockInVisualizer
    {
        public static bool Enabled = true;
        // One slot after the bone-driver gizmos (250) so the bone transforms have settled.
        private const int RenderPriority = 251;
        // Tuning as fractions of world eye height so the aid scales with avatar size.
        private const float CaptureFrac = 0.06f;      // tracker within this of the bone -> locked (min size, green)
        private const float FalloffFrac = 0.30f;      // maximum size for a distant predicted assignment
        private const float MinDiameterFrac = 0.04f, MaxDiameterFrac = 0.08f, LineWidthFrac = 0.006f;
        private static readonly Color FarColor = new Color(1f, 0.45f, 0.12f, 1f);
        private static readonly Color LockedColor = new Color(0.15f, 1f, 0.35f, 1f);
        private static bool active, registered;
        private static readonly Dictionary<BasisBoneTrackedRole, int> balls = new Dictionary<BasisBoneTrackedRole, int>();
        private static readonly Dictionary<BasisBoneTrackedRole, int> lines = new Dictionary<BasisBoneTrackedRole, int>();
        private static readonly Dictionary<BasisBoneTrackedRole, BasisInput> assignments = new();
        private static readonly BasisAvatarIKStageCalibration.TrackerPrediction preview = new();
        private static float nextPrediction;
        private const float PredictionInterval = 1f / 15f;
        public static void Begin()
        {
            active = true;
            nextPrediction = 0f;
            if (!registered)
            {
                BasisLocalPlayer.AfterSimulateOnRender.AddAction(RenderPriority, OnRender);
                registered = true;
            }
        }
        public static void End()
        {
            active = false;
            if (registered)
            {
                BasisLocalPlayer.AfterSimulateOnRender.RemoveAction(RenderPriority, OnRender);
                registered = false;
            }
            DestroyAll();
        }
        private static void OnRender()
        {
            BasisLocalPlayer player = BasisLocalPlayer.Instance;
            if (!active || !Enabled || player == null || player.LocalBoneDriver == null || !player.LocalBoneDriver.HasControls)
            {
                DestroyAll();
                return;
            }

            var boneDriver = player.LocalBoneDriver;

            float playerEye = Mathf.Max(BasisHeightDriver.PlayerEyeHeight, 1.0f);
            float deviceScale = BasisHeightDriver.DeviceScale;
            if (deviceScale <= 0f) deviceScale = 1f;
            float eyeHeight = playerEye * deviceScale, capture = CaptureFrac * eyeHeight;
            float falloff = FalloffFrac * eyeHeight, minDiam = MinDiameterFrac * eyeHeight;
            float maxDiam = MaxDiameterFrac * eyeHeight, lineWidth = LineWidthFrac * eyeHeight;

            // Body-forward reference for the foot aim color: the head's flattened facing, which is the
            // frame calibration binds against. The hips control would carry the virtual spine's torso yaw
            // lag, so a foot aimed where the bind expects could read as mis-aimed (and vice versa).
            Vector3 bodyForward = Vector3.forward;
            BasisLocalBoneControl headControl = BasisLocalBoneDriver.HeadControl;
            if (headControl != null)
            {
                Vector3 fwd = headControl.OutgoingWorldData.rotation * Vector3.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude > 1e-4f) bodyForward = fwd.normalized;
            }
            Matrix4x4 playerToWorld = BasisLocalPlayer.localToWorldMatrix;

            // Refresh the discrete assignment at 15 Hz. Draw its live endpoints every
            // render, without interpolating between different trackers or roles.
            if (Time.unscaledTime >= nextPrediction)
            {
                var manager = BasisDeviceManagement.Instance;
                PredictAssignments(manager != null ? manager.AllInputDevices : null, BasisHeightDriver.PlayerEyeHeight, assignments);
                nextPrediction = Time.unscaledTime + PredictionInterval;
            }

            int count = boneDriver.ControlsLength;
            for (int i = 0; i < count; i++)
            {
                BasisBoneTrackedRole role = boneDriver.trackedRoles[i];

                // Only the bones the user can drive with a full-body tracker (skips hands / head /
                // upper limbs, which keep their roles and are never lock-in targets).
                if (!BasisBoneTrackedRoleCommonCheck.CheckItsFBTracker(role))
                {
                    HideRole(role);
                    continue;
                }

                var control = boneDriver.Controls[i];
                // No assignment means no marker or link, even if a different puck
                // is close to this bone. Drop a lost pose immediately between predictions.
                if (control == null || !assignments.TryGetValue(role, out BasisInput tracker)
                    || tracker == null || !tracker.HasUsableCalibrationPose)
                {
                    HideRole(role);
                    continue;
                }

                // Target = where the bind will attach this bone (head-aligned T-pose reference), not the
                // live bone-sim pose, which swings with the virtual spine's torso yaw.
                Vector3 bonePos = BasisAvatarIKStageCalibration.TryGetCalibrationReference(role, out Vector3 referenceLocal, out _)
                    ? playerToWorld.MultiplyPoint3x4(referenceLocal)
                    : control.OutgoingWorldData.position;

                tracker.transform.GetPositionAndRotation(out Vector3 trackerPos, out Quaternion trackerRot);
                float dist = Vector3.Distance(trackerPos, bonePos);
                float weight = BasisCalibrationLockInCore.ProximityWeight(dist, capture, falloff);

                // Feet fold rotation into the color: positionally close but mis-aimed should not green.
                float colorWeight = weight;
                if (role == BasisBoneTrackedRole.LeftFoot || role == BasisBoneTrackedRole.RightFoot)
                {
                    Vector3 footForward = trackerRot * Vector3.forward;
                    float yaw = BasisCalibrationLockInCore.FootYawDegrees(bodyForward, footForward, Vector3.up);
                    float tilt = BasisCalibrationLockInCore.FootTiltDegrees(trackerRot * Vector3.up, Vector3.up);
                    float align = BasisCalibrationLockInCore.FootAlignmentScore(yaw, tilt, BasisCalibrationLockInCore.DefaultMaxYawDeg, BasisCalibrationLockInCore.DefaultMaxTiltDeg);
                    colorWeight = Mathf.Min(weight, align);
                }

                float diameter = BasisCalibrationLockInCore.ProximityRadius(weight, minDiam, maxDiam);
                Color color = Color.Lerp(FarColor, LockedColor, colorWeight);

                EnsureBall(role, bonePos, diameter, color);
                EnsureLine(role, trackerPos, bonePos, lineWidth, color);
            }
        }

        /// <summary>Read the current poses without polling, resetting roles or applying the prediction.</summary>
        public static void PredictAssignments(IList<BasisInput> devices, float eyeHeight, Dictionary<BasisBoneTrackedRole, BasisInput> output)
        {
            output.Clear();
            if (!Basis.BasisUI.BasisSettingsDefaults.EnableFBT.RawValue
                || !BasisAvatarIKStageCalibration.TryPredictTrackers(devices, eyeHeight, preview, poll: false)) return;
            for (int i = 0; i < preview.Inputs.Count; i++)
            {
                if (preview.Result.TryGetRole(i, out var role)) output[role] = preview.Inputs[i];
            }
            preview.Clear();
        }

        // Create-or-update, robust to the debug gizmo pool being wiped (ShowGizmos toggled off).
        private static void EnsureBall(BasisBoneTrackedRole role, Vector3 pos, float diameter, Color color)
        {
            if (balls.TryGetValue(role, out int id) && BasisGizmoManager.Exists(id))
            {
                BasisGizmoManager.UpdateSphereGizmo(id, pos, Vector3.one * diameter);
                BasisGizmoManager.UpdateGizmoColor(id, color);
                return;
            }
            if (BasisGizmoManager.CreateSphereGizmo($"LockIn_{role}", out id, pos, diameter, color))
            {
                balls[role] = id;
            }
        }
        private static void EnsureLine(BasisBoneTrackedRole role, Vector3 trackerPos, Vector3 bonePos, float width, Color color)
        {
            if (lines.TryGetValue(role, out int id) && BasisGizmoManager.Exists(id))
            {
                BasisGizmoManager.UpdateLineGizmo(id, trackerPos, bonePos);
                BasisGizmoManager.UpdateGizmoColor(id, color);
                return;
            }
            if (BasisGizmoManager.CreateLineGizmo($"LockInLink_{role}", out id, trackerPos, bonePos, width, color))
            {
                lines[role] = id;
            }
        }
        private static void HideRole(BasisBoneTrackedRole role)
        {
            if (balls.TryGetValue(role, out int ballId))
            {
                SafeDestroy(ballId);
                balls.Remove(role);
            }
            if (lines.TryGetValue(role, out int lineId))
            {
                SafeDestroy(lineId);
                lines.Remove(role);
            }
        }
        private static void DestroyAll()
        {
            assignments.Clear();
            nextPrediction = 0f;
            if (balls.Count > 0)
            {
                foreach (KeyValuePair<BasisBoneTrackedRole, int> kvp in balls)
                {
                    SafeDestroy(kvp.Value);
                }
                balls.Clear();
            }
            if (lines.Count > 0)
            {
                foreach (KeyValuePair<BasisBoneTrackedRole, int> kvp in lines)
                {
                    SafeDestroy(kvp.Value);
                }
                lines.Clear();
            }
        }
        // The debug ShowGizmos teardown wipes the manager's pools out from under our cached IDs;
        // only call DestroyGizmo when the ID is still live so we don't log spurious warnings.
        private static void SafeDestroy(int id)
        {
            if (BasisGizmoManager.Exists(id))
            {
                BasisGizmoManager.DestroyGizmo(id);
            }
        }
    }
}
