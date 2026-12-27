using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.SceneLoading;
using UnityEngine;

namespace CustomMaps
{
    /// <summary>
    /// Registers custom maps with Nuclear Option.
    ///
    /// The game has no map mod type — <c>MapKey.AddressableWorkshop</c>,
    /// <c>AddressableAppData</c> and <c>AddressableBuiltin</c> are all
    /// <c>throw new NotImplementedException()</c>, and
    /// <c>NuclearOption.Workshop.SubscribedItemType</c> knows only about missions and
    /// liveries. What does exist is <c>MapKey.KeyType.GameWorldPrefab</c>: a map is a
    /// prefab instantiated into the shared GameWorld scene, looked up by name in two
    /// hard arrays. This plugin appends to those arrays.
    /// </summary>
    [BepInPlugin(Guid, "Custom Maps", Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.javoski.custommaps";
        public const string Version = "1.5.1";

        internal static Plugin Instance { get; private set; }
        static ManualLogSource _log;

        /// <summary>Set when a critical patch target could not be resolved. Registration is
        /// suppressed entirely rather than left half-working — on a dedicated server a
        /// partially registered map kicks every joining client.</summary>
        internal static bool Disabled { get; private set; }

        internal static ConfigEntry<string> MapDirectories;
        internal static ConfigEntry<bool> DebugLogging;
        internal static ConfigEntry<bool> ScanWorkshop;
        internal static ConfigEntry<bool> ValidateOnLoad;
        internal static ConfigEntry<string> DonorMap;
        internal static ConfigEntry<bool> BorrowDetailRenderer;
        internal static ConfigEntry<bool> MissionEditorMapTiles;
        internal static ConfigEntry<int> NewMissionTileCopies;


        void Awake()
        {
            Instance = this;
            _log = Logger;

            BindConfig();

            if (!AssertPatchTargets())
            {
                Disabled = true;
                LogError("one or more critical game members could not be resolved — no maps will be registered. " +
                         "This build of Custom Maps does not match this build of the game.");
                return;
            }

            if (!ApplyPatches())
            {
                Disabled = true;
                return;
            }

            EnsureMapsFolder();

            // Opening a bundle only maps its header, so this is milliseconds even for a
            // 1.4 GB map. Its hash, which names it in multiplayer, is worked out on a thread
            // of its own and the map registered once that is in (SettleWhenHashed); its
            // terrain is read in the background once a mission on it is on the way
            // (LoadedMap.BeginWarmUp). Done here rather than lazily so that a missing or
            // corrupt bundle is reported at startup instead of at the moment someone tries
            // to host with it.
            try
            {
                BundleLoader.ScanAndLoad();
                StartCoroutine(BundleLoader.SettleWhenHashed());
            }
            catch (Exception e)
            {
                LogError($"scanning for map bundles failed: {e}");
            }

            ApplyLakeWaterPatches();

            LogInfo($"v{Version} ready. Map directories: {string.Join(" | ", ResolveMapDirectories())}");
        }

        /// <summary>
        /// Points the game's water tests at a custom map's raised lakes, when an installed map has
        /// any (its manifest lists them). They touch 78 of the game's own methods, so a game
        /// without such a map runs them as they are; the helpers they call give the sea's own
        /// answer wherever there is no lake, so once applied the base maps play exactly as before.
        /// Done at start-up, before anything has run those methods, so nothing has compiled the
        /// originals into a caller. A map whose sheets are found without its manifest listing them
        /// applies them when it is prepared instead.
        /// </summary>
        static void ApplyLakeWaterPatches()
        {
            try
            {
                foreach (LoadedMap map in BundleLoader.Maps)
                {
                    if (map.Manifest?.Lakes == null || map.Manifest.Lakes.Count == 0) continue;

                    Patches.LakeWaterPatches.Apply(new Harmony(Guid));
                    return;
                }
            }
            catch (Exception e)
            {
                LogWarning($"lake water: {e.Message}");
            }
        }

        /// <summary>
        /// Surfaces a join failure in the UI as well as the log.
        ///
        /// The vanilla path for an unresolvable map is a console error followed by
        /// <c>Client.Disconnect()</c>, which puts the player back at the menu with
        /// nothing on screen to explain it. This is the same channel the build-number
        /// mismatch uses. Headless has no UI, and the singleton may not exist yet, so
        /// every failure here is swallowed — a broken error message must not become a
        /// second error.
        /// </summary>
        internal static void ShowJoinFailure(string message)
        {
            if (GameManager.IsHeadless) return;
            try
            {
                NuclearOption.Networking.Lobbies.FlashErrorMessageSingleton.ShowError(message, 20f);
            }
            catch (Exception e)
            {
                LogDebug($"could not show the error modal: {e.Message}");
            }
        }

        void BindConfig()
        {
            MapDirectories = Config.Bind(
                "General", "MapDirectories", "",
                "Extra directories to scan for .nomap and .nomapz bundles, separated by ';'. These are searched " +
                "before the defaults. Leave empty to use only BepInEx/plugins/NOCustomMaps/maps and " +
                "the CustomMaps folder under the game's persistent data path.");

            ScanWorkshop = Config.Bind(
                "General", "ScanWorkshop", true,
                "Also load maps from subscribed Steam Workshop items: every item folder under " +
                "steamapps/workshop/content/2168680 that holds a .nomap or .nomapz. Searched after every other " +
                "folder, so a map installed by hand or by NOMM wins over the same map from the Workshop.");

            DebugLogging = Config.Bind(
                "General", "DebugLogging", false,
                "Verbose logging, prefixed [CM-DBG]. Includes the full map catalogue after every " +
                "change and the MapPrefix of every loaded map.");

            ValidateOnLoad = Config.Bind(
                "General", "ValidateOnLoad", true,
                "Validate each map prefab before registering it, and refuse to register one that " +
                "fails. Turning this off will not make a broken map work; it will move the failure " +
                "from a log line to a hard lock partway through loading.");

            MissionEditorMapTiles = Config.Bind(
                "General", "MissionEditorMapTiles", true,
                "Show the installed custom maps as tiles in the mission editor's New Mission panel, after Heartland " +
                "and Ignus Archipelago, in a list that scrolls. Off leaves the panel as the game has it, and a " +
                "mission's map is then set by hand (MapKey.Path). Applies at the next start.");

            BorrowDetailRenderer = Config.Bind(
                "Advanced", "BorrowDetailRenderer", true,
                "Clone the donor map's DetailRenderer_Base subtree (TerrainHeightMap, DetailRenderer, " +
                "GrassRenderer, TreeRenderer) into custom maps. These are per-map SceneSingletons that " +
                "a bundle cannot author, and without them terrain renders bare — no grass, no trees, " +
                "and no error. Turn off only if a map ships its own.");

            DonorMap = Config.Bind(
                "Advanced", "DonorMap", "Terrain1",
                "PrefabName of the shipped map to copy base-game assets from — the terrain " +
                "PhysicsMaterial that TerrainHeightMap and TerrainScatter test against, and the " +
                "faction music array. 'Terrain1' is Heartland, 'Terrain_naval' is Ignus Archipelago.");

            NewMissionTileCopies = Config.Bind(
                "Advanced", "NewMissionTileCopies", 1,
                new ConfigDescription(
                    "Testing only. Shows each custom map this many times in the mission editor's New Mission panel, " +
                    "to try its scrolling list with many maps; every copy selects the same map. Leave at 1.",
                    new AcceptableValueRange<int>(1, 50)));
        }

        /// <summary>
        /// Search roots for <c>.nomap</c> and <c>.nomapz</c> bundles, highest precedence first.
        ///
        /// The plugin folder comes before the persistent data path deliberately. The
        /// release archive extracts over the game directory, so that is where a server
        /// operator's files land and what they already rsync; a headless server often
        /// runs under a service account whose LocalLow is not the one the person
        /// installing the map was looking at.
        /// </summary>
        internal static List<string> ResolveMapDirectories()
        {
            var dirs = new List<string>();

            string configured = MapDirectories?.Value;
            if (!string.IsNullOrWhiteSpace(configured))
                foreach (string part in configured.Split(';'))
                    if (!string.IsNullOrWhiteSpace(part)) dirs.Add(part.Trim());

            // Both layouts are in the wild and both are reasonable, so both are searched:
            // the DLL dropped straight into BepInEx/plugins/ (which is what the release
            // archive produces), or the DLL in its own subfolder next to a maps/ folder
            // (which is how NOSMR, LoadoutPresets and ConfigurationManager are laid out,
            // and what most people do by hand). Discovery dedupes by full path, so the
            // overlap costs nothing.
            string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(pluginDir))
            {
                dirs.Add(Path.Combine(pluginDir, "maps"));
                dirs.Add(Path.Combine(pluginDir, "NOCustomMaps", "maps"));

                // Maps installed by NOMM. It lists a map as an add-on of this plugin and unpacks
                // each add-on into addons/<its id>/ beside the DLL, with whatever folders its
                // archive holds; it cannot be told to use maps/. Every folder under addons/ is
                // therefore searched too. NOMM switches an add-on off by moving its folder out
                // of addons/, so a map switched off there is no longer found here.
                AddAddonFolders(dirs, Path.Combine(pluginDir, "addons"));
                AddAddonFolders(dirs, Path.Combine(pluginDir, "NOCustomMaps", "addons"));
            }

            // Application.persistentDataPath is %LOCALAPPDATA%Low\Shockfront\NuclearOption.
            string persistent = Application.persistentDataPath;
            if (!string.IsNullOrEmpty(persistent))
                dirs.Add(Path.Combine(persistent, "CustomMaps"));

            if (ScanWorkshop == null || ScanWorkshop.Value)
                AddWorkshopFolders(dirs);

            return dirs;
        }

        const string WorkshopAppId = "2168680";

        /// <summary>
        /// Maps posted to the Steam Workshop. The game has no map item type, but Steam downloads any item a
        /// player subscribes to into <c>steamapps/workshop/content/2168680/&lt;item id&gt;/</c> all the same;
        /// nothing looked there for bundles. This runs at plugin start, before the game has initialised
        /// Steam, so the folders are found by path rather than through ISteamUGC: the Steam library that
        /// holds the game (<c>steamapps/common/Nuclear Option</c> → <c>steamapps/workshop</c>), and the
        /// game folder's own <c>steamapps</c>, which is where a dedicated server installed with SteamCMD
        /// keeps its downloads. Only item folders that hold a bundle are added, so the ~100 mission and
        /// livery items a player typically has cost one directory listing each. An item that finishes
        /// downloading after the game has started is picked up at the next start.
        /// </summary>
        static void AddWorkshopFolders(List<string> dirs)
        {
            var roots = new List<string>();
            try
            {
                string game = Paths.GameRootPath;
                DirectoryInfo steamapps = Directory.GetParent(game)?.Parent;
                if (steamapps != null)
                    roots.Add(Path.Combine(steamapps.FullName, "workshop", "content", WorkshopAppId));
                roots.Add(Path.Combine(game, "steamapps", "workshop", "content", WorkshopAppId));
            }
            catch (Exception e)
            {
                LogWarning("could not work out the Workshop folder: " + e.Message);
                return;
            }

            int added = 0;
            foreach (string root in roots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string item in Directory.GetDirectories(root))
                    {
                        if (Directory.GetFiles(item, "*.nomap").Length == 0 &&
                            Directory.GetFiles(item, "*.nomapz").Length == 0) continue;
                        dirs.Add(item);
                        added++;
                    }
                }
                catch (Exception e)
                {
                    LogWarning("could not list Workshop items in " + root + ": " + e.Message);
                }
            }
            if (added > 0)
                LogInfo($"{added} Workshop item(s) hold a map bundle");
        }

        /// <summary>Every folder under <paramref name="addons"/>, at any depth, if it exists. A
        /// folder that cannot be listed is logged and skipped.</summary>
        static void AddAddonFolders(List<string> dirs, string addons)
        {
            try
            {
                if (!Directory.Exists(addons)) return;
                dirs.AddRange(Directory.GetDirectories(addons, "*", SearchOption.AllDirectories));
            }
            catch (Exception e)
            {
                LogWarning($"could not list {addons}: {e.Message}");
            }
        }

        /// <summary>
        /// Creates the plugin's <c>maps</c> folder on first start, so a player installing a map
        /// has an obvious place to put it instead of having to know the folder's name.
        ///
        /// Nothing is created when either plugin-relative maps folder already exists. With the
        /// DLL in its own <c>NOCustomMaps</c> folder, the folder goes next to it; with the DLL
        /// dropped straight into <c>BepInEx/plugins/</c>, it goes in <c>NOCustomMaps/maps</c>
        /// under it rather than a bare <c>plugins/maps</c>, since both are searched and the
        /// named one says whose it is. A failure (a read-only install, say) is only logged:
        /// the folder is a convenience, and every other search root still works without it.
        /// </summary>
        static void EnsureMapsFolder()
        {
            try
            {
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(pluginDir)) return;

                string beside = Path.Combine(pluginDir, "maps");
                string nested = Path.Combine(pluginDir, "NOCustomMaps", "maps");
                if (Directory.Exists(beside) || Directory.Exists(nested)) return;

                bool ownFolder = string.Equals(Path.GetFileName(pluginDir), "NOCustomMaps",
                                               StringComparison.OrdinalIgnoreCase);
                string target = ownFolder ? beside : nested;

                Directory.CreateDirectory(target);
                LogInfo($"created {target}; put .nomap or .nomapz files there");
            }
            catch (Exception e)
            {
                LogWarning($"could not create the maps folder: {e.Message}");
            }
        }

        /// <summary>
        /// Resolves every member the patches and fixups depend on, before Harmony runs.
        ///
        /// Mods break on game updates; the question is only whether they break loudly.
        /// A renamed method would otherwise surface as a Harmony exception buried in a
        /// stack trace, or worse as a patch that silently never applies and a map that
        /// silently never appears. Each miss is named here instead, and a critical miss
        /// takes the whole plugin offline.
        /// </summary>
        static bool AssertPatchTargets()
        {
            bool ok = true;

            // The join path. Without these a custom map cannot load at all.
            ok &= Method(typeof(MapLoader), nameof(MapLoader.TryResolveKey), critical: true);
            ok &= Method(typeof(MapLoader), nameof(MapLoader.Load), critical: true,
                         new[] { typeof(MapDetails), typeof(System.IProgress<float>), typeof(LoadingFade?) });
            ok &= Method(typeof(MapLoader), "TryLoadScene", critical: true);
            ok &= Field(typeof(Mirage.NetworkIdentity), "_sceneId", critical: true);
            ok &= Field(typeof(Mirage.NetworkIdentity), "_hasSpawned", critical: true);
            ok &= Field(typeof(MapLoader), nameof(MapLoader.Maps), critical: true);

            // The BattlefieldGrid fix. Without it two thirds of a 143 km map collapses
            // into the border cells of a grid sized for an 82 km one.
            ok &= Method(typeof(LevelInfo), nameof(LevelInfo.ApplyMapSettings), critical: true);
            ok &= Method(typeof(BattlefieldGrid), nameof(BattlefieldGrid.GenerateGrid), critical: true);

            // Degradations, not failures.
            Method(typeof(MapLoader), nameof(MapLoader.TryGetMapNameFromId), critical: false);
            Method(typeof(MapLoader), nameof(MapLoader.GetMapId), critical: false);
            Method(typeof(MissionPicker), nameof(MissionPicker.SelectMission), critical: false);
            Method(typeof(NuclearOption.MissionEditorScripts.MissionEditorLoadMenuV2),
                   nameof(NuclearOption.MissionEditorScripts.MissionEditorLoadMenuV2.SelectMission), critical: false);
            Method(typeof(NuclearOption.MissionEditorScripts.MissionEditor),
                   nameof(NuclearOption.MissionEditorScripts.MissionEditor.LoadEditor), critical: false,
                   new[] { typeof(NuclearOption.SavedMission.Mission) });
            Method(typeof(NuclearOption.Networking.Lobbies.SteamLobby),
                   nameof(NuclearOption.Networking.Lobbies.SteamLobby.TryJoinLobby), critical: false);
            Field(typeof(NuclearOption.Networking.Lobbies.SteamLobby), "_joinedLobby", critical: false);
            Field(typeof(MapSettings), "factionMusic", critical: false);
            Field(typeof(NuclearOption.Effects.TerrainHeightMap), "terrainPhysicMaterials", critical: false);
            Field(typeof(NuclearOption.Effects.TerrainHeightMap), "terrainMaterials", critical: false);
            Field(typeof(Airbase), AirbaseBuilder.TaxiNetworkField, critical: false);
            Field(typeof(BuildingLights), AirbaseBuilder.BuildingLightsRenderersField, critical: false);
            Field(typeof(BuildingLights), AirbaseBuilder.BuildingLightsLightsField, critical: false);
            Field(typeof(Airbase), AirbaseBuilder.ServicePointsField, critical: false);
            Method(typeof(DynamicMap), "MapControls", critical: false);
            Method(typeof(MathExtensions), nameof(MathExtensions.ClampPos), critical: false);
            Field(typeof(DynamicMap), "mapImage", critical: false);
            Field(typeof(DynamicMap), "mapBackground", critical: false);
            Field(typeof(DynamicMap), "mapScaleMaximized", critical: false);
            Method(typeof(LandingGear), "FixedUpdate", critical: false);
            Method(typeof(AeroPart), "UpdateJobFields", critical: false);
            Field(typeof(AeroPart), "submergedAmount", critical: false);
            Method(typeof(RoadPathfinder), nameof(RoadPathfinder.TryPathfind), critical: false);
            Method(typeof(Shockwave), "Start", critical: false);
            Field(typeof(Shockwave), "colliderBuffer", critical: false);
            Field(typeof(Shockwave), "yieldKilotons", critical: false);
            Method(typeof(Airbase), nameof(Airbase.LinkSavedAirbase), critical: false);
            Method(typeof(Airbase), nameof(Airbase.UnlinkSavedAirbase), critical: false);
            Field(typeof(Airbase), "airbaseSettings", critical: false);
            Field(typeof(Airbase), "gridSquares", critical: false);
            Method(typeof(NuclearOption.MissionEditorScripts.AirbasePanel), "Setup", critical: false);
            Method(typeof(NuclearOption.MissionEditorScripts.AirbasePanel), "CaptureRangeChanged", critical: false);
            Method(typeof(NuclearOption.MissionEditorScripts.AirbasePanel), "CheckOverride", critical: false);
            Field(typeof(LandingGear), "aircraft", critical: false);
            Field(typeof(LevelInfo), "waterPlane", critical: false);

            // The HUD's landing glideslope first shown 10 nm long (ApproachLinePatches).
            foreach (string method in ApproachLine.GameMethods)
                Method(typeof(AirbaseOverlay), method, critical: false);
            Field(typeof(AirbaseOverlay), "nearestAirbase", critical: false);

            // The custom maps' tiles in the mission editor's New Mission panel (NewMissionMenuPatches).
            Type newMenu = typeof(NuclearOption.MissionEditorScripts.MissionEditorNewMenuV2);
            Type mapButton = typeof(NuclearOption.MissionEditorScripts.NewMissionMapButton);
            foreach (string[] method in MapTiles.GameMethods)
                Method(method[1] == mapButton.Name ? mapButton : newMenu, method[2], critical: false);
            foreach (string field in new[] { "mapButtons", "selectedMap" })
                Field(newMenu, field, critical: false);
            foreach (string field in new[] { "mapDetails", "text", "image", "button" })
                Field(mapButton, field, critical: false);

            // A mission's own airbase roads (MissionAirbaseRoads).
            Field(typeof(NuclearOption.SavedMission.SavedAirbase), "roads", critical: false);
            Method(typeof(NuclearOption.SavedMission.SavedAirbase), "BeforeSave", critical: false);
            Field(typeof(NuclearOption.MissionEditorScripts.RoadEditor), "roadNetwork", critical: false);
            Field(typeof(NuclearOption.MissionEditorScripts.RoadEditor), "placeRoadButton", critical: false);
            Method(typeof(NuclearOption.MissionEditorScripts.RoadEditor), "VisualizeNetworks", critical: false);
            foreach (string edit in Patches.MissionAirbaseRoadEditPatch.Edits)
                Method(typeof(NuclearOption.MissionEditorScripts.RoadEditor), edit, critical: false);

            // AutoAim is overloaded, so it is named with its parameters in the patches' own checks.
            Method(typeof(Autopilot), "TerrainWaypoint", critical: false);
            Method(typeof(Airbase), nameof(Airbase.RequestLanding), critical: false);
            Field(typeof(AIPilotCombatModes), "attackMode", critical: false);
            Field(typeof(AIPilotCombatModes), "ignoreCollision", critical: false);
            Field(typeof(AIPilotCombatModes), "followTerrain", critical: false);
            Field(typeof(AIHeloTakeoffState), "rotorShaft", critical: false);
            Field(typeof(AIPilotLandingState), "reachedFinal", critical: false);
            Field(typeof(AircraftParameters), "minimumRadarAlt", critical: false);

            // A runway and its take-off starts sharing their strip's traffic (TakeoffStripPatch).
            Method(typeof(Airbase.Runway), nameof(Airbase.Runway.FindCrossingRunways), critical: false, System.Type.EmptyTypes);
            Field(typeof(Airbase.Runway), "crossingRunways", critical: false);

            // One aircraft at a time on a custom map's runway strip (RunwayLockPatches).
            Method(typeof(Airbase.Runway), nameof(Airbase.Runway.OtherAircraftUsingRunway), critical: false, new[] { typeof(Aircraft) });
            Method(typeof(Airbase.Runway), nameof(Airbase.Runway.IsAvailableForTakeoff), critical: false, new[] { typeof(Aircraft) });
            Field(typeof(Airbase.Runway), "takeoffQueue", critical: false);
            Field(typeof(Airbase.Runway), "landingList", critical: false);
            Method(typeof(AIPilotLandingState), "StabilizedApproach", critical: false);
            Method(typeof(AIPilotLandingState), "SwitchMode", critical: false);
            Field(typeof(AIPilotLandingState), "landingMode", critical: false);
            Field(typeof(AIPilotLandingState), "requestedLanding", critical: false);
            Field(typeof(AIPilotLandingState), "runwayUsage", critical: false);

            return ok;
        }

        /// <summary>
        /// Applies each patch class on its own, rather than through
        /// <c>Harmony.PatchAll</c>.
        ///
        /// <c>PatchAll</c> is all-or-nothing: one class that fails to apply throws out
        /// of the whole call, and the exception names the offending <em>method</em> but
        /// gives no indication of what else did or did not get patched. That turned a
        /// single mistyped parameter name into a total outage of the plugin — including
        /// bundle discovery, which has nothing to do with Harmony at all.
        ///
        /// Patching per class means a failure is named, contained, and only fatal when
        /// the class is actually on the critical path.
        /// </summary>
        static bool ApplyPatches()
        {
            var harmony = new Harmony(Guid);
            bool ok = true;

            // Registration and the BattlefieldGrid fix. Without these a custom map
            // either does not appear or loads into a grid sized for the wrong map.
            ok &= Patch(harmony, typeof(Patches.MapLoaderPatches), critical: true);
            ok &= Patch(harmony, typeof(Patches.TryLoadScenePatch), critical: true);
            ok &= Patch(harmony, typeof(Patches.ApplyMapSettingsPatch), critical: true);

            // Nothing hooks FactionHQ.AddAirbase any more. The plugin used to stand six hangars
            // and a tower on every custom airbase there at mission start; they were never in the
            // mission, so the mission editor could neither see nor change them. A custom airbase
            // is now furnished the way a base-game one is — by the mission, in the editor.

            // Diagnostics only — turns a silent disconnect into a readable message.
            Patch(harmony, typeof(Patches.JoinFailurePatch), critical: false);

            // A custom map's prefab read in the background from the moment the game shows the map
            // is about to be played: a mission on it picked, a lobby made for it or joined, its load
            // begun; and a load inside the mission editor held back, with the editor running, until
            // it is read. Without them the prefab is read whole, on the main thread, when the map is
            // enabled.
            Patch(harmony, typeof(Patches.MapWarmUpPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionPickWarmUpPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionMapTagPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionItemTagsPatch), critical: false);
            Patch(harmony, typeof(Patches.UploadItemModRequiredPatch), critical: false);
            Patch(harmony, typeof(Patches.ModRequiredTogglePatch), critical: false);
            Patch(harmony, typeof(Patches.MissionPickerTagsPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionTagBarPatch), critical: false);
            Patch(harmony, typeof(Patches.TaxiReportPatches), critical: false);
            Patch(harmony, typeof(Patches.EditorMissionPickWarmUpPatch), critical: false);
            Patch(harmony, typeof(Patches.EditorLoadWaitPatch), critical: false);
            Patch(harmony, typeof(Patches.LobbyJoinWarmUpPatch), critical: false);

            // The M map's pan limit, sized for 82 km maps, widened for larger ones. Without it
            // the edges of a large map cannot be brought to the middle of the screen.
            Patch(harmony, typeof(Patches.MapPanPatch), critical: false);
            Patch(harmony, typeof(Patches.MapPanClampPatch), critical: false);

            // Which map's raised lakes are in play, if any, for the game's water tests (patched
            // separately, by ApplyLakeWaterPatches). Without it the lakes are never water.
            Patch(harmony, typeof(Patches.LakeWaterMapPatch), critical: false);

            // The M map's least zoom on a custom map, low enough to show the whole map. Without it
            // the map zooms out only as far as a shipped 82 km map needs. Both skip themselves
            // (Prepare) when the game no longer has the members they use.
            Patch(harmony, typeof(Patches.MapZoomPatch), critical: false);
            Patch(harmony, typeof(Patches.MapZoomMapPatch), critical: false);

            // Room in the game's 4,096-collider shockwave buffer for a nuke over a custom map with
            // more colliders in reach than it holds. Without it a big warhead there can leave the
            // buildings it hit standing.
            // Both skip themselves (Prepare) when the game no longer has the members they use.
            Patch(harmony, typeof(Patches.BlastBufferMapPatch), critical: false);
            Patch(harmony, typeof(Patches.ShockwaveBufferPatch), critical: false);

            // A mission's own flag and capture range for a custom map's airbases, set in the
            // mission editor, over the map's. Without it the map's stand, as the game has it for
            // any airbase built into a map.
            Patch(harmony, typeof(Patches.MissionAirbaseLinkPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionAirbasePanelPatch), critical: false);

            // Measurement only: what each floating-origin shift costs on a custom map, in the log.
            Patch(harmony, typeof(Patches.ShiftTimingPatch), critical: false);
            Patch(harmony, typeof(Patches.ShiftTimingMapPatch), critical: false);

            // A mission's own roads for a custom map's airbases, edited in the mission editor's Roads
            // tool, over the map's. Without them the map's roads stand, shown read-only, as the game has
            // them for any airbase built into a map. Linking the mission's roads rides on the link patch
            // above.
            Patch(harmony, typeof(Patches.MissionAirbaseRoadEditorPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionAirbaseRoadEditPatch), critical: false);
            Patch(harmony, typeof(Patches.MissionAirbaseRoadSavePatch), critical: false);

            // A drawn airfield's floor read as paving by AI aircraft taxiing or lining up, whose first and
            // last legs, and whose take-off turn, the game drives straight whatever its taxi network.
            // Without it the floors are not grounded at all (MapFixups.GroundAirfieldFloors), and every
            // aircraft may roll on the grass.
            Patch(harmony, typeof(Patches.AirfieldTaxiPatch), critical: false);

            // A custom map's road route searches, for ground units and taxiing aircraft, on a heap rather
            // than the game's loop that sorts every junction at every step: the same routes, in a fraction
            // of the time on a road network with junctions in the thousands. Both skip themselves (Prepare)
            // when the game's search is not the one they were checked against.
            Patch(harmony, typeof(Patches.RoadPathfinderMapPatch), critical: false);
            Patch(harmony, typeof(Patches.RoadPathfinderPatch), critical: false);

            // The HUD's landing glideslope at a custom map's airbases first shown 10 nm long, where the game
            // takes the runway only within capture range plus 5 km and so draws it about 3 nm long. Without
            // them the line is the game's. Both skip themselves (Prepare) when the game's overlay is not the
            // one they were checked against.
            Patch(harmony, typeof(Patches.ApproachLineMapPatch), critical: false);
            Patch(harmony, typeof(Patches.ApproachLinePatch), critical: false);

            // The installed custom maps offered as tiles in the mission editor's New Mission panel, in a list that
            // scrolls. Without it the panel offers the game's two maps, and a mission's map is set by hand. Skips
            // itself (Prepare) when the option is off or the game's panel is not the one it was checked against.
            Patch(harmony, typeof(Patches.NewMissionMapTilesPatch), critical: false);

            // AI aircraft and helicopters that see a custom map's mountains in time to clear them
            // (AITerrain). Without them the AI flies as on the base maps, and into the Alps. Each
            // stands alone and skips itself (Prepare) when the game no longer has what it uses.
            Patch(harmony, typeof(Patches.AITerrainMapPatch), critical: false);
            Patch(harmony, typeof(Patches.TerrainWaypointPatch), critical: false);
            Patch(harmony, typeof(Patches.PlaneFloorPatch), critical: false);
            Patch(harmony, typeof(Patches.CombatFlagsPatch), critical: false);
            Patch(harmony, typeof(Patches.LandingEndPatch), critical: false);
            Patch(harmony, typeof(Patches.HelicopterPlanPatch), critical: false);
            Patch(harmony, typeof(Patches.HelicopterBoresightPatch), critical: false);
            Patch(harmony, typeof(Patches.TiltrotorPlanPatch), critical: false);
            Patch(harmony, typeof(Patches.TiltrotorBoresightPatch), critical: false);
            Patch(harmony, typeof(Patches.HelicopterTakeoffPatch), critical: false);

            // A runway and the take-off starts on it share their strip's traffic, as runways that cross do:
            // neither clears a take-off while the other has a landing or a take-off under way. Without it each
            // is cleared on its own queue alone. Skips itself (Prepare) when the game's runway has no
            // crossingRunways list to add to.
            Patch(harmony, typeof(Patches.TakeoffStripPatch), critical: false);

            // One aircraft at a time on a custom map's runway strip, taking off or landing (RunwayLock), on
            // the airbases its map maker set so: a take-off holds the strip from its clearance until it is
            // off the ground (the plugin builds their runways with AllowSimultaneousTakeoff off,
            // AirbaseBuilder), aircraft gone or done with a runway stop holding it, the head of a queue waits
            // while the strip has a landing or a take-off on another piece of it, and an AI near touchdown
            // goes around while an aircraft takes off on its strip. Without them a take-off still holds its
            // strip there, but whatever crashed on it holds it too and landings are not held. Every other
            // airbase is left as the game has it. Each skips itself (Prepare) when the game's queue or
            // approach is not the one it was checked against.
            Patch(harmony, typeof(Patches.RunwayInUsePatch), critical: false);
            Patch(harmony, typeof(Patches.TakeoffClearancePatch), critical: false);
            Patch(harmony, typeof(Patches.LandingGoAroundPatch), critical: false);

            if (!ok)
                LogError("a critical patch could not be applied, so no maps will be registered. " +
                         "This build of Custom Maps does not match this build of the game.");

            return ok;
        }

        static bool Patch(Harmony harmony, Type patchClass, bool critical)
        {
            try
            {
                harmony.CreateClassProcessor(patchClass).Patch();
                LogDebug($"patched {patchClass.Name}");
                return true;
            }
            catch (Exception e)
            {
                if (critical) LogError($"CRITICAL: {patchClass.Name} failed to apply: {e}");
                else LogWarning($"{patchClass.Name} failed to apply, continuing without it: {e.Message}");
                return !critical;
            }
        }

        /// <summary><paramref name="parameters"/> picks one overload of a method that has several.</summary>
        static bool Method(Type type, string name, bool critical, Type[] parameters = null)
        {
            if (AccessTools.Method(type, name, parameters) != null) return true;
            Report(critical, $"method {type.FullName}.{name} not found");
            return !critical;
        }

        static bool Field(Type type, string name, bool critical)
        {
            if (AccessTools.Field(type, name) != null) return true;
            Report(critical, $"field {type.FullName}.{name} not found");
            return !critical;
        }

        static void Report(bool critical, string message)
        {
            if (critical) LogError("CRITICAL: " + message);
            else LogWarning(message + " — the feature depending on it will be skipped");
        }

        internal static void LogInfo(string message) => _log?.LogInfo(message);
        internal static void LogWarning(string message) => _log?.LogWarning(message);
        internal static void LogError(string message) => _log?.LogError(message);

        /// <summary>
        /// Whether <see cref="LogDebug"/> writes anything. Asked first where a debug line costs
        /// something to make: an interpolated message is built in full, every argument read and
        /// formatted, before <see cref="LogDebug"/> is even called, and then thrown away when debug
        /// logging is off.
        /// </summary>
        internal static bool DebugEnabled => DebugLogging != null && DebugLogging.Value;

        internal static void LogDebug(string message)
        {
            if (DebugEnabled) _log?.LogInfo("[CM-DBG] " + message);
        }
    }
}
