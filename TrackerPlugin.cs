using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Alkawa.Gameplay;
using Alkawa.Gameplay.Controller;
using Alkawa.Engine;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using System.Runtime.CompilerServices;
using Alkawa.Gameplay.Player.Components;
namespace PoPTracker
{
    [BepInPlugin("com.thyme.poplostcrown.tracker", "PoP Lost Crown Tracker", "0.5.2")]
    public class Plugin : BasePlugin
    {
        internal static HashSet<string> trackedLocations;
        internal static HashSet<string> trackedItems;
        internal static string GetSourceDirectory([CallerFilePath] string sourceFilePath = "") => Path.GetDirectoryName(sourceFilePath);
        internal static string repoDataDir = GetSourceDirectory();
        internal static string locationDir = Path.Combine(repoDataDir, "locations.csv");
        internal static string itemDir = Path.Combine(repoDataDir, "items.csv");
        internal static string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        internal static bool DebugGranting;
        private static readonly HashSet<EItemAcquisitionMode> ExcludedAcquisitionModes = new HashSet<EItemAcquisitionMode>
        {
            EItemAcquisitionMode.Init,
            EItemAcquisitionMode.Regen,
        };

        // Currency/bonus-tier items excluded from location logging entirely. 
        internal static readonly HashSet<EItemType> ExcludeFromLocationLog = new HashSet<EItemType>
        {
            EItemType.Crystal,
            EItemType.SmallHealthDrop,
            EItemType.Arrow,
            EItemType.MediumHealthDrop,
            EItemType.BigHealthDrop,
            EItemType.HealingPotion,
        };
        internal static readonly HashSet<EPlayerUnlockableAbility> ExcludedAbilities = new HashSet<EPlayerUnlockableAbility>
        {
            EPlayerUnlockableAbility.Vision,
            EPlayerUnlockableAbility.MiniMap,
        };

        // Hashes captured from LootManager.SpawnLootItem, consumed by AddItem_Patch
        // to give dynamically-spawned drops (boss/miniboss loot) a stable identity
        // independent of their variable landing position.
        internal static Dictionary<EItemType, int> PendingSpawnHashes = new Dictionary<EItemType, int>();
        internal static HashSet<EItemType> ItemsSeenViaLootManager = new HashSet<EItemType>();

        public static void initializeTrackedData(HashSet<string> data, string filepath, int expectedFields, Func<string[], string> makeKey)
        {
            string[] lines = File.ReadAllLines(filepath);
            foreach (var line in lines.Skip(1))
            {
                if(string.IsNullOrWhiteSpace(line)) continue;
                var fields = SplitCSVLine(line);
                if (fields.Length < expectedFields)
                {
                    TrackLog.Log($"Skipping line in {filepath}: {line}");
                    continue;
                }
                data.Add(makeKey(fields));
            }
        }

        public static string[] SplitCSVLine(string line)
        {
            List<string> fields = new List<string>();
            bool inQuotes = false;
            string currentField = "";

            foreach (char c in line)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (c == ',' && !inQuotes)
                {
                    fields.Add(currentField);
                    currentField = "";
                }
                else
                {
                    currentField += c;
                }
            }
            fields.Add(currentField); // Add the last field

            return fields.ToArray();
        }
        public static string GetLocationKey(string location, string itemId, string acquisitionMode)
        {
            return location + "|" + itemId + "|" + acquisitionMode;
        }
        public static string GetItemKey(string itemId, string amount)
        {
            return itemId + "|" + amount;
        }

        public override void Load()
        {
            WriteGameDataToCSV.InitializeCSV(locationDir, itemDir);
            trackedLocations = new HashSet<string>();
            trackedItems = new HashSet<string>();
            TrackLog.Init(pluginDir);
            TrackLog.Log("Tracker plugin loaded.");

            initializeTrackedData(trackedLocations, locationDir, 7, fields => GetLocationKey(fields[1], fields[3], fields[4]));
            initializeTrackedData(trackedItems, itemDir, 4, fields => GetItemKey(fields[1], fields[3]));            FuzzyLocationMatcher.SeedFromExistingLocations(ReadColumnFromCSV(locationDir, 1));
            nextLocationId = NextId(locationDir);
            nextItemId = NextId(itemDir);

            var harmony = new Harmony("com.thyme.poplostcrown.tracker");
            harmony.PatchAll();
            TrackLog.Log("Harmony patches applied.");
        }
        private static int nextLocationId;
        private static int nextItemId;
    
        // Highest Id already in column 0 of the file, plus one. An empty file (header only) gives 1.
        private static int NextId(string filepath)
        {
            int max = 0;
            foreach (var value in ReadColumnFromCSV(filepath, 0))
                if (int.TryParse(value, out var id) && id > max) max = id;
            return max + 1;
        }
    
        // Wraps text in quotes so commas inside it can't split the field. Empty text stays empty.
        private static string Quote(string s) => string.IsNullOrEmpty(s) ? "" : "\"" + s + "\"";
    
