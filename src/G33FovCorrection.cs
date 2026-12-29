using System.Collections.Generic;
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
        private static readonly System.Type CustomizedMod =
            HarmonyLib.AccessTools.TypeByName("WeaponCustomizer.CustomizedMod");
        private readonly List<(Transform Slot, Vector3 Original)> _railSlots =
            new List<(Transform, Vector3)>();
        private ProceduralWeaponAnimation _animation;
        private ProceduralWeaponAnimation.SightNBone _aim;
        private OpticSight _optic;
        private ScopePrefabCache _child;
        private bool _adapted;
        private CollimatorSight _sight;
        private MeshRenderer _epicReticle;
        private Renderer _isolatedMark;
        private readonly MarkOverride _mark = new MarkOverride();
        private Transform _rotated;
        private Quaternion _savedRotation;
        private Transform _reprojected;
        private Vector3 _savedPosition;
        private Vector3 _savedScale;
        private Camera _camera;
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
            CaptureRailSlots(aim.ScopePrefabCache.transform);
        }

        // Weapon Customizer moves the slot bones, including those on risers.
        // Read the authored positions at activation, never from the first ADS
        // frame, which can already contain a saved weapon preset.
        private void CaptureRailSlots(Transform host)
        {
            _railSlots.Clear();
            if (_child == null || CustomizedMod == null)
                return;

            for (var slot = _child.transform; slot != null && slot != host; slot = slot.parent)
            {
                var mod = slot.GetComponent(CustomizedMod);
                if (mod == null)
                    continue;
                var data = CustomizedMod.GetProperty("Customization")?.GetValue(mod);
                if (data?.GetType().GetField("OriginalPosition")?.GetValue(data) is Vector3 original)
                    _railSlots.Add((slot, original));
            }
        }

        private float RailDeltaY(Renderer glass)
        {
            var delta = Vector3.zero;
            foreach (var (slot, original) in _railSlots)
            {
                if (slot != null && slot.parent != null)
                    delta += slot.parent.TransformVector(slot.localPosition - original);
            }
            return glass.worldToLocalMatrix.MultiplyVector(delta).y;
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

        internal static ScopePrefabCache.ScopeModeInfo CurrentMode(ScopePrefabCache cache)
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
                || _aim == null || NestedSightAimPatch.GetSelectedAim(_animation) != _aim
                || _child == null || CurrentMode(_aim.ScopePrefabCache)?.OpticSight != _optic
                || !_child.transform.IsChildOf(_aim.ScopePrefabCache.transform))
            {
                return;
            }

            var player = EFT.GamePlayerOwner.MyPlayer;
            if (player != null && player.ProceduralWeaponAnimation != _animation)
                return;

            var sight = CurrentMode(_child)?.CollimatorSight;
            if (sight == null || !sight.isActiveAndEnabled)
                return;
            var multiplier = MakeMagnifierGreatAgainPlugin.ReticleSizeMultiplier(player, _adapted);
            if (multiplier == 1f && !_adapted && _railSlots.Count == 0
                && player != null && player.RibcageScaleCurrent >= 1f)
                return;

            if (_sight != sight)
            {
                _sight = sight;
                _epicReticle = FindEpicReticle(sight.transform);
                var mark = _epicReticle != null ? _epicReticle : sight.CollimatorMeshRenderer;
                _isolatedMark = mark != null && mark.sharedMaterials.Length == 1
                    && (mark == _epicReticle || mark.transform == sight.transform) ? mark : null;
                _loggedPath = null;
            }

            if (_epicReticle != null)
                CorrectEpicReticle(camera, multiplier);
            else
                CorrectCollimator(camera, sight.CollimatorMeshRenderer, multiplier);
        }

        // CompM5, LCO and 551 use an invisible "Reticle Surrogate" on
        // the CollimatorSight. The visible mark is a separate child mesh.
        internal static MeshRenderer FindEpicReticle(Transform parent)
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

        // Each camera pass owns its overrides. Never edit a shared sight material.
        internal sealed class MarkOverride
        {
            private MaterialPropertyBlock _saved;
            private MaterialPropertyBlock _temporary;
            private Renderer _changed;

            private MaterialPropertyBlock Read(Renderer renderer)
            {
                _saved ??= new MaterialPropertyBlock();
                _temporary ??= new MaterialPropertyBlock();
                renderer.GetPropertyBlock(_saved, 0);
                if (_saved.isEmpty)
                    renderer.GetPropertyBlock(_temporary);
                else
                    renderer.GetPropertyBlock(_temporary, 0);
                return _temporary;
            }

            internal MaterialPropertyBlock ReadCollimator(Renderer renderer, Material material,
                out Vector4 shift, out float scale)
            {
                var properties = Read(renderer);
                shift = properties.HasVector(MarkShift)
                    ? properties.GetVector(MarkShift) : material.GetVector(MarkShift);
                scale = properties.HasFloat(MarkScale)
                    ? properties.GetFloat(MarkScale) : material.GetFloat(MarkScale);
                return properties;
            }

            internal void Apply(Renderer renderer)
            {
                _changed = renderer;
                renderer.SetPropertyBlock(_temporary, 0);
            }

            internal void Restore()
            {
                if (_changed != null)
                    _changed.SetPropertyBlock(_saved.isEmpty ? null : _saved, 0);
                _changed = null;
            }

            internal void ScaleEpic(Renderer renderer, float multiplier)
            {
                var material = renderer.sharedMaterial;
                if (multiplier == 1f || material == null || !material.HasProperty(ReticleSize))
                    return;
                var properties = Read(renderer);
                var size = properties.HasFloat(ReticleSize)
                    ? properties.GetFloat(ReticleSize) : material.GetFloat(ReticleSize);
                properties.SetFloat(ReticleSize, size * multiplier);
                Apply(renderer);
            }

            // SkeetIR owns alignment. Scale the live mark for daylight, or
            // supply only the two overrides for its post-thermal DrawMesh.
            internal MaterialPropertyBlock ScaleClipOn(Camera camera, Renderer glass,
                Material projected, float multiplier)
            {
                if (glass == null || multiplier == 1f)
                    return null;
                var material = projected != null ? projected : glass.sharedMaterial;
                if (material == null || !material.HasProperty(MarkShift)
                    || !material.HasProperty(MarkScale))
                    return null;

                Vector4 shift;
                float scale;
                if (projected != null)
                {
                    // The overlay has its own material and never consumes
                    // property blocks from the hidden live renderer.
                    _temporary ??= new MaterialPropertyBlock();
                    _temporary.Clear();
                    shift = projected.GetVector(MarkShift);
                    scale = projected.GetFloat(MarkScale);
                }
                else
                    ReadCollimator(glass, material, out shift, out scale);

                var eye = glass.transform.InverseTransformPoint(camera.transform.position);
                if (!G33ReticleProjection.TryScaleMark(eye, glass.localBounds.center.y,
                        0f, scale, multiplier, ref shift, out var adjusted))
                    return null;

                _temporary.SetFloat(MarkScale, adjusted);
                _temporary.SetVector(MarkShift, shift);
                if (projected != null)
                    return _temporary;
                Apply(glass);
                return null;
            }
        }

        private void CorrectEpicReticle(Camera camera, float multiplier)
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

            // Epic uses angular size on the visible child, independent of
            // the surrogate collimator and the sight's rail position.
            _mark.ScaleEpic(_epicReticle, multiplier);

            _rotated = mesh;
            _savedRotation = original;
            mesh.localRotation = rotation;
            // The Epic shader already sizes the mark by view angle. Its
            // visible plane can be offset from the pivot (e.g. the MRO).
            var center = mesh.TransformPoint(_epicReticle.localBounds.center);
            var depth = Vector3.Dot(center - camera.transform.position, camera.transform.forward);
            BeginPass(camera, _epicReticle, depth, "Epic red dot");
        }

        private void CorrectCollimator(Camera camera, Renderer glass, float multiplier)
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

            var properties = _mark.ReadCollimator(glass, material, out var shift, out var scale);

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
            else
            {
                var shifted = G33ReticleProjection.TryCorrectShift(eye, glass.localBounds.center.y,
                    scale, shift, glass.localToWorldMatrix, glass.worldToLocalMatrix,
                    weapon.worldToLocalMatrix, weapon.rotation, out corrected);
                if (!shifted && _railSlots.Count == 0 && multiplier == 1f)
                    return;
                if (_railSlots.Count > 0)
                {
                    var center = glass.transform.TransformPoint(glass.localBounds.center);
                    depth = Vector3.Dot(center - camera.transform.position, camera.transform.forward);
                }
            }

            if ((_railSlots.Count > 0 || multiplier != 1f) && G33ReticleProjection.TryScaleMark(
                    eye, glass.localBounds.center.y, _railSlots.Count > 0 ? RailDeltaY(glass) : 0f,
                    scale, multiplier, ref corrected, out var adjusted))
                properties.SetFloat(MarkScale, adjusted);
            properties.SetVector(MarkShift, corrected);
            _mark.Apply(glass);
            BeginPass(camera, glass, depth, "CW FX/Collimator");
        }

        private void BeginPass(Camera camera, Renderer mark, float depth, string path)
        {
            _camera = camera;
            var plane = mark.transform;
            var drawDepth = depth;
            // Leave camera clipping, physical glass, mounts and housing alone.
            // Both supported shaders use a dedicated leaf for the visible mark.
            if ((_adapted || _railSlots.Count > 0) && mark == _isolatedMark
                && G33ReticleProjection.NeedsClearance(camera.nearClipPlane, depth)
                && plane != _child.transform && plane.childCount == 0)
            {
                var position = plane.localPosition;
                var size = plane.localScale;
                var eye = plane.InverseTransformPoint(camera.transform.position);
                drawDepth = G33ReticleProjection.ReprojectMark(camera.nearClipPlane,
                    depth, eye, plane.localRotation, ref position, ref size);
                if (drawDepth > depth)
                {
                    _reprojected = plane;
                    _savedPosition = plane.localPosition;
                    _savedScale = plane.localScale;
                    plane.localPosition = position;
                    plane.localScale = size;
                }
            }
            if (_loggedPath != path)
            {
                _loggedPath = path;
                var detail = _adapted || _railSlots.Count > 0
                    ? $", mark depth {depth * 1000:F1} mm, near plane {camera.nearClipPlane * 1000:F1} mm, drawn at {drawDepth * 1000:F1} mm"
                    : "";
                if (_railSlots.Count > 0 && mark != _epicReticle)
                    detail += $", rail offset {RailDeltaY(mark) * 1000:F1} mm";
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
            if (_reprojected != null)
            {
                _reprojected.localPosition = _savedPosition;
                _reprojected.localScale = _savedScale;
            }
            if (_rotated != null)
                _rotated.localRotation = _savedRotation;
            _mark.Restore();
            _reprojected = null;
            _rotated = null;
            _camera = null;
        }
    }
}
