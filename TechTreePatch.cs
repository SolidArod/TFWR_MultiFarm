using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace TFWR_MultiFarm
{
    [HarmonyPatch]
    public static class TechTreePatch
    {
        public const string SecondFarmUnlockName = "second_farm";
        public const string SpawnFarmFunctionName = "spawn_farm";
        public const string SecondFarmDocPath = "docs/unlocks/second_farm.md";
        public const int MaxSecondFarmTier = 5;
        private const double CostMultiplierVsMultidrone = 100.0;

        private static bool IsLeaderboardUnlock(string unlockName)
        {
            if (string.IsNullOrEmpty(unlockName))
                return false;

            return string.Equals(unlockName, "leaderboard", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(unlockName, "underground_leaderboard", StringComparison.OrdinalIgnoreCase);
        }

        [HarmonyPatch(typeof(global::ResourceManager), nameof(global::ResourceManager.LoadAll))]
        [HarmonyPostfix]
        public static void ResourceManagerLoadAllPostfix()
        {
            InjectSecondFarm();
        }

        [HarmonyPatch(typeof(ResearchMenu), "Setup")]
        [HarmonyPrefix]
        public static void ResearchMenuSetupPrefix()
        {
            InjectSecondFarm();
        }

        private static ItemBlock ScaleItemBlock(ItemBlock source, double multiplier)
        {
            ItemBlock scaled = ItemBlock.CreateEmpty();
            if (source != null && source.items != null)
            {
                int idx = 0;
                foreach (double amount in source.items)
                {
                    if (amount > 0.0)
                    {
                        scaled.AddItem(idx, Math.Round(amount * multiplier));
                    }
                    idx++;
                }
            }
            return scaled;
        }

        public static void InjectSecondFarm()
        {
            var unlocksDict = Traverse.Create(typeof(global::ResourceManager))
                .Field("unlocks")
                .GetValue<Dictionary<string, UnlockSO>>();

            if (unlocksDict == null)
                return;

            // Disable the leaderboard unlock nodes in the research tree
            foreach (UnlockSO u in unlocksDict.Values)
            {
                if (u != null && IsLeaderboardUnlock(u.unlockName))
                {
                    u.enabled = false;
                }
            }

            if (unlocksDict.ContainsKey(SecondFarmUnlockName))
                return;

            UnlockSO parentNode = unlocksDict.Values.FirstOrDefault(u =>
                u.unlockName.IndexOf("megafarm", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? unlocksDict.Values.FirstOrDefault(u =>
                u.unlockName.IndexOf("drone", StringComparison.OrdinalIgnoreCase) >= 0);

            if (parentNode == null)
            {
                Plugin.Log.LogWarning("Could not find Megafarm or Drone UnlockSO!");
                return;
            }

            var tierCosts = new List<ItemBlock>(MaxSecondFarmTier);
            if (parentNode.multiUnlockCost != null && parentNode.multiUnlockCost.Count > 0)
            {
                double factor = parentNode.multiUnlockFactor > 1f ? parentNode.multiUnlockFactor : 2.0;
                int definedCount = parentNode.multiUnlockCost.Count;
                for (int i = 0; i < MaxSecondFarmTier; i++)
                {
                    int sourceIndex = Math.Min(i, definedCount - 1);
                    double extraStepMultiplier = i >= definedCount
                        ? Math.Pow(factor, i - (definedCount - 1))
                        : 1.0;
                    tierCosts.Add(ScaleItemBlock(
                        parentNode.multiUnlockCost[sourceIndex],
                        CostMultiplierVsMultidrone * extraStepMultiplier
                    ));
                }
            }
            else
            {
                ItemBlock baseCost;
                if (parentNode.unlockCost != null && parentNode.unlockCost.items.Any(x => x > 0.0))
                {
                    baseCost = new ItemBlock(parentNode.unlockCost);
                }
                else
                {
                    baseCost = ItemBlock.CreateEmpty();
                    baseCost.AddItem(0, 500.0);
                }

                double[] tierMultipliers = { 1.0, 2.0, 4.0, 8.0, 16.0 };
                for (int i = 0; i < MaxSecondFarmTier; i++)
                {
                    tierCosts.Add(ScaleItemBlock(baseCost, CostMultiplierVsMultidrone * tierMultipliers[i]));
                }
            }

            UnlockSO secondFarm = ScriptableObject.CreateInstance<UnlockSO>();
            secondFarm.name = SecondFarmUnlockName;
            secondFarm.unlockName = SecondFarmUnlockName;
            secondFarm.parentUnlock = parentNode.unlockName;
            secondFarm.order = parentNode.order + 1;
            secondFarm.maxUnlockLevel = MaxSecondFarmTier;
            secondFarm.enabled = true;
            secondFarm.dlc = parentNode.dlc;
            secondFarm.mesh = null;
            secondFarm.displayCode = "x8 farms";
            secondFarm.iconRotation = parentNode.iconRotation;
            secondFarm.unlockCost = new ItemBlock(tierCosts[0]);
            secondFarm.multiUnlockCost = tierCosts;
            secondFarm.multiUnlockFactor = 2f;
            secondFarm.description = "Unlocks parallel secondary farm plots (minimum size 4x4) sharing your total grid and Megafarm drone budget via spawn_farm(fn, size, *args).";
            secondFarm.multiUnlockDescr = "Increases the maximum number of simultaneous farms (minimum size 4x4).";
            secondFarm.docs = SecondFarmDocPath;
            secondFarm.unlocks = new List<string> { SpawnFarmFunctionName };

            unlocksDict[SecondFarmUnlockName] = secondFarm;

            Plugin.Log.LogInfo(string.Format(
                "Injected 5-tier node '{0}' (100x '{1}' cost, grants '{2}') and disabled leaderboard unlocks!",
                SecondFarmUnlockName,
                parentNode.unlockName,
                SpawnFarmFunctionName
            ));
        }

        [HarmonyPatch(typeof(Farm), nameof(Farm.UnlockOrUpgrade))]
        [HarmonyPrefix]
        public static bool FarmUnlockOrUpgradePrefix(UnlockSO unlockSO, ref bool __result)
        {
            if (unlockSO != null && IsLeaderboardUnlock(unlockSO.unlockName))
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Farm), nameof(Farm.NumUnlocked), new Type[] { typeof(string) })]
        [HarmonyPrefix]
        public static bool FarmNumUnlockedStringPrefix(string unlock, ref int __result)
        {
            if (IsLeaderboardUnlock(unlock))
            {
                __result = 0;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Farm), nameof(Farm.NumUnlocked), new Type[] { typeof(UnlockSO) })]
        [HarmonyPrefix]
        public static bool FarmNumUnlockedSOPrefix(UnlockSO unlockSO, ref int __result)
        {
            if (unlockSO != null && IsLeaderboardUnlock(unlockSO.unlockName))
            {
                __result = 0;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Farm), nameof(Farm.IsUnlocked))]
        [HarmonyPrefix]
        public static bool FarmIsUnlockedPrefix(string s, ref bool __result)
        {
            if (IsLeaderboardUnlock(s))
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Localizer), nameof(Localizer.Localize), new Type[] { typeof(string) })]
        [HarmonyPrefix]
        public static bool LocalizePrefix(string key, ref string __result)
        {
            if (key == SecondFarmUnlockName)
            {
                __result = "Multi-Farm";
                return false;
            }

            if (key == "code_tooltip_" + SpawnFarmFunctionName)
            {
                __result = GetSpawnFarmFunctionDoc();
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(Localizer), nameof(Localizer.LoadDoc), new Type[] { typeof(string) })]
        [HarmonyPrefix]
        public static bool LoadDocPrefix(string doc, ref string __result)
        {
            if (doc == SecondFarmDocPath)
            {
                __result = GetSecondFarmInfoPage();
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(TooltipUtils), nameof(TooltipUtils.UnlockTooltip))]
        [HarmonyPostfix]
        public static void UnlockTooltipPostfix(string unlockName, ref TooltipInfo __result)
        {
            if (unlockName != SecondFarmUnlockName || __result == null || MainSim.Inst == null)
                return;

            UnlockSO unlock = global::ResourceManager.GetUnlock(unlockName);
            if (unlock == null)
                return;

            int level = MainSim.Inst.NumUnlocked(unlockName);
            int currentMax = SecondFarmManager.GetMaxTotalFarmsForLevel(level);
            int nextMax = SecondFarmManager.GetMaxTotalFarmsForLevel(Math.Min(MaxSecondFarmTier, level + 1));

            string tierOverview =
                "\n\n**Farm Access by Tier:**\n" +
                "- Tier 1: **2 farms** (1 main + 1 spawned)\n" +
                "- Tier 2: **3 farms** (1 main + 2 spawned)\n" +
                "- Tier 3: **4 farms** (1 main + 3 spawned)\n" +
                "- Tier 4: **6 farms** (1 main + 5 spawned)\n" +
                "- Tier 5: **8 farms** (1 main + 7 spawned)";

            string body;
            if (level > unlock.maxUnlockLevel)
            {
                body = "Upgrade level is above the maximum. Stats and Achievements are disabled while this is the case. Click to reset to the max level.";
            }
            else if (level <= 0)
            {
                body = string.Format(
                    "{0}\n\n**Current Access:** 1 farm (main only)\n**Tier 1 Access:** 2 total farms (1 main + 1 spawned){1}",
                    unlock.description,
                    tierOverview
                );
            }
            else if (level < unlock.maxUnlockLevel)
            {
                body = string.Format(
                    "{0}\n\n**Tier {1} / {2}**\n**Current Access:** {3} total farms (1 main + {4} spawned)\n**Next Upgrade (Tier {5}):** {6} total farms (1 main + {7} spawned){8}",
                    unlock.multiUnlockDescr,
                    level,
                    MaxSecondFarmTier,
                    currentMax,
                    currentMax - 1,
                    level + 1,
                    nextMax,
                    nextMax - 1,
                    tierOverview
                );
            }
            else
            {
                body = string.Format(
                    "{0}\n\n**Tier {1} / {2} (Max)**\n**Current Access:** {3} total farms (1 main + {4} spawned){5}",
                    unlock.multiUnlockDescr,
                    MaxSecondFarmTier,
                    MaxSecondFarmTier,
                    currentMax,
                    currentMax - 1,
                    tierOverview
                );
            }

            string costSection = "";
            ItemBlock unlockCost = MainSim.Inst.GetUnlockCost(unlock);
            if (unlockCost != null && !unlockCost.IsEmpty())
            {
                costSection = "\n\n" + string.Format(Localizer.Localize("unlock_tooltip_template_cost"), unlock.unlockName);
            }

            string docLink = level > 0 ? unlock.docs : "";
            string fullText = string.Format("## Multi-Farm\n{0}{1}", body, costSection);
            __result = new TooltipInfo(fullText, 0f, Vector3.zero, TooltipInfo.Anchor.Auto, docLink);
        }

        private static string GetSpawnFarmFunctionDoc()
        {
            return
                "## spawn_farm(function, size, *args)\n" +
                "Spawns a parallel farm plot of dimensions **size x size** and executes **function(*args)** on its primary drone.\n\n" +
                "- **function**: User-defined function to run on the new farm.\n" +
                "- **size**: Side length of the spawned farm (minimum **4**).\n" +
                "- ***args**: Optional arguments copied and passed to **function**.\n" +
                "- **Returns**: A drone handle compatible with **wait_for(handle)** and **has_finished(handle)**, or **None** if **size < 4**, your Multi-Farm tier cap is reached, insufficient grid budget remains, or your global Megafarm drone cap is full.";
        }

        private static string GetSecondFarmInfoPage()
        {
            return
                "# Multi-Farm\n" +
                "Multi-Farm lets you split your farm's maximum **expand** grid budget into multiple independent farm plots running Python functions in parallel.\n\n" +
                "## Unlock Tiers\n" +
                "Upgrading **Multi-Farm** increases the maximum number of simultaneous farms (including your primary farm):\n" +
                "- **Tier 1:** Up to **2** total farms (1 main + 1 spawned)\n" +
                "- **Tier 2:** Up to **3** total farms (1 main + 2 spawned)\n" +
                "- **Tier 3:** Up to **4** total farms (1 main + 3 spawned)\n" +
                "- **Tier 4:** Up to **6** total farms (1 main + 5 spawned)\n" +
                "- **Tier 5:** Up to **8** total farms (1 main + 7 spawned)\n\n" +
                "## Shared Grid & Drone Budgets\n" +
                "- **Minimum Size (4x4):** Every farm—including your primary farm—must be at least **4x4**. Calling **spawn_farm()** with **size < 4** returns **None**.\n" +
                "- **Shared Grid Budget:** Spawning a **size x size** farm reserves **size** tiles of width from your maximum **expand** size (**max_size - sum(spawned_sizes)**). For example, at **32x32** max size with Tier 5 unlocked, you can run eight **4x4** farms simultaneously (**8 x 4 = 32**).\n" +
                "- **Shared Megafarm Drone Cap:** Every spawned farm uses 1 drone slot from your global **Megafarm** drone limit, and helper drones spawned via **spawn_drone()** inside any farm also count toward that shared total. For example, with **32** max drones across **8** farms, each farm can run **4** drones (or **8** drones across **4** farms).\n" +
                "- **Fair Play:** In-game leaderboards are disabled while the Multi-Farm mod is active.\n" +
                "- **Lifecycle:** A spawned farm stays active until its worker function returns or **clear()** is called on the primary farm.\n\n" +
                "## Example\n" +
                "    def worker(farm_id):\n" +
                "        size = get_world_size()\n" +
                "        while True:\n" +
                "            for x in range(size):\n" +
                "                for y in range(size):\n" +
                "                    if can_harvest():\n" +
                "                        harvest()\n" +
                "                    move(North)\n" +
                "                move(East)\n\n" +
                "    h = spawn_farm(worker, 4, 2)\n" +
                "    if h != None:\n" +
                "        quick_print(\"Spawned farm 2!\")\n\n" +
                "## Known Issues:\n" +
                "- **Print:** Print will have a drone do the drone animation but no smoke so no data\n" +
                "- **Error Tips:** No error tips if you miss use the functions\n" +
                "- **Mouse Hover:** Can't hover the mouse over the other farms for data\n" +
                "- **Animations:** Some Animations are bugged. like the Dino Tail will go to the moon.\n";
        }
    }
}