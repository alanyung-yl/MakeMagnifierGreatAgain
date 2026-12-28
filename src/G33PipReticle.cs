using System.Collections.Generic;
using EFT;
using EFT.Animations;
using EFT.CameraControl;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace MakeMagnifierGreatAgain
{
    internal sealed class G33PipReticle : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<ProceduralWeaponAnimation, float> AimWeight =
            AccessTools.FieldRefAccess<ProceduralWeaponAnimation, float>("_aimingWeight");
        private static readonly AccessTools.FieldRef<ProceduralWeaponAnimation, Player.FirearmController> Firearm =
            AccessTools.FieldRefAccess<ProceduralWeaponAnimation, Player.FirearmController>("_firearmController");
        private static readonly int Mark = Shader.PropertyToID("_MarkTex");
        private static readonly int Shift = Shader.PropertyToID("_MarkShift");
        private static readonly int Scale = Shader.PropertyToID("_MarkScale");
        private static readonly int Tint = Shader.PropertyToID("_Color");
        private static readonly Vector2[] Uvs = { Vector2.zero, Vector2.right, Vector2.one, Vector2.up };
        private readonly Vector3[] _corners = new Vector3[4];
        private readonly HashSet<Camera> _hiddenIn = new();
        private ProceduralWeaponAnimation _animation;
        private ProceduralWeaponAnimation.SightNBone _aim;
        private OpticSight _optic;
        private Mesh _quad;
        private Material _ink;
        private Texture2D _cross;
        private CommandBuffer _draw;
        private Camera _attached;
        private MaterialPropertyBlock _sourceProperties;
        private Renderer _hiddenGlass;
        private Renderer _referenceGlass;
        private Texture _referenceMark;
        private int _referenceMode, _referenceZero;
        private bool _referenceTest, _ready;
        private string _lastMessage;

        internal void Configure(ProceduralWeaponAnimation animation, ProceduralWeaponAnimation.SightNBone aim,
            OpticSight optic)
        {
            if (_animation != animation || _aim != aim || _optic != optic)
                _ready = false;
            _animation = animation;
            _aim = aim;
            _optic = optic;
        }

        private void OnEnable()
        {
            Camera.onPreCull += BeforeCamera;
            Camera.onPostRender += AfterCamera;
        }

        private void BeforeCamera(Camera camera)
        {
            var manager = CameraManager.Instance;
            var optics = manager != null ? manager.OpticCameraManager : null;
            if (optics == null || (camera != optics.Camera && camera != manager.Camera))
                return;
            if (_animation == null || _optic == null || !_optic.isActiveAndEnabled
                || !_animation.FirstPersonPointOfView || !_animation.IsAiming
                || optics.CurrentOpticSight != _optic || NestedSightAimPatch.GetSelectedAim(_animation) != _aim
                || _aim.ScopePrefabCache == null || _aim.ScopePrefabCache.CurrentModOpticSight != _optic)
            {
                _ready = false;
                return;
            }
            var child = NestedSightAimPatch.FindCollapsedG33ChildAim(_animation, _aim.ScopePrefabCache)?.ScopePrefabCache;
            var mode = child != null ? child.CurrentModeId : -1;
            var sight = mode >= 0 && mode < child.ModesCount ? child.GetScopeModeInfo(mode)?.CollimatorSight : null;
            var glass = sight != null && sight.isActiveAndEnabled ? sight.CollimatorMeshRenderer : null;
            if (glass == null || !glass.enabled || !glass.gameObject.activeInHierarchy
                || (glass.forceRenderingOff && glass != _hiddenGlass))
            {
                _ready = false;
                Report("native fallback: no active child collimator renderer");
                return;
            }
            if (camera == optics.Camera)
            {
                DetachDraw();
                if (!Prepare(camera, glass, mode, child))
                    return;
                _draw.Clear();
                _draw.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                _draw.SetViewProjectionMatrices(Matrix4x4.identity,
                    GL.GetGPUProjectionMatrix(G33PipProjection.Projection, camera.targetTexture != null));
                _draw.DrawMesh(_quad, Matrix4x4.identity, _ink, 0, 0);
                _draw.SetViewProjectionMatrices(camera.worldToCameraMatrix,
                    GL.GetGPUProjectionMatrix(camera.projectionMatrix, camera.targetTexture != null));
                camera.AddCommandBuffer(CameraEvent.AfterEverything, _draw);
                _attached = camera;
            }
            if (_ready && glass == _referenceGlass)
            {
                _hiddenGlass = glass;
                _hiddenIn.Add(camera);
                glass.forceRenderingOff = true;
            }
        }

        private bool Prepare(Camera camera, Renderer glass, int mode, ScopePrefabCache child)
        {
            var source = glass.sharedMaterial;
            var test = MakeMagnifierGreatAgainPlugin.PipTestMark.Value;
            _sourceProperties ??= new MaterialPropertyBlock();
            glass.GetPropertyBlock(_sourceProperties);
            var artwork = _sourceProperties.HasTexture(Mark) ? _sourceProperties.GetTexture(Mark)
                : source != null && source.HasProperty(Mark) ? source.GetTexture(Mark) : null;
            if (!test && (source == null || artwork == null || !source.HasProperty(Scale) || !source.HasProperty(Shift)))
            {
                _ready = false;
                Report("native fallback: missing child mark or projection properties");
                return false;
            }
            if (_ink == null)
            {
                // EFT's marks store their artwork in alpha, including textures with black RGB.
                var shader = Shader.Find("GUI/Text Shader");
                if (shader == null || !shader.isSupported)
                {
                    _ready = false;
                    Report("native fallback: alpha-mask shader unavailable");
                    return false;
                }
                _ink = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                _quad = new Mesh { name = "MMGA PiP reticle quad" };
                _quad.vertices = _corners;
                _quad.uv = Uvs;
                _quad.colors = new[] { Color.white, Color.white, Color.white, Color.white };
                _quad.triangles = new[] { 0, 2, 1, 0, 3, 2 };
                _draw = new CommandBuffer { name = "MMGA G33 PiP reticle" };
            }

            var zero = _aim.Mod.GetCurrentOpticCalibrationDistance();
            if (!_ready || _referenceGlass != glass || _referenceMark != artwork
                || _referenceMode != mode || _referenceZero != zero || _referenceTest != test)
            {
                _ready = false;
                if (test)
                {
                    float aspect = (float)camera.pixelWidth / Mathf.Max(1, camera.pixelHeight);
                    for (int i = 0; i < 4; i++)
                        _corners[i] = new Vector3((2f * Uvs[i].x - 1f) * 0.06f / aspect,
                            (2f * Uvs[i].y - 1f) * 0.06f, -1f);
                }
                else
                {
                    // Keep the native mark visible through ADS entry. Capture its image-space
                    // footprint once at rest; recoil never supplies new corner positions.
                    if (AimWeight(_animation) < 0.98f || Firearm(_animation)?.IsTriggerPressed == true)
                        return false;
                    var scale = _sourceProperties.HasFloat(Scale) ? _sourceProperties.GetFloat(Scale) : source.GetFloat(Scale);
                    var shift = _sourceProperties.HasVector(Shift) ? _sourceProperties.GetVector(Shift) : source.GetVector(Shift);
                    var eye = glass.transform.InverseTransformPoint(camera.transform.position);
                    var clipFromGlass = camera.nonJitteredProjectionMatrix * camera.worldToCameraMatrix * glass.localToWorldMatrix;
                    for (int i = 0; i < 4; i++)
                    {
                        if (!G33PipProjection.TryProjectUv(Uvs[i], eye, glass.localBounds.center.y,
                            shift, scale, clipFromGlass, out _corners[i]))
                        {
                            Report("native fallback: invalid collimator projection");
                            return false;
                        }
                    }
                }
                _quad.vertices = _corners;
                _quad.RecalculateBounds();
                _referenceGlass = glass;
                _referenceMark = artwork;
                _referenceMode = mode;
                _referenceZero = zero;
                _referenceTest = test;
                _ready = true;
                Report($"{(test ? "center test" : "child artwork")} on {camera.name}, host={_aim.ScopePrefabCache.name}, child={child.name}, zero={zero}m");
            }
            _ink.mainTexture = test ? TestCross() : artwork;
            var color = test ? Color.cyan : _sourceProperties.HasColor(Tint) ? _sourceProperties.GetColor(Tint)
                : source.HasProperty(Tint) ? source.GetColor(Tint) : Color.red;
            // A collimator adds emitted light; its tint alpha isn't its mark opacity.
            color.a = 1f;
            _ink.color = color;
            return true;
        }

        private Texture TestCross()
        {
            if (_cross != null) return _cross;
            const int size = 33;
            _cross = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var pixels = new Color32[size * size];
            for (int i = 2; i < size - 2; i++)
            {
                pixels[i * size + size / 2] = Color.white;
                pixels[size / 2 * size + i] = Color.white;
            }
            _cross.SetPixels32(pixels);
            _cross.Apply(false, true);
            return _cross;
        }

        private void Report(string message)
        {
            if (_lastMessage == message) return;
            _lastMessage = message;
            MakeMagnifierGreatAgainPlugin.LogInfo("G33 PiP reticle: " + message);
        }

        private void AfterCamera(Camera camera)
        {
            if (camera == _attached) DetachDraw();
            if (_hiddenIn.Remove(camera) && _hiddenIn.Count == 0) RestoreGlass();
        }

        private void DetachDraw()
        {
            if (_attached != null) _attached.RemoveCommandBuffer(CameraEvent.AfterEverything, _draw);
            _attached = null;
        }

        private void RestoreGlass()
        {
            if (_hiddenGlass != null) _hiddenGlass.forceRenderingOff = false;
            _hiddenIn.Clear();
            _hiddenGlass = null;
        }

        private void OnDisable()
        {
            Camera.onPreCull -= BeforeCamera;
            Camera.onPostRender -= AfterCamera;
            DetachDraw();
            RestoreGlass();
            _ready = false;
        }

        private void OnDestroy()
        {
            _draw?.Release();
            if (_ink != null) Destroy(_ink);
            if (_quad != null) Destroy(_quad);
            if (_cross != null) Destroy(_cross);
        }
    }

    internal static class G33PipProjection
    {
        // Keep the original clip X, Y and W for perspective-correct sampling of
        // angled glass. Put only the optical ink at near depth in the finished PiP.
        internal static readonly Matrix4x4 Projection = new Matrix4x4
        {
            m00 = 1f, m11 = 1f, m22 = 0.99999f, m32 = -1f
        };

        // Invert CW FX/Collimator's vertex projection, including its inverted texture Y.
        internal static bool TryProjectUv(Vector2 uv, Vector3 eye, float glassY, Vector4 shift,
            float scale, Matrix4x4 clipFromGlass, out Vector3 corner)
        {
            corner = default;
            if (scale <= 0.0001f || Mathf.Abs(shift.y) < 0.0001f) return false;
            float inverseProjection = (eye.y - shift.y - glassY / scale) / (shift.y * shift.y);
            var vertex = new Vector4(scale * (eye.x - shift.x - (2 * uv.x - 1) * inverseProjection),
                glassY, scale * (eye.z - shift.z + (2 * uv.y - 1) * inverseProjection), 1);
            var clip = clipFromGlass * vertex;
            if (!(clip.w > 0.00001f) || float.IsInfinity(clip.w)) return false;
            corner = new Vector3(clip.x, clip.y, -clip.w);
            return !float.IsNaN(clip.x) && !float.IsInfinity(clip.x)
                && !float.IsNaN(clip.y) && !float.IsInfinity(clip.y);
        }
    }
}