        public static void RecordItem(string itemId, int amount)
        {
            var key = GetItemKey(itemId, amount.ToString());
            if (trackedItems.Contains(key)) return;
            addToFile($"{nextItemId},{itemId},,{amount}", key, itemDir, trackedItems);
            nextItemId++;
        }
    
        public static void RecordLocation(string location, string itemId, string acquisition,
            string hash = "", string notes = "", int amount = 1)
        {
            var key = GetLocationKey(location, itemId, acquisition);
            if (!trackedLocations.Contains(key))
            {
                // Id, Location, LocationName (empty), itemID, Acquisition, Hash, Notes
                var line = $"{nextLocationId},{Quote(location)},,{itemId},{acquisition},{hash},{Quote(notes)}";
                addToFile(line, key, locationDir, trackedLocations);
                nextLocationId++;
            }
            else
            {
                TrackLog.Log($"Already tracked: {location} -> {itemId} ({acquisition})");
            }
            RecordItem(itemId, amount); 
        }
        public static void addToFile(string data, string key, string filepath, HashSet<string> trackedData)
        {
            if (trackedData.Add(key))
            {
                TrackLog.Log($"Adding new data to {filepath}: {data}");
                WriteGameDataToCSV.WriteToCSV(filepath, data);
            }
        }

        public static void DumpProperties(object obj, string label)
        {
            if (obj == null) return;
            var type = obj.GetType();
            while (type != null && type != typeof(object))
            {
                foreach (var prop in type.GetProperties(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (prop.GetIndexParameters().Length > 0) continue;
                    try
                    {
                        var value = prop.GetValue(obj);
                        TrackLog.Log($"  [{label}:{type.Name}] {prop.Name} = {value?.ToString() ?? "null"}");
                    }
                    catch (Exception e)
                    {
                        TrackLog.Log($"  [{label}:{type.Name}] {prop.Name} = <error: {e.Message}>");
                    }
                }
                type = type.BaseType;
            }
        }
        public static List<string> ReadColumnFromCSV(string filepath, int columnIndex)
        {
            var lines = File.ReadAllLines(filepath);
            var columnValues = new List<string>();
            foreach (var line in lines.Skip(1)) // Skip header
            {
                if(string.IsNullOrWhiteSpace(line)) continue;
                var fields = SplitCSVLine(line);
                if (fields.Length > columnIndex)
                {
                    columnValues.Add(fields[columnIndex]);
                }
            }
            return columnValues;
        }

        // Tracks which physical location(s) recently fired a trigger, so the
        // subsequent AddItem/AddUniqueItem/UnlockAbility call knows what to
        // attribute itself to. Queue-based so overlapping triggers preserve order;
        // AddItem-family patches PEEK (not dequeue) so one trigger producing
        // multiple grants (e.g. a token + several crystals) all attribute correctly.
        // The front entry is only retired when the NEXT trigger arrives.
        public static class LocationTracker
        {
            private static readonly Queue<string> pendingLocations = new Queue<string>();

            public static string BuildKey(GameObject owner)
            {
                if (owner == null) return null;
                var pos = owner.transform.position;
                return FuzzyLocationMatcher.ResolveKey(owner.name, pos);
            }

            public static void EnqueueLocation(string key)
            {
                if (pendingLocations.Count > 0)
                {
                    TrackLog.Log($"Retiring stale pending location: {pendingLocations.Peek()}");
                    pendingLocations.Dequeue();
                }
                pendingLocations.Enqueue(key);
            }

            public static string PeekLocation()
            {
                return pendingLocations.Count > 0 ? pendingLocations.Peek() : null;
            }
        }

        // Handles items whose collection position varies unpredictably (e.g.
        // PFB_GPE_Token-style "touch it, then reach safe ground" pickups, where
        // the safe spot depends on the player's movement options and skill).
        //
        // Rather than a fixed rounding grid (which still has hard boundary
        // failures), this keeps a running list of actually-observed positions per
        // name pattern. A new trigger reuses an existing key if it falls within a
        // wide tolerance of any prior observation for that same name; otherwise it
        // registers as a new distinct location.
        //
        // KNOWN TRADEOFF: a wide tolerance can incorrectly merge two genuinely
        // different nearby instances of the same name pattern into one key. This is
        // a limitation of this method, and ideally I will have figured out something better.
        public static class FuzzyLocationMatcher
        {
            // Name patterns known to have unpredictable/skill-dependent final
            // collection positions. Add to this list as new cases are found.
            private static readonly string[] JitteredPatterns = { "PFB_GPE_Token" };

            // Severely reduced tolerance to avoid false merges. Original 8f was too large. 3f was also too large.
            private const float ToleranceUnits = 1f;

            // name -> list of (position, canonical key) already seen this session
            // (plus seeded from existing CSV rows on load).
            private static readonly Dictionary<string, List<(Vector3 pos, string key)>> knownPositions
                = new Dictionary<string, List<(Vector3, string)>>();

            public static string ResolveKey(string name, Vector3 pos)
            {
                bool isJittered = JitteredPatterns.Any(p => name.Contains(p));
                if (!isJittered)
                {
                    return $"{name}@({pos.x:F2}, {pos.y:F2}, {pos.z:F2})";
                }

                if (!knownPositions.TryGetValue(name, out var list))
                {
                    list = new List<(Vector3, string)>();
                    knownPositions[name] = list;
                }

                foreach (var (knownPos, knownKey) in list)
                {
                    float d = Vector3.Distance(knownPos, pos);
                    if (d <= ToleranceUnits)
                    {
                        TrackLog.Log($"FuzzyLocationMatcher: {name} at ({pos.x:F2}, {pos.y:F2}) merged into {knownKey} (dist {d:F1})");
                        return knownKey;
                    }
                }

                // No existing match within tolerance, make a new key.
                var newKey = $"{name}@(~{pos.x:F2}, {pos.y:F2}, {pos.z:F2})";
                list.Add((pos, newKey));
                TrackLog.Log($"FuzzyLocationMatcher: new jittered location registered: {newKey}");
                return newKey;
            }

            // Parses existing locations.csv rows matching jittered name patterns,
            // so positions already recorded in prior sessions are respected rather
            // than treated as new on next load.
            public static void SeedFromExistingLocations(List<string> existingLocations){
                foreach (var locationPart in existingLocations)
                {
                    var atIndex = locationPart.IndexOf('@');
                    if (atIndex < 0) continue;

                    var name = locationPart.Substring(0, atIndex);
                    if (!JitteredPatterns.Any(p => name.Contains(p))) continue;

                    var coordsPart = locationPart.Substring(atIndex + 1).Trim('(', ')', '~');
                    var parts = coordsPart.Split(',');
                    if (parts.Length != 3) continue;
                    if (!float.TryParse(parts[0], out var x)) continue;
                    if (!float.TryParse(parts[1], out var y)) continue;
                    if (!float.TryParse(parts[2], out var z)) continue;

                    if (!knownPositions.TryGetValue(name, out var list))
                    {
                        list = new List<(Vector3, string)>();
                        knownPositions[name] = list;
                    }
                    list.Add((new Vector3(x, y, z), locationPart));
                }
            }
        }

        // Below captures a wide range of triggers for items.
        [HarmonyPatch(typeof(InteractiveElementLogic_CutsceneBase), "TriggerLogic_Internal")]
        public class CutsceneTriggerLogic_Patch
        {
            static void Postfix(InteractiveElementLogic_CutsceneBase __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"CUTSCENE TRIGGERED: location='{key}'");
            }
        }
        [HarmonyPatch(typeof(InteractiveElementLogic_TimelineLauncher), "TriggerLogic_Internal")]
        public class TimelineLauncherTrigger_Patch
        {
            static void Postfix(InteractiveElementLogic_TimelineLauncher __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"TIMELINE LAUNCHER TRIGGERED: location='{key}'");
            }
        }

        [HarmonyPatch(typeof(InteractiveElementLogic_CollectibleItem), "TriggerLogic_Internal")]
        public class TriggerLogic_Patch
        {
            static void Postfix(InteractiveElementLogic_CollectibleItem __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"COLLECTIBLE TRIGGERED: location='{key}'");
            }
        }

        [HarmonyPatch(typeof(InteractiveElementLogic_SimorghFeather), "TriggerLogic_Internal")]
        public class SimorghFeatherTriggerLogic_Patch
        {
            static void Postfix(InteractiveElementLogic_SimorghFeather __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"SIMORGH FEATHER TRIGGERED: location='{key}'");
            }
        }
        //[HarmonyPatch(typeof(InteractiveElementLogic_PrepareVideo), "TriggerLogic_Internal")]
        public class PrepareVideoTrigger_Patch
        {
            static void Postfix(InteractiveElementLogic_PrepareVideo __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"PREPARE VIDEO TRIGGERED: location='{key}'");
            }
        }

        [HarmonyPatch(typeof(InteractiveElementLogic_StoneOfKnowledge), "TriggerLogic_Internal")]
        public class StoneOfKnowledgeTriggerLogic_Patch
        {
            static void Postfix(InteractiveElementLogic_StoneOfKnowledge __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"STONE OF KNOWLEDGE TRIGGERED: location='{key}'");
            }
        }

        [HarmonyPatch(typeof(InteractiveElementLogic_Chest), "TriggerLogic_Internal")]
        public class ChestTriggerLogic_Patch
        {
            static void Postfix(InteractiveElementLogic_Chest __instance, ETriggerLogicType _triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                LocationTracker.EnqueueLocation(key);
                TrackLog.Log($"CHEST TRIGGERED: location='{key}'");
            }
        }
        // Shop items are handled differently, never calling addItem. Not a problem for tracking,
        // but will need new solution for randomizer.
        [HarmonyPatch(typeof(InteractiveElementLogic_ShopKeeper), "OpenShopMenu")]
        public class ShopCatalog_Tracking_Patch
        {
            static void Postfix(InteractiveElementLogic_ShopKeeper __instance)
            {
                var shopKey = LocationTracker.BuildKey(__instance.m_Owner);
                if (shopKey == null) return;

                LogCatalog(shopKey, __instance.m_availableItems, "Shop");
                LogCatalog(shopKey, __instance.m_availableUpgrades, "ShopUpgrade");
            }

            static void LogCatalog(string shopKey, Il2CppSystem.Collections.Generic.List<ShopItemTrade> list, string acquisitionLabel)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var itemType = list[i]?.m_item?.m_itemId;
                    if (itemType == null) continue;

                    //var locationData = $"{shopKey},{itemType},{acquisitionLabel},,";
                    //var itemData = $"{itemType}";
                    RecordLocation(shopKey, itemType.Value.ToString(), acquisitionLabel);
                }
            }
        }

        [HarmonyPatch(typeof(LootManager), "SpawnLootItem")]
        public class SpawnLootItem_Tracking_Patch
        {
            static void Postfix(EItemType _itemType, int _spawnerHash)
            {
                Plugin.ItemsSeenViaLootManager.Add(_itemType);
                if (_spawnerHash != 0)
                {
                    Plugin.PendingSpawnHashes[_itemType] = _spawnerHash;
                }
            }
        }

        [HarmonyPatch(typeof(PlayerInventorySubComponent), "AddItem",
            new System.Type[] { typeof(EItemType), typeof(int), typeof(EItemAcquisitionMode) })]
        public class AddItem_Patch
        {
            static void Postfix(EItemType _itemType, int _amount, EItemAcquisitionMode _acquisitionMode)
            {
                if (Plugin.DebugGranting) return;
                if (ExcludedAcquisitionModes.Contains(_acquisitionMode))
                {
                    TrackLog.Log($"Skipping {_acquisitionMode} grant: {_itemType}");
                    return;
                }

                if (Plugin.ExcludeFromLocationLog.Contains(_itemType))
                {
                    return;
                }

                var hash = "";
                var locationKey = LocationTracker.PeekLocation();

                // If this item was seen spawning via LootManager with a real hash, upgrade
                // the location key from name@position (which varies per-kill) to
                // name#hash (which is stable across kills of the same source).
                if (Plugin.PendingSpawnHashes.TryGetValue(_itemType, out var h))
                {
                    hash = h.ToString();
                    Plugin.PendingSpawnHashes.Remove(_itemType);

                    if (locationKey != null)
                    {
                        locationKey = $"{ExtractName(locationKey)}#{hash}";
                    }
                }

                var notes = "";
                if (hash == "" && Plugin.ItemsSeenViaLootManager.Contains(_itemType))
                {
                    notes = "LootManager spawn with no hash captured (revisit/reload case)";
                }

                if (locationKey != null)
                {
                    RecordLocation(locationKey, _itemType.ToString(), _acquisitionMode.ToString(), hash, notes, _amount);
                }
                else
                {
                    TrackLog.Log($"{_acquisitionMode} AddItem with no pending location. Item: {_itemType}, Amount: {_amount}");
                }
            }

            // Extracts just the "name" portion from a "name@(x, y, z)" key, so it can be
            // rebuilt as "name#hash" instead when a stable hash is available.
            static string ExtractName(string key)
            {
                var atIndex = key.IndexOf('@');
                return atIndex >= 0 ? key.Substring(0, atIndex) : key;
            }
        }
        //[HarmonyPatch(typeof(ActionLogic_UnlockFastTravel), "ApplyUnlock")]
        public class ApplyUnlockFastTravel_Patch
        {
            static void Postfix(ActionLogic_UnlockFastTravel __instance, bool _unlockValue)
            {
                TrackLog.Log($"ApplyUnlock fired: unlock={_unlockValue}");
                Plugin.DumpProperties(__instance, "ActionLogic_UnlockFastTravel");
            }
        }
        //[HarmonyPatch]
        public class FastTravelUnlock_Tracking_Patch
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(FastTravelManager), "UnlockFastTravel",
                    new System.Type[] { typeof(FastTravelInstance) });
                yield return AccessTools.Method(typeof(FastTravelManager), "UnlockFastTravel",
                    new System.Type[] { typeof(PortalData) });
            }

            static void Postfix(MethodBase __originalMethod, object[] __args)
            {
                var argsStr = __args != null && __args.Length > 0
                    ? string.Join(", ", __args.Select(a => a?.ToString() ?? "null"))
                    : "(no args)";

                TrackLog.Log($"FAST TRAVEL UNLOCKED via {__originalMethod.Name}({argsStr})");
                TrackLog.Log($"UnlockFastTravel call stack:\n{new System.Diagnostics.StackTrace(true)}");
                if (__args != null && __args.Length > 0)
                {
                    Plugin.DumpProperties(__args[0], "UnlockFastTravel_arg");
                }
            }
        }
        //[HarmonyPatch(typeof(InteractiveElementLogic_FastTravel), "TriggerLogic_Internal")]
        public class FastTravelElementTrigger_Patch
        {
            static void Postfix(InteractiveElementLogic_FastTravel __instance, ETriggerLogicType triggerType)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                TrackLog.Log($"FAST TRAVEL ELEMENT TRIGGERED ({triggerType}): {key}");
            }
        }

        //[HarmonyPatch(typeof(InteractiveElementLogic_FastTravel), "OnInteractiveElementActivationChanged")]
        public class FastTravelElementActivation_Patch
        {
            static void Prefix() => TrackLog.Log($"FT state BEFORE activation: {FastTravelStateDiff_Patch.Snapshot()}");
            static void Postfix(InteractiveElementLogic_FastTravel __instance, ActivationEventParameter _activationParams)
            {
                var key = LocationTracker.BuildKey(__instance.m_Owner);
                TrackLog.Log($"FAST TRAVEL ELEMENT ACTIVATION CHANGED: {key}");
                Plugin.DumpProperties(_activationParams, "ActivationEventParameter");
                TrackLog.Log($"FT state AFTER activation: {FastTravelStateDiff_Patch.Snapshot()}");
            }
        }
        //[HarmonyPatch(typeof(InteractiveElementLogic_FastTravel), "TriggerLogic_Internal")]
        public class FastTravelStateDiff_Patch
        {
            internal static string Snapshot()
            {
                try
                {
                    var mgr = UnityEngine.Object.FindObjectOfType<FastTravelManager>();
                    if (mgr == null) return "manager not found";
                    return $"unlocked={mgr.m_unlockedFastTravelInstances?.Count} all={mgr.m_allFastTravelInstances?.Count}";
                }
                catch (Exception e) { return $"snapshot failed: {e.Message}"; }
            }
            static void Prefix() => TrackLog.Log($"FT state BEFORE trigger: {Snapshot()}");
            static void Postfix() => TrackLog.Log($"FT state AFTER trigger: {Snapshot()}");
        }
        //[HarmonyPatch(typeof(PlayerComponent), nameof(PlayerComponent.OnAnimatorMoveProxy))]
        public class FastTravelWatch_Patch
        {
            static float next;
            static int last = -1;

            static void Postfix(PlayerComponent __instance)
            {
                if (__instance.IsPlayerDoppleganger) return;
                if (Time.unscaledTime < next) return;
                next = Time.unscaledTime + 0.1f;
                try
                {
                    var n = FastTravelManager.Instance?.m_unlockedFastTravelInstances?.Count ?? -1;
                    if (n != last)
                    {
                        TrackLog.Log($"FT unlocked count changed: {last} -> {n}");
                        last = n;
                    }
                }
                catch { }
            }
        }
        // Unsure of what items this actually handles, but included for thoroughness.
        [HarmonyPatch]
        public class AddUniqueItem_Patch
        {
            static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(PlayerInventorySubComponent), "AddUniqueItem",
                    new System.Type[] { typeof(EItemType), typeof(EItemAcquisitionMode) });
            }

            static void Postfix(EItemType _itemType, EItemAcquisitionMode _acquisitionMode)
            {
                if (Plugin.DebugGranting) return;
                if (ExcludedAcquisitionModes.Contains(_acquisitionMode))
                {
                    TrackLog.Log($"Skipping {_acquisitionMode} grant: {_itemType}");
                    return;
                }

                var locationKey = LocationTracker.PeekLocation();
                if (locationKey != null)
                {
                    //var locationData = $"{locationKey},{_itemType},{_acquisitionMode},,";
                    //var itemData = $"{_itemType}";
                    RecordLocation(locationKey, _itemType.ToString(), _acquisitionMode.ToString());
                }
                else
                {
                    TrackLog.Log($"{_acquisitionMode}-mode AddUniqueItem with no pending location. Item: {_itemType}");
                }
            }
        }
        
        [HarmonyPatch(typeof(PlayerAbilitiesSubComponent), "UnlockAbility")]
        public class UnlockAbility_Tracking_Patch
        {
            static void Postfix(EPlayerUnlockableAbility _ability, bool _unlock)
            {
                if (!_unlock)
                {
                    TrackLog.Log($"Skipping ability lock event: {_ability}, unlock={_unlock}");
                    return;
                }

                if (ExcludedAbilities.Contains(_ability))
                {
                    TrackLog.Log($"Skipping repeatedly-toggled ability: {_ability}");
                    return;
                }

                var locationKey = LocationTracker.PeekLocation();
                if (locationKey != null)
                {
                    RecordLocation(locationKey, _ability.ToString(), "Ability");
                }
                else
                {
                    TrackLog.Log($"UnlockAbility with no pending location. Ability: {_ability}");
                }
            }
        }
        [HarmonyPatch(typeof(PlayerComponent), nameof(PlayerComponent.OnAnimatorMoveProxy))]
        public class DebugGrant_Patch
        {
            static float nextCheck;
            static readonly string path = Path.Combine(Plugin.pluginDir, "grant.txt");

            static void Postfix(PlayerComponent __instance)
            {
                if (__instance.IsPlayerDoppleganger) return;
                if (Time.unscaledTime < nextCheck) return;
                nextCheck = Time.unscaledTime + 1f;
                try
                {
                    if (!File.Exists(path)) return;
                    var text = File.ReadAllText(path).Trim();
                    if (text.Length == 0) return;
                    if (text == "pos")
                    {
                        File.WriteAllText(path, "");
                        var p = __instance.gameObject.transform.position;
                        TrackLog.Log($"PLAYER POS: ({p.x:F2}, {p.y:F2}, {p.z:F2})");
                        return;
                    }
                    if (text == "qdump" || text.StartsWith("qs ") || text.StartsWith("qf ") || text.StartsWith("findgo ") || text.StartsWith("setgo ")){                        QuestWatch_Patch.Debug(text);
                        File.WriteAllText(path, "");

                        return;
                    }
                    if (text == "ftunlock")
                    {
                        File.WriteAllText(path, "");
                        var mgr = FastTravelManager.Instance;
                        var all = mgr.m_allFastTravelInstances;
                        for (int i = 0; i < all.Count; i++)
                        {
                            var inst = all[i];
                            if (mgr.IsFastTravelUnlocked(inst)) continue;
                            TrackLog.Log($"Debug unlocking fast travel #{i}");
                            mgr.UnlockFastTravel(inst);
                            TrackLog.Log($"FT state: {FastTravelStateDiff_Patch.Snapshot()}");
                            break;
                        }
                        return;
                    }
                    if (text.StartsWith("ft"))
                    {
                        File.WriteAllText(path, "");
                        var mgr = FastTravelManager.Instance;
                        var all = mgr.m_allFastTravelInstances;
                        var textParts = text.Split(' ');
                        if (textParts[0] == "ftdump")
                        {
                            for (int i = 0; i < all.Count; i++)
                            {
                                var inst = all[i];
                                TrackLog.Log($"FT #{i}: {inst.PortalData.name} pos={inst.FastTravelPosition} unlocked={mgr.IsFastTravelUnlocked(inst)}");
                            }
                        }
                        else if (textParts[0] == "ftlock" && textParts.Length > 1 && int.TryParse(textParts[1], out var idx))
                        {
                            mgr.LockFastTravel(all[idx]);
                            TrackLog.Log($"Debug locked FT #{idx}");
                        }
                        return;
                    }
                    
                    File.WriteAllText(path, "");   // clear first, so a failure can't repeat the grant every second

                    // "ItemName" or "ItemName amount"
                    var parts = text.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    int amount = 1;
                    if (parts.Length > 1 && (!int.TryParse(parts[1], out amount) || amount < 1))
                    {
                        TrackLog.Log($"Debug grant: bad amount '{parts[1]}'");
                        return;
                    }
                    if (!Enum.TryParse<EItemType>(parts[0], out var item))
                    {
                        TrackLog.Log($"Debug grant: unknown item '{parts[0]}'");
                        return;
                    }
                    Plugin.DebugGranting = true;
                    try
                    {
                        TrackLog.Log($"Debug grant: {item} x{amount}");
                        __instance.PlayerInventory.AddItem(item, amount, EItemAcquisitionMode.Loot);
                    }
                    finally { Plugin.DebugGranting = false; }
                }
                catch (Exception e) { TrackLog.Log($"Debug grant failed: {e.Message}"); }
            }
        }

        [HarmonyPatch(typeof(PlayerComponent), "OnAnimatorMoveProxy")]
        public static class QuestWatch_Patch
        {
            static float _next;
            static readonly Dictionary<string, string> _last = new Dictionary<string, string>();
            static readonly string[] Watch = {
                "959814af55fa48b4b962f7cff039f076",   // Father and Son
                "e783336e559b96a4d9f41085380ae567",   // Darius door hotfix
                "5f56c3a2193d9754ead59a4abefdb824",   // Darius door opening mgmt
                "93980f6721474124e99ede45f49a9e1c" }; // Crossroads of Time
    
            static void Postfix()
            {
                if (UnityEngine.Time.unscaledTime < _next) return;
                _next = UnityEngine.Time.unscaledTime + 1f;
                try
                {
                    var mgr = QuestManager.Instance;
                    if (mgr == null) return;
                    foreach (var guid in Watch)
                    {
                        var q = mgr.GetQuestFromQuestGraphGUID(guid);
                        if (q != null) Scan(guid, q);
                    }
                }
                catch (System.Exception e) { TrackLog.Log("QuestWatch error: " + e.Message); }
            }
    
            static void Scan(string guid, QuestBase q)
            {
                var visited = new HashSet<int>();
                var stack = new Stack<QuestElement_Base>();
                stack.Push(q);
                var content = q.GetQuestContent();
                if (content != null) stack.Push(content);
    
                int guard = 0;
                while (stack.Count > 0 && guard++ < 200)
                {
                    var e = stack.Pop();
                    if (e == null || !visited.Add(e.m_saveID)) continue;
                    string key = guid.Substring(0, 8) + "#" + e.m_saveID;
                    string st = e.State.ToString();
                    string name = (e.Name ?? "").Trim();
                    if (!_last.TryGetValue(key, out var old))
                    {
                        _last[key] = st;
                        TrackLog.Log($"QW {key} '{name}' (seen) {st}");
                    }
                    else if (old != st)
                    {
                        _last[key] = st;
                        TrackLog.Log($"QW {key} '{name}' {old} -> {st}");
                    }
                    Push(stack, e.GetOnFinishedQuestElementList());
                    Push(stack, e.GetOnChangedQuestElementList());
                    Push(stack, e.GetSubElementWithConditionActivated());
                }
            }
    
            static void Push(Stack<QuestElement_Base> s, Il2CppSystem.Collections.Generic.List<QuestElement_Base> l)
            {
                if (l == null) return;
                for (int i = 0; i < l.Count; i++) s.Push(l[i]);
            }
            const string FatherAndSon = "959814af55fa48b4b962f7cff039f076";
            static string TypeName(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase o)
            {
                var cls = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(o.Pointer);
                return System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(cls));
            }
            
            static string Ids(Il2CppSystem.Collections.Generic.List<QuestElement_Base> l)
            {
                if (l == null) return "";
                var s = new List<string>();
                for (int i = 0; i < l.Count; i++) s.Add(l[i].m_saveID.ToString());
                return string.Join(",", s);
            }
            static string Actions(QuestElement_Base e)
            {
                var sb = new System.Text.StringBuilder();
                var states = e.GetInternalStates();
                if (states == null) return "";
                for (int i = 0; i < states.Length; i++)
                {
                    var st = states[i];
                    if (st == null) continue;
                    AppendActions(sb, "enter" + i, st.GetOnEnterActions());
                    AppendActions(sb, "exit" + i, st.GetOnExitActions());
                }
                return sb.ToString();
            }

            static void AppendActions(System.Text.StringBuilder sb, string tag, Il2CppSystem.Collections.Generic.List<QuestElementAction_Base> l)
            {
                if (l == null) return;
                for (int i = 0; i < l.Count; i++)
                {
                    var a = l[i];
                    if (a == null) continue;
                    sb.Append(tag).Append(':').Append(TypeName(a));
                    var qa = a.TryCast<QuestElementAction>();
                    var logic = qa?.GetLogic();
                    if (logic != null)
                    {
                        sb.Append('/').Append(TypeName(logic));
                        var g = logic.TryCast<QuestElementActionWithGuid>();
                        if (g != null) sb.Append(" guid=").Append(g.GetGuid().ToString());
                        var ag = logic.TryCast<QuestElementActionWithAlkawaGuid>();
                        if (ag != null) sb.Append(" aguid=").Append(ag.GetGuid().ToString());
                        if (g != null)
                        {
                            var go = g.GetGameObjectWithGuid();
                            sb.Append(" obj=").Append(go == null ? "NULL" : go.name + "@" + go.scene.name);
                        }
                        var sa = logic.TryCast<ActionLogic_SetActivationState>();
                        if (sa != null) sb.Append(" newState=").Append(sa.m_newActivationState.ToString());
                    }
                    sb.Append(" | ");
                }
            }
            static Dictionary<int, QuestElement_Base> Collect(QuestBase q)
            {
                var map = new Dictionary<int, QuestElement_Base>();
                var stack = new Stack<QuestElement_Base>();
                stack.Push(q);
                var content = q.GetQuestContent();
                if (content != null) stack.Push(content);
                Push(stack, q.m_questElementToUpdateList);
                Push(stack, q.GetElementsToUpdate());
                int guard = 0;
                while (stack.Count > 0 && guard++ < 500)
                {
                    var e = stack.Pop();
                    if (e == null || map.ContainsKey(e.m_saveID)) continue;
                    map[e.m_saveID] = e;
                    Push(stack, e.GetOnFinishedQuestElementList());
                    Push(stack, e.GetOnChangedQuestElementList());
                    Push(stack, e.GetSubElementWithConditionActivated());

                }
                return map;
            }

            // "qdump"  or  "qs <saveId> <Started|Ended|Unavailable>"
            public static void Debug(string text)
            {
                var q = QuestManager.Instance?.GetQuestFromQuestGraphGUID(FatherAndSon);
                if (q == null) { TrackLog.Log("QDEBUG: Father and Son quest not found"); return; }
                var map = Collect(q);
                var parts = text.Split(' ');
                if (parts[0] == "findgo" && parts.Length > 1)
                {
                    foreach (var go in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.GameObject>())
                    {
                        if (go == null || go.name == null || !go.scene.IsValid()) continue;
                        if (go.name.IndexOf(parts[1], System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var path = new System.Text.StringBuilder();
                        for (var t = go.transform.parent; t != null; t = t.parent)
                            path.Append(t.name).Append(t.gameObject.activeSelf ? "(on)" : "(OFF)").Append(" < ");
                        var comps = new System.Collections.Generic.List<string>();
                        foreach (var c in go.GetComponents<UnityEngine.Component>())
                            if (c != null) comps.Add(TypeName(c));
                        TrackLog.Log($"GO '{go.name}' scene={go.scene.name} self={go.activeSelf} hier={go.activeInHierarchy} pos={go.transform.position} parents=[{path}] comps=[{string.Join(",", comps)}]");                    }
                    return;
                }
                if (parts[0] == "setgo" && parts.Length > 2)
                {
                    bool on = parts[2] == "1";
                    foreach (var go in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.GameObject>())
                    {
                        if (go == null || go.name == null || !go.scene.IsValid()) continue;
                        if (go.name.IndexOf(parts[1], System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                        go.SetActive(on);
                        TrackLog.Log($"SETGO '{go.name}' scene={go.scene.name} -> {on}");
                    }
                    return;
                }
                if (parts[0] == "qdump")
                {
                    foreach (var kv in map)
                    {
                        var e = kv.Value;
                        TrackLog.Log($"QDUMP #{kv.Key} [{TypeName(e)}] '{(e.Name ?? "").Trim()}' {e.State} wait={e.WaitForCondition()} fin=[{Ids(e.GetOnFinishedQuestElementList())}] chg=[{Ids(e.GetOnChangedQuestElementList())}] sub=[{Ids(e.GetSubElementWithConditionActivated())}]");
                        if (kv.Key == 18 || kv.Key == 23 || kv.Key == 25 || kv.Key == 26)
                        {
                            try { TrackLog.Log($"ACT #{kv.Key} {Actions(e)}"); }
                            catch (System.Exception ex) { TrackLog.Log($"ACT #{kv.Key} failed: {ex.Message}"); }
                        }                    
                    }
                    return;
                }
                if (parts[0] == "qf")
                {
                    int fid = int.Parse(parts[1]);
                    if (!map.TryGetValue(fid, out var fe)) { TrackLog.Log($"QDEBUG: #{fid} not reachable"); return; }
                    TrackLog.Log($"QDEBUG: force-ending #{fid} '{(fe.Name ?? "").Trim()}' (was {fe.State})");
                    fe.ForceEndOfCurrentState();
                    return;
                }
                int id = int.Parse(parts[1]);
                var state = (EQuestElementState)System.Enum.Parse(typeof(EQuestElementState), parts[2]);
                if (!map.TryGetValue(id, out var el)) { TrackLog.Log($"QDEBUG: #{id} not reachable (have {map.Count} elements)"); return; }
                TrackLog.Log($"QDEBUG: #{id} '{(el.Name ?? "").Trim()}' {el.State} -> asking {state}");
                el.AskToChangeState(state);
                TrackLog.Log($"QDEBUG: #{id} now {el.State}");
            }
        }

        // --- Disabled investigation-only patches (attribute commented out) ---
        // Kept for future re-use, not currently active.

        //[HarmonyPatch(typeof(PlayerInventorySubComponent), "OnAbilityUnlocked",
        //    new System.Type[] { typeof(EPlayerAction), typeof(bool) })]
        public class OnAbilityUnlocked_Patch
        {
            static void Postfix(EPlayerAction _ability, bool _unlock)
            {
                TrackLog.Log($"(disabled) OnAbilityUnlocked: {_ability}, unlock={_unlock}");
            }
        }

        //[HarmonyPatch(typeof(PlayerInventorySubComponent), "OnAbilityUnlocked",
        //    new System.Type[] { typeof(EPlayerAction), typeof(bool) })]
        public class OnAbilityUnlocked_StackTrace_Patch
        {
            static void Postfix(PlayerInventorySubComponent __instance, EPlayerAction _ability, bool _unlock)
            {
                var stackTrace = new System.Diagnostics.StackTrace(true);
                TrackLog.Log($"OnAbilityUnlocked call stack:\n{stackTrace}");
                DumpProperties(__instance, "PlayerInventorySubComponent");
                DumpProperties(__instance.m_playerAbilitiesStateInfo, "PlayerAbilitiesStateInfo");
            }
        }

        //[HarmonyPatch(typeof(LootManager), "OnPlayerEnterLevel")]
        public class LevelScan_Patch
        {
            static void Postfix(LevelInstance _level)
            {
                TrackLog.Log("(disabled) scene scan skipped");
            }
        }
    }
}