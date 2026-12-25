using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace MFLColoring
{
    [BepInPlugin("tom.mfl.coloring", "MFL Coloring In", "2.0.0")]
    public sealed class Plugin : BasePlugin
    {
        internal static ManualLogSource Logger;
        internal static ConfigEntry<Control.Key> PaintKey;

        public override void Load()
        {
            Logger = Log;
            PaintKey = Config.Bind("Keys", "Paint", Control.Key.P, "Take out or put away the paint brush in Photo Mode. The other keys follow the game's own bindings.");
            Harmony.CreateAndPatchAll(typeof(Hooks), "tom.mfl.coloring");
            AddComponent<PaintTool>();
            Log.LogInfo($"Loaded. In Photo Mode, press {PaintKey.Value} to paint.");
        }
    }
}
