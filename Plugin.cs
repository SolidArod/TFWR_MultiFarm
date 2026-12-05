using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace TFWR_MultiFarm
{
    [BepInPlugin("com.solidarod.tfwr.multifarm", "TFWR MultiFarm", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        private void Awake()
        {
            Log = base.Logger;
            var harmony = new Harmony("com.solidarod.tfwr.multifarm");
            harmony.PatchAll();
            TechTreePatch.InjectSecondFarm();
            Log.LogInfo("TFWR MultiFarm loaded!");
        }
    }
}