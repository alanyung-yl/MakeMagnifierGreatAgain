using EFT.Animations;
using EFT.CameraControl;
using UnityEngine;

namespace MakeMagnifierGreatAgain
{
    // EFT scales the first-person hierarchy in depth before calibration and
    // restores it at end of frame. The PiP camera copies the pivot's rotation
    // without that scale. Correct only the child mark during this camera pass.
    internal sealed class G33FovCorrection : MonoBehaviour
    {
        private static readonly int MarkShift = Shader.PropertyToID("_MarkShift");
        private static readonly int MarkScale = Shader.PropertyToID("_MarkScale");
        private static readonly int ReticleMask = Shader.PropertyToID("_ReticleMaskRTransparencyA");
        private static readonly int ReticleSize = Shader.PropertyToID("_ReticleSizeAdjustment");
        private static readonly int ZAxisProjection = Shader.PropertyToID("_ZAxisProjection");
        private ProceduralWeaponAnimation _animation;
        private ProceduralWeaponAnimation.SightNBone _aim;
        private OpticSight _optic;
        private ScopePrefabCache _child;
        private bool _adapted;
        private bool _adapted553;
        private CollimatorSight _sight;
        private MeshRenderer _epicReticle;
        private MaterialPropertyBlock _saved;
        private MaterialPropertyBlock _temporary;
        private Renderer _changed;
        private Transform _rotated;
        private Quaternion _savedRotation;
        private Transform _reprojected;
        private Vector3 _savedPosition;
        private Vector3 _savedScale;
        private Camera _camera;
        private float _savedNear;
        private Shader _collimatorShader;
        private string _loggedPath;

        internal void Configure(ProceduralWeaponAnimation animation,
            ProceduralWeaponAnimation.SightNBone aim, OpticSight optic)
        {
            _animation = animation;
            _aim = aim;
            _optic = optic;
            _adapted = EpicHighG33RuntimeState.IsAdaptedUnityG33(aim.ScopePrefabCache);
            _child = NestedSightAimPatch.FindCollapsedG33ChildAim(
                animation, aim.ScopePrefabCache)?.ScopePrefabCache;
            _adapted553 = _adapted && _child != null
                && _child.name.StartsWith("scope_all_eotech_553", System.StringComparison.OrdinalIgnoreCase);
        }

        private void OnEnable()
        {
            Camera.onPreCull += BeforeCamera;
            Camera.onPostRender += AfterCamera;
        }

        private void OnDisable()
        {
            Camera.onPreCull -= BeforeCamera;
            Camera.onPostRender -= AfterCamera;
            Restore();
        }

        private static ScopePrefabCache.ScopeModeInfo CurrentMode(ScopePrefabCache cache)
        {
            var mode = cache != null ? cache.CurrentModeId : -1;
            return mode >= 0 && mode < cache.ModesCount ? cache.GetScopeModeInfo(mode) : null;
        }

        private void BeforeCamera(Camera camera)
        {
            // Also recover if a previous render was interrupted.
            Restore();
            var manager = CameraManager.Instance;
            var optics = manager != null ? manager.OpticCameraManager : null;
            if (camera == null || optics == null || camera != optics.Camera
                || _optic == null || optics.CurrentOpticSight != _optic
                || !_optic.isActiveAndEnabled || _animation == null
                || !_animation.IsAiming || !_animation.FirstPersonPointOfView
                || !MakeMagnifierGreatAgainPlugin.CorrectG33Fov.Value
                || _aim == null || NestedSightAimPatch.GetSelectedAim(_animation) != _aim
                || _child == null || CurrentMode(_aim.ScopePrefabCache)?.OpticSight != _optic
                || !_child.transform.IsChildOf(_aim.ScopePrefabCache.transform))
            {
                return;
            }

            var player = EFT.GamePlayerOwner.MyPlayer;
            if (player != null && (player.ProceduralWeaponAnimation != _animation
                || (!_adapted && player.RibcageScaleCurrent >= 1f)))
            {
                return;
            }

            var sight = CurrentMode(_child)?.CollimatorSight;
            if (sight == null || !sight.isActiveAndEnabled)
                return;
            if (_sight != sight)
            {
                _sight = sight;
                _epicReticle = FindEpicReticle(sight.transform);
                _loggedPath = null;
            }

            if (_epicReticle != null)
                CorrectEpicReticle(camera);
            else
                CorrectCollimator(camera, sight.CollimatorMeshRenderer);
        }

