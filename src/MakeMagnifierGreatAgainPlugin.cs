using BepInEx;
using BepInEx.Configuration;
using EFT.InventoryLogic;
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
        private static ConfigEntry<int> _slingBlack;
        private static ConfigEntry<int> _slingEpic;
        private static ConfigEntry<int> _backBlack;
        private static ConfigEntry<int> _backEpic;

        private ConfigEntry<int> BindSize(string section, string model)
        {
            return Config.Bind(section, model, 100, new ConfigDescription(
                "Reticle size as a percentage of the default at 3x. 100 keeps the original size. The 1x view is unchanged.",
                new AcceptableValueRange<int>(25, 200)));
        }

        // Resolve the held item on each optic pass. Both weapon slots and
        // magnifier prefabs can be reused without creating a new camera.
        internal static float ReticleSizeMultiplier(EFT.Player player, bool adapted)
        {
            if (player == null)
                return 1f;
            var held = player.HandsController?.Item;
            var equipment = player.InventoryController?.Inventory?.Equipment;
            if (held == null || equipment == null)
                return 1f;

            ConfigEntry<int> setting;
            if (ReferenceEquals(held, equipment.GetSlot(EquipmentSlot.FirstPrimaryWeapon)?.ContainedItem))
                setting = adapted ? _slingEpic : _slingBlack;
            else if (ReferenceEquals(held, equipment.GetSlot(EquipmentSlot.SecondPrimaryWeapon)?.ContainedItem))
                setting = adapted ? _backEpic : _backBlack;
            else
                return 1f;

            return (setting?.Value ?? 100) / 100f;
        }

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
            const string sling = "1 - On sling - 3x reticle size";
            const string back = "2 - On back - 3x reticle size";
            const string black = "Black G33 (%)";
            const string epic = "Tan G33 and both FTCs (%)";
            _slingBlack = BindSize(sling, black);
            _slingEpic = BindSize(sling, epic);
            _backBlack = BindSize(back, black);
            _backEpic = BindSize(back, epic);
            new Harmony(PluginGuid).PatchAll();
            Logger.LogInfo(
                $"{PluginName} {PluginVersion} loaded. " +
                $"G33 proof-of-concept item {G33TestTemplateId} is enabled; " +
                "nested sight aim points are merged into the magnifier, and " +
                "SkeetIR uses its aspect-aware custom optic compositor.");
        }
    }
}
