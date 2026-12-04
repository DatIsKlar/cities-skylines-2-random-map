using System;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.UI.Menu;
using HarmonyLib;
using RandomMap.Systems;
using Unity.Entities;

namespace RandomMap
{
    /// <summary>
    /// Adds a "Random Map" entry to the new-game map list. Starting it loads a default map as the base (climate,
    /// roads, railways, ship lanes, starting tiles) and replaces its terrain, water, resources and forests with a
    /// freshly generated map for a random or chosen seed. See README.md.
    /// </summary>
    public sealed class Mod : IMod
    {
        public static ILog Log { get; } = LogManager
            .GetLogger("RandomMap")
            .SetShowsErrorsInUI(false);

        public const string kHarmonyId = "RandomMap";

        public static RandomMapSetting Settings { get; private set; }

        private Harmony m_Harmony;

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.effectivenessLevel = Level.Info;
            Log.Info("RandomMap loading (target: Cities: Skylines II 1.6.2f1).");

            Settings = new RandomMapSetting(this);
            Settings.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Settings));
            AssetDatabase.global.LoadSettings("RandomMap", Settings, new RandomMapSetting(this));

            // Only non-default values reach the .coc, so check a run against this block.
            Log.Info("Effective settings:");
            Log.Info($"  seed      : {(string.IsNullOrEmpty(Settings.Seed) ? "(random)" : Settings.Seed)}");
            Log.Info($"  base map  : {(Settings.BaseMap == RandomMapSetting.kAnyBaseMap ? "(any)" : Settings.BaseMap)}");
            Log.Info($"  hilliness : {Settings.Hilliness:P0}");
            Log.Info($"  water     : {Settings.WaterAmount:P0}");
            Log.Info($"  resources : {Settings.ResourceAmount:P0}");
            Log.Info($"  forest    : {Settings.ForestAmount:P0}");
            Log.Info($"  own conns : {Settings.OwnConnections}");
            Log.Info($"  last map  : {Settings.LastMap}");

            // After every vanilla system of the phase, so the base map is fully deserialised.
            updateSystem.UpdateAfter<RandomMapLoadSystem>(SystemUpdatePhase.Deserialize);

            // Removes leftover build orders a few frames after a random map that built nets.
            updateSystem.UpdateAt<RandomMapCleanupSystem>(SystemUpdatePhase.MainLoop);

#if DEV_BUILD
            // Local self-test, dev builds only: idle unless Mods/RandomMap/autotest.txt exists.
            updateSystem.UpdateAt<RandomMapAutoTestSystem>(SystemUpdatePhase.UIUpdate);
#endif
            updateSystem.UpdateAt<RandomMapUISystem>(SystemUpdatePhase.UIUpdate);

            try
            {
                m_Harmony = new Harmony(kHarmonyId);
                m_Harmony.PatchAll(typeof(Mod).Assembly);
                foreach (var method in m_Harmony.GetPatchedMethods())
                {
                    Log.Info($"Patched {method.DeclaringType?.Name}.{method.Name}.");
                }
            }
            catch (Exception e)
            {
                m_Harmony = null;
                Log.Error(e, "Patching failed; no random map entries will appear.");
                return;
            }

            // The menu built its map list before the patch existed; rebuild it once.
            try
            {
                MenuUISystem menu = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<MenuUISystem>();
                if (menu != null)
                {
                    AccessTools.Method(typeof(MenuUISystem), "UpdateMaps", new Type[0])?.Invoke(menu, null);
                }
            }
            catch (Exception e)
            {
                Log.Warn(e, "Refreshing the map list failed; the random entries appear after the next list refresh.");
            }
        }

        public void OnDispose()
        {
            Log.Info("RandomMap unloading.");

            m_Harmony?.UnpatchSelf();
            m_Harmony = null;

            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }
        }
    }
}