        // CompM5, LCO and 551 use an invisible "Reticle Surrogate" on
        // the CollimatorSight. The visible mark is a separate child mesh.
        private static MeshRenderer FindEpicReticle(Transform parent)
        {
            for (var i = 0; i < parent.childCount; i++)
            {
                var renderer = parent.GetChild(i).GetComponent<MeshRenderer>();
                var material = renderer != null ? renderer.sharedMaterial : null;
                if (material != null && material.HasProperty(ReticleMask)
                    && material.HasProperty(ReticleSize))
                {
                    return renderer;
                }
            }
            return null;
        }

        private static bool Visible(Renderer renderer)
        {
            return renderer != null && renderer.enabled && !renderer.forceRenderingOff
                && renderer.gameObject.activeInHierarchy;
        }

        private void CorrectEpicReticle(Camera camera)
        {
            if (!Visible(_epicReticle))
                return;

            var mesh = _epicReticle.transform;
            var material = _epicReticle.sharedMaterial;
            if (mesh.parent != _sight.transform || material == null
                || !material.HasProperty(ReticleMask) || !material.HasProperty(ReticleSize))
                return;

            var axis = material.HasProperty(ZAxisProjection) && material.GetFloat(ZAxisProjection) > 0.5f
                ? Vector3.forward : Vector3.up;
            var direction = _adapted ? camera.transform.forward : mesh.rotation * axis;
            var original = mesh.localRotation;
            if (!G33ReticleProjection.TryAlignReticle(original, axis,
                    mesh.parent.InverseTransformVector(direction), out var rotation))
                return;

            var depth = Vector3.Dot(mesh.position - camera.transform.position, camera.transform.forward);
            if (!(depth > 0f))
                return;
            _rotated = mesh;
            _savedRotation = original;
            mesh.localRotation = rotation;
            BeginPass(camera, depth, "Epic red dot");
        }

