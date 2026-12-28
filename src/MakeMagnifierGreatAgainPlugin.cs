using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;

namespace MakeMagnifierGreatAgain
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class MakeMagnifierGreatAgainPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.alanyung-yl.makemagnifiergreatagain";
        public const string PluginName = "MakeMagnifierGreatAgain";
        public const string PluginVersion = "0.7.3";

        internal static MakeMagnifierGreatAgainPlugin Instance { get; private set; }
        internal static ConfigEntry<bool> CorrectG33Fov { get; private set; }
        internal static ConfigEntry<bool> Keep553NearPlane { get; private set; }

        internal static void LogInfo(string message)
        {
            Instance?.Logger.LogInfo(message);
        }

        internal static void LogWarning(string message)
        {
            Instance?.Logger.LogWarning(message);
        }

        public const string G33TestTemplateId = "31d49a6fcf9e8c1864d7e401";
        public const string EpicHighG33TemplateId = "31d49a6fcf9e8c1864d7e420";
        public const string EpicUh1HighG33TemplateId = "31d49a6fcf9e8c1864d7e430";
        public const string EpicExps3LowG33TemplateId = "31d49a6fcf9e8c1864d7e440";

        private void Awake()
        {
            Instance = this;
            CorrectG33Fov = Config.Bind("Optics", "CorrectG33Fov", true,
                "Correct 3x G33 reticle drift and compensate for alignment and clipping on EpicAIO magnifiers. Disable to compare with 0.7.2.");
            Keep553NearPlane = Config.Bind("Diagnostics", "Keep553NearPlane", true,
                "Keep the original 3x camera clipping distance for the EOTech 553 on the tan G33 and both FTC mounts. Disable to compare with RC2 while CorrectG33Fov stays on.");
            new Harmony(PluginGuid).PatchAll();
            Logger.LogInfo(
                $"{PluginName} {PluginVersion} loaded. " +
                $"G33 proof-of-concept item {G33TestTemplateId} is enabled; " +
                "nested sight aim points are merged into the magnifier, and " +
                "SkeetIR uses its aspect-aware custom optic compositor.");
        }
    }
}
