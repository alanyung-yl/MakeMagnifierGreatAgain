using UnityEngine;

namespace MakeMagnifierGreatAgain
{
    internal static class G33ReticleProjection
    {
        // Epic's camera sits much closer to mod_scope. A mark that was
        // slightly low at the HHS-1 eye distance can leave this narrower PiP.
        // Intersect the calibrated optic axis with the actual glass plane.
        internal static bool TryAlignToOptic(
            Vector3 eye, Vector3 forward, float glassY, float markScale, Vector4 shift,
            out Vector4 corrected, out float depth)
        {
            corrected = shift;
            depth = 0f;
            if (!(markScale > 0.0001f) || !(Mathf.Abs(shift.y) > 0.0001f)
                || !(Mathf.Abs(forward.y) > 0.00001f))
            {
                return false;
            }

            // forward is the inverse-transformed unit camera ray. It must
            // retain its length so depth is in camera-space metres.
            depth = (glassY - eye.y) / forward.y;
            if (!(depth > 0f) || !float.IsFinite(depth))
            {
                return false;
            }

            var center = eye + forward * depth;
            var x = eye.x - center.x / markScale;
            var z = eye.z - center.z / markScale;
            if (!float.IsFinite(x) || !float.IsFinite(z))
            {
                return false;
            }
            corrected.x = x;
            corrected.z = z;
            return true;
        }

        // CW FX/Collimator's UV span per viewing angle is proportional to
        // (eye.y - glassY) / (scale * (eye.y - shift.y) - glassY).
        // Apply the user's multiplier to the width at the original rail
        // position. Keep the same glass vertex under the center of the mark.
        internal static bool TryScaleMark(
            Vector3 eye, float glassY, float railDeltaY, float scale, float multiplier,
            ref Vector4 shift, out float adjusted)
        {
            adjusted = scale;
            if (Mathf.Abs(railDeltaY) <= 1e-6f)
            {
                if (multiplier == 1f)
                    return false;
                railDeltaY = 0f;
            }
            var now = eye.y - glassY;
            var original = now + railDeltaY;
            if (!(multiplier > 0f) || !(scale > 0.0001f)
                || !(Mathf.Abs(now) > 0.001f) || !(Mathf.Abs(original) > 0.001f)
                || !(now * original > 0f) || !(Mathf.Abs(shift.y) > 0.0001f))
                return false;

            var width = scale * (eye.y + railDeltaY - shift.y) - glassY;
            var next = (width * (now / original) * multiplier + glassY) / (eye.y - shift.y);
            if (!(next > 0.0001f) || !float.IsFinite(next))
                return false;

            var x = eye.x - (eye.x - shift.x) * (scale / next);
            var z = eye.z - (eye.z - shift.z) * (scale / next);
            if (!float.IsFinite(x) || !float.IsFinite(z))
                return false;

            shift.x = x;
            shift.z = z;
            adjusted = next;
            return true;
        }

        // Leave some clearance for the edges of a tilted mark.
        private const float Clearance = 0.9f;

        internal static bool NeedsClearance(float near, float depth)
        {
            return depth > 0.001f && depth * Clearance < near && float.IsFinite(near);
        }

        // Move only the reticle mesh past the existing near plane. A
        // uniform scale about the eye multiplies every camera-to-vertex ray
        // by the same factor. Both screen coordinates and the eye in shader
        // object space stay unchanged, even under EFT's stretched parents.
        internal static float ReprojectMark(
            float near, float depth, Vector3 eye, Quaternion rotation,
            ref Vector3 position, ref Vector3 scale)
        {
            if (!NeedsClearance(near, depth))
                return depth;

            var factor = near / (depth * Clearance);
            var eyeOffset = rotation * Vector3.Scale(scale, eye);
            position += (1f - factor) * eyeOffset;
            scale *= factor;
            return depth * factor;
        }

        // Epic Red Dot Sight Unlit samples the view ray in mesh space.
        // Rotate only its dedicated reticle child, keeping the existing
        // roll and the sign of its projection axis (Y or Z).
        internal static bool TryAlignReticle(
            Quaternion localRotation, Vector3 axis, Vector3 desiredInParent,
            out Quaternion corrected)
        {
            corrected = localRotation;
            var from = localRotation * axis;
            var to = desiredInParent.normalized;
            var dot = Vector3.Dot(from, to);
            if (!(Mathf.Abs(dot) > 0.95f))
            {
                return false;
            }

            var cross = Vector3.Cross(from, dot < 0f ? -to : to);
            var delta = new Quaternion(cross.x, cross.y, cross.z, 1f + Mathf.Abs(dot));
            corrected = delta.normalized * localRotation;
            return true;
        }

        // At UV (0.5, 0.5) CW FX/Collimator solves
        // vertex.xz = _MarkScale * (eye.xz - _MarkShift.xz).
        // Both the optic camera and the glass move with the weapon, so the
        // eye in glass space already includes the actual mounting offsets.
        internal static bool TryCorrectShift(
            Vector3 eye, float glassY, float markScale, Vector4 shift,
            Matrix4x4 glassToWorld, Matrix4x4 worldToGlass,
            Matrix4x4 worldToWeapon, Quaternion weaponRotation, out Vector4 corrected)
        {
            corrected = shift;
            if (!(markScale > 0.0001f) || !(Mathf.Abs(shift.y) > 0.0001f))
            {
                return false;
            }

            var ray = new Vector3(
                markScale * (eye.x - shift.x) - eye.x,
                glassY - eye.y,
                markScale * (eye.z - shift.z) - eye.z);

            // Keep the transforms below the weapon (including risers and the
            // authored glass scale). Return to world space with rotation only,
            // just as the optic camera does, then intersect the rendered glass.
            var weaponRay = worldToWeapon.MultiplyVector(glassToWorld.MultiplyVector(ray));
            var direction = worldToGlass.MultiplyVector(weaponRotation * weaponRay);
            if (!(Mathf.Abs(direction.y) > 0.00001f))
            {
                return false;
            }

            var distance = ray.y / direction.y;
            if (!(distance > 0f))
            {
                return false;
            }

            var dx = (ray.x - direction.x * distance) / markScale;
            var dz = (ray.z - direction.z * distance) / markScale;
            if (!float.IsFinite(dx) || !float.IsFinite(dz)
                || (Mathf.Abs(dx) < 1e-7f && Mathf.Abs(dz) < 1e-7f))
            {
                return false;
            }

            corrected.x += dx;
            corrected.z += dz;
            return true;
        }
    }
}