        private void CorrectCollimator(Camera camera, Renderer glass)
        {
            var weapon = _animation.HandsContainer?.Weapon;
            if (!Visible(glass) || weapon == null)
            {
                return;
            }

            var material = glass.sharedMaterial;
            if (material == null || !material.HasProperty(MarkShift)
                || !material.HasProperty(MarkScale))
            {
                return;
            }
            if (_collimatorShader == null || material.shader != _collimatorShader)
            {
                if (material.shader == null || material.shader.name != "CW FX/Collimator")
                    return;
                _collimatorShader = material.shader;
            }

            // Per-material overrides take precedence over renderer-wide ones.
            // Leave the renderer-wide block and shared material untouched.
            _saved ??= new MaterialPropertyBlock();
            _temporary ??= new MaterialPropertyBlock();
            glass.GetPropertyBlock(_saved, 0);
            if (_saved.isEmpty)
                glass.GetPropertyBlock(_temporary);
            else
                glass.GetPropertyBlock(_temporary, 0);

            var shift = _temporary.HasVector(MarkShift)
                ? _temporary.GetVector(MarkShift) : material.GetVector(MarkShift);
            var scale = _temporary.HasFloat(MarkScale)
                ? _temporary.GetFloat(MarkScale) : material.GetFloat(MarkScale);

            var eye = glass.transform.InverseTransformPoint(camera.transform.position);
            var depth = 0f;
            Vector4 corrected;
            if (_adapted)
            {
                var forward = glass.worldToLocalMatrix.MultiplyVector(camera.transform.forward);
                var bounds = glass.localBounds;
                if (!G33ReticleProjection.TryAlignToOptic(eye, forward, bounds.center.y,
                        scale, shift, out corrected, out depth))
                    return;
                if (_loggedPath == null)
                {
                    var offset = eye + forward * depth - bounds.center;
                    if (Mathf.Abs(offset.x) > bounds.extents.x || Mathf.Abs(offset.z) > bounds.extents.z)
                    {
                        MakeMagnifierGreatAgainPlugin.LogWarning(
                            $"G33 3x optical axis falls outside {_child.name} glass. Check riser height "
                            + $"(local vertical offset {offset.z * 1000:F1} mm, half-height {bounds.extents.z * 1000:F1} mm).");
                    }
                }
            }
            else if (!G33ReticleProjection.TryCorrectShift(eye, glass.localBounds.center.y,
                    scale, shift, glass.localToWorldMatrix, glass.worldToLocalMatrix,
                    weapon.worldToLocalMatrix, weapon.rotation, out corrected))
            {
                return;
            }

            _temporary.SetVector(MarkShift, corrected);
            _changed = glass;
            glass.SetPropertyBlock(_temporary, 0);

            // Only the 553's separate linza carries the mark. Its tinted
            // windows and housing share a different renderer and stay put.
            var plane = glass.transform;
            if (_adapted553 && MakeMagnifierGreatAgainPlugin.Keep553NearPlane.Value
                && plane == _sight.transform && plane != _child.transform && plane.childCount == 0)
            {
                var position = plane.localPosition;
                var size = plane.localScale;
                var drawDepth = G33ReticleProjection.Reproject553(camera.nearClipPlane,
                    depth, eye, plane.localRotation, ref position, ref size);
                if (drawDepth > depth)
                {
                    _reprojected = plane;
                    _savedPosition = plane.localPosition;
                    _savedScale = plane.localScale;
                    plane.localPosition = position;
                    plane.localScale = size;
                }
                BeginPass(camera, depth, "553 fixed near plane", drawDepth);
                return;
            }
            BeginPass(camera, depth, "CW FX/Collimator");
        }

        private void BeginPass(Camera camera, float depth, string path, float? drawDepth = null)
        {
            _camera = camera;
            if (_adapted && !drawDepth.HasValue)
            {
                var near = camera.nearClipPlane;
                var adjusted = G33ReticleProjection.NearPlaneForMark(near, depth);
                if (adjusted < near)
                {
                    _savedNear = near;
                    camera.nearClipPlane = adjusted;
                }
            }
            if (_loggedPath != path)
            {
                _loggedPath = path;
                var detail = _adapted
                    ? $", mark depth {depth * 1000:F1} mm, near plane {camera.nearClipPlane * 1000:F1} mm"
                    : "";
                if (drawDepth.HasValue)
                    detail += $", drawn at {drawDepth.Value * 1000:F1} mm";
                MakeMagnifierGreatAgainPlugin.LogInfo(
                    $"G33 3x FOV correction active for {_child.name} on {camera.name} ({path}{detail}).");
            }
        }

        private void AfterCamera(Camera camera)
        {
            if (camera == _camera)
                Restore();
        }

        private void Restore()
        {
            if (_savedNear > 0f && _camera != null)
                _camera.nearClipPlane = _savedNear;
            if (_reprojected != null)
            {
                _reprojected.localPosition = _savedPosition;
                _reprojected.localScale = _savedScale;
            }
            if (_rotated != null)
                _rotated.localRotation = _savedRotation;
            if (_changed != null)
                _changed.SetPropertyBlock(_saved.isEmpty ? null : _saved, 0);
            _savedNear = 0f;
            _reprojected = null;
            _rotated = null;
            _changed = null;
            _camera = null;
        }
    }
}
