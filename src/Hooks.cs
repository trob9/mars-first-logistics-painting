using HarmonyLib;
using UnityEngine;
using Action = Control.Action;

namespace MFLColoring
{
    /// Where the mod listens in on the game: the inputs photo mode would take for itself, and saving and loading.
    static class Hooks
    {
        static bool Taken(Action action)
        {
            if (Time.frameCount > PaintTool.HoldsInputUntil) return false;
            switch (action)
            {
                // The mouse buttons wind the clock in photo mode; here they are the brush.
                case Action.PhotoModeTimeOfDay:
                case Action.PhotoModeAdvanceTimeOfDay:
                case Action.PhotoModeRewindTimeOfDay:
                // Escape puts the brush away before it leaves photo mode.
                case Action.UIBack:
                case Action.Menu:
                    return true;
                case Action.Camera:
                case Action.CameraX:
                case Action.CameraY:
                    return !PaintTool.Looking;
                default:
                    return false;
            }
        }

        [HarmonyPatch(typeof(Control), nameof(Control.GetButtonDown)), HarmonyPrefix]
        static bool GetButtonDown(Action __0, ref bool __result) => Pass(__0, ref __result);
        [HarmonyPatch(typeof(Control), nameof(Control.GetButtonUp)), HarmonyPrefix]
        static bool GetButtonUp(Action __0, ref bool __result) => Pass(__0, ref __result);
        [HarmonyPatch(typeof(Control), nameof(Control.GetButton)), HarmonyPrefix]
        static bool GetButton(Action __0, ref bool __result) => Pass(__0, ref __result);
        [HarmonyPatch(typeof(Control), nameof(Control.GetAxis)), HarmonyPrefix]
        static bool GetAxis(Action __0, ref float __result) => Pass(__0, ref __result);
        [HarmonyPatch(typeof(Control), nameof(Control.GetAxisRelative)), HarmonyPrefix]
        static bool GetAxisRelative(Action __0, ref float __result) => Pass(__0, ref __result);

        static bool Pass<T>(Action action, ref T result)
        {
            if (!Taken(action)) return true;
            result = default;
            return false;
        }

        /// The last save file the game managed to read; the running game came from it.
        public static string LoadedFrom { get; private set; }

        [HarmonyPatch(typeof(Save), nameof(Save.LoadGameStateFromFile)), HarmonyPostfix]
        static void Loaded(string __0, Save.State __result)
        {
            if (__result != null) LoadedFrom = __0;
        }

        [HarmonyPatch(typeof(Game), nameof(Game.CreateNewSaveState)), HarmonyPostfix]
        static void StartedNew() => LoadedFrom = null;

        // Not Save.SaveState: the compiler folded that into this one, so a hook there never runs.
        [HarmonyPatch(typeof(Game), nameof(Game.SaveGame)), HarmonyPostfix]
        static void Saved(Game __instance, int __0) => PaintTool.Instance?.SaveWorld(__instance, Save.SlotFilename(__0));
    }
}
