using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;
using Action = Control.Action;
using Key = Control.Key;

namespace MFLColoring
{
    /// The paint brush in Photo Mode: input, strokes and undo. World holds the paint itself.
    public sealed class PaintTool : MonoBehaviour
    {
        const float SmallestBrush = 0.006f, BiggestBrush = 0.25f; // radius as a share of the screen's height
        const float ClearSeconds = 0.8f;
        const int UndoSteps = 100;

        public static PaintTool Instance { get; private set; }
        /// While painting, the hooks keep these inputs from photo mode; also for the rest of the frame it ends in.
        public static int HoldsInputUntil { get; private set; } = -1;
        public static bool Looking { get; private set; }

        World world;
        PaintPanel panel;
        BrushRing ring;
        readonly List<PaintSurface.Stroke> undo = new(), redo = new();
        PaintSurface.Stroke stroke;
        Kind strokeKind;

        bool open, pressed, waiting;
        int color = 5; // the editor's orange
        float size = 0.03f, clearHeld;
        Vector2 last;
        WindowsCursor.Point cursorBeforeLook;
        string plainPrompt, shownPrompt;

        public PaintTool(IntPtr handle) : base(handle) { }

        static bool InPhotoMode => Conf.g != null && Conf.g.state == Game.State.PhotoMode;

        /// Straight from Unity: the game's Control.GetPointerPos stays mid-screen all through photo mode.
        static Vector2 MousePosition => Input.mousePosition;

        void Awake() => Instance = this;

        void Update()
        {
            try
            {
                var game = Conf.g;
                if (game?.player?.vehicle == null || game.rfm?.GetMainFrame() == null) return;
                if (world == null || world.GamePointer != game.Pointer) StartWorld(game);
                world.Update();

                if (open && !InPhotoMode) Close(false);
                if (InPhotoMode)
                {
                    if (Control.GetKeyDown(Plugin.PaintKey.Value, true))
                    {
                        if (open) Close(true);
                        else Open();
                    }
                    else if (open && Control.GetKeyDown(Key.Escape, true)) Close(true);
                    ShowPrompt();
                }
                if (open) Paint();
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError(e);
            }
        }

        // The game writes each moving part's place, the palette and the cursor in its own Update, so these come after.
        void LateUpdate()
        {
            if (world == null || Conf.g == null || world.GamePointer != Conf.g.Pointer) return;
            world.LateUpdate();
            if ((world.HasPaint || open) && LivePalette.Update(Conf.g)) world.ColorsChanged();
            PaintCamera.Update(open || world.HasSky);
            if (!open) return;
            Cursor.visible = !Looking;
            Cursor.lockState = Looking ? CursorLockMode.Locked : CursorLockMode.None;
        }

        void OnApplicationQuit()
        {
            try { if (open) Close(false); }
            finally { World.FinishWriting(); }
        }

        void StartWorld(Game game)
        {
            if (open) world.SaveVehicle(); // the game went away with the brush still out
            world?.Remove();
            panel?.Destroy();
            ring?.Destroy();
            panel = null;
            ring = null;
            open = pressed = waiting = Looking = false;
            stroke = null;
            undo.Clear();
            redo.Clear();
            plainPrompt = shownPrompt = null;
            world = new World(game, Hooks.LoadedFrom);
            world.VehicleChanged += () =>
            {
                undo.Clear();
                redo.Clear();
            };
        }

        [HideFromIl2Cpp]
        internal void SaveWorld(Game game, string saveFile)
        {
            // Just after loading, the paint at hand may still be the previous game's.
            if (world == null || world.GamePointer != game.Pointer)
            {
                if (game.rfm?.GetMainFrame() == null) return;
                StartWorld(game);
            }
            world.SaveWorld(saveFile);
        }

        void Open()
        {
            LivePalette.Update(Conf.g);
            panel = new PaintPanel();
            ring = new BrushRing();
            world.ToolOpen = true;
            world.LookNow();
            last = MousePosition;
            open = true;
            HoldsInputUntil = Time.frameCount;
            Audio.PlayUIOpen();
        }

        void Close(bool audible)
        {
            EndStroke();
            world.SaveVehicle();
            world.NotePaint();
            if (Looking) StopLooking();
            open = false;
            HoldsInputUntil = Time.frameCount;
            world.ToolOpen = false;
            clearHeld = 0;
            panel?.Destroy();
            ring?.Destroy();
            panel = null;
            ring = null;
            Conf.g.inputPrompt.SetHoldBarProgress(0);
            if (InPhotoMode) Cursor.visible = false;
            if (audible) Audio.PlayUIBack();
            // World paint is saved along with the game, so have the game save now rather than risk quitting first.
            if (world.Unsaved && !Conf.g.isNetClient) Conf.g.AutoSaveGame();
        }

        /// The game's own hint bar, with our entries. The game shows and hides it as usual.
        void ShowPrompt()
        {
            var prompt = Conf.g.inputPrompt;
            if (prompt.photoModePromptText != shownPrompt) plainPrompt = prompt.photoModePromptText; // new game or language
            string paintKey = Control.GetKeyString(Plugin.PaintKey.Value);
            string text;
            if (!open)
            {
                int at = plainPrompt.IndexOf("$PhotoModeHideUI$", StringComparison.Ordinal);
                text = plainPrompt.Insert(Mathf.Max(0, at), paintKey + " Paint   ");
            }
            else
            {
                string Glyph(Key key) => Control.GetKeyString(key);
                text = Glyph(Key.MouseButtonLeft) + " Paint   " + Glyph(Key.MouseButtonRight) + " Look   $PhotoModeCamera$ Move   $EditorZoom$ Size   $EditorEyeDropper$ Pick colour   $EditorUndo$ Undo   $EditorRedo$ Redo   " + Glyph(Key.Backspace) + " Clear all   $PhotoModeHideUI$ Hide UI   " + Glyph(Key.Escape) + " Done";
            }
            if (text == prompt.photoModePromptText) return;
            prompt.photoModePromptText = shownPrompt = text;
            if (Conf.g.player.playCamera.photoModeInputPromptVisible) prompt.ShowPhotoModePrompt();
        }

        void Paint()
        {
            HoldsInputUntil = Time.frameCount;
            bool uiVisible = Conf.g.player.playCamera.photoModeInputPromptVisible;
            Vector2 mouse = MousePosition;

            if (Control.GetKey(Key.MouseButtonRight, true))
            {
                if (!Looking)
                {
                    EndStroke();
                    waiting = false;
                    cursorBeforeLook = WindowsCursor.Position;
                    Looking = true;
                }
                ring.Hide();
                panel.Draw(uiVisible, color, -1);
                return;
            }
            if (Looking) StopLooking();

            float scroll = Control.GetMouseWheelDelta();
            if (scroll != 0) size = Mathf.Clamp(size * (scroll > 0 ? 1.2f : 1 / 1.2f), SmallestBrush, BiggestBrush);
            if (Control.GetButtonDown(Action.EditorUndo, true)) Step(undo, redo);
            if (Control.GetButtonDown(Action.EditorRedo, true)) Step(redo, undo);
            HoldToClear();

            int button = panel.ButtonAt(mouse, out bool onPanel);
            bool down = Control.GetKey(Key.MouseButtonLeft, true), justPressed = down && !pressed;
            pressed = down;
            if (justPressed && button >= 0)
            {
                color = button == Palette.Count ? 0 : button + 1;
                Audio.PlayUISubmit();
            }

            var camera = Conf.s.mainCamera;
            World.Hit hit = default;
            bool aimed = !(onPanel && stroke == null) && world.Cast(camera.ScreenPointToRay(mouse), out hit, stroke != null && strokeKind == Kind.Sky);
            if (aimed && Control.GetButtonDown(Action.EditorEyeDropper, true))
            {
                byte picked = world.ColorAt(hit);
                if (picked == 0) Audio.PlayUIError();
                else
                {
                    color = picked;
                    Audio.PlayUISubmit();
                }
            }

            // A stroke may begin off target, such as on far hills, and starts to paint at the first thing it meets.
            if (justPressed) waiting = !onPanel;
            if (!down) waiting = false;
            if (waiting && aimed)
            {
                waiting = false;
                stroke = new PaintSurface.Stroke();
                strokeKind = hit.Skin.Kind;
                last = mouse;
                Spray(true);
            }
            if (stroke != null)
            {
                if (down) Extend(camera, mouse);
                else EndStroke();
            }
            last = mouse;
            world.Redraw();

            if (aimed && uiVisible) ring.Show(hit.Point.ToUnity(), hit.Normal.ToUnity(), Radius(camera, hit), color);
            else ring.Hide();
            panel.Draw(uiVisible, color, stroke == null ? button : -1);
        }

        /// The brush keeps its size on screen, so it covers more the further away it is used.
        [HideFromIl2Cpp]
        float Radius(Camera camera, in World.Hit hit)
        {
            float tall = 2 * Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad / 2) * hit.Distance;
            return Mathf.Max(size * tall, hit.Skin.Spacing);
        }

        /// Paint from the last mouse position to this one, close enough together to leave no gaps.
        void Extend(Camera camera, Vector2 mouse)
        {
            int steps = Mathf.Clamp(Mathf.CeilToInt((mouse - last).magnitude / Mathf.Max(2, size * Screen.height / 3)), 1, 60);
            Dab(camera, last, out var before);
            for (int i = 1; i <= steps; i++)
            {
                Vector2 from = Vector2.Lerp(last, mouse, (i - 1) / (float)steps), to = Vector2.Lerp(last, mouse, i / (float)steps);
                bool hit = Dab(camera, to, out var after);
                Fill(camera, from, before, to, after, 0);
                before = hit ? after : default;
            }
        }

        /// Ground seen at a shallow angle covers many metres in a few pixels, so dabs that look close may not touch.
        [HideFromIl2Cpp]
        void Fill(Camera camera, Vector2 from, World.Hit before, Vector2 to, World.Hit after, int depth)
        {
            if (depth == 6 || before.Skin == null || after.Skin == null) return;
            float gap = System.Numerics.Vector3.Distance(before.Point, after.Point);
            if (gap < Radius(camera, before) / 2) return;
            var middle = (from + to) / 2;
            if (!Dab(camera, middle, out var between)) return;
            Fill(camera, from, before, middle, between, depth + 1);
            Fill(camera, middle, between, to, after, depth + 1);
        }

        [HideFromIl2Cpp]
        bool Dab(Camera camera, Vector2 at, out World.Hit hit)
        {
            var ray = camera.ScreenPointToRay(at);
            if (!world.Cast(ray, out hit, strokeKind == Kind.Sky) || hit.Skin.Kind != strokeKind)
            {
                hit = default;
                return false;
            }
            world.Stamp(strokeKind, new PaintSurface.Brush
            {
                Center = hit.Point, View = ray.direction.ToNumerics(), Radius = Radius(camera, hit), Color = (byte)color,
            }, stroke);
            return true;
        }

        void EndStroke()
        {
            if (stroke == null) return;
            Spray(false);
            Remember(stroke);
            stroke = null;
        }

        [HideFromIl2Cpp]
        void Remember(PaintSurface.Stroke step)
        {
            if (step.IsEmpty) return;
            undo.Add(step);
            if (undo.Count > UndoSteps) undo.RemoveAt(0);
            redo.Clear();
        }

        [HideFromIl2Cpp]
        void Step(List<PaintSurface.Stroke> from, List<PaintSurface.Stroke> to)
        {
            EndStroke();
            if (from.Count == 0)
            {
                Audio.PlayUIError();
                return;
            }
            var step = from[^1];
            from.RemoveAt(from.Count - 1);
            world.Swap(step);
            to.Add(step);
            Audio.PlayUISelect();
        }

        void HoldToClear()
        {
            bool held = Control.GetKey(Key.Backspace, true);
            if (!held && clearHeld == 0) return;
            float before = clearHeld;
            clearHeld = held ? clearHeld + Time.unscaledDeltaTime : 0;
            Conf.g.inputPrompt.SetHoldBarProgress(clearHeld < ClearSeconds ? clearHeld / ClearSeconds : 0);
            if (before >= ClearSeconds || clearHeld < ClearSeconds) return;
            EndStroke();
            var step = new PaintSurface.Stroke();
            world.ClearAll(step);
            Remember(step);
            Audio.PlayUISubmit();
        }

        /// The editor's spray can.
        static void Spray(bool on)
        {
            var sound = Conf.g.editor?.sprayAudio;
            if (sound == null) return;
            if (on) sound.Start();
            else sound.StopFade();
        }

        void StopLooking()
        {
            Looking = false;
            Cursor.lockState = CursorLockMode.None;
            WindowsCursor.Position = cursorBeforeLook; // locking parks the cursor mid-screen; put it back
        }
    }

    /// Where the Windows cursor is. Apart from PaintTool, as game components can't hold calls into other libraries.
    static class WindowsCursor
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Point { public int X, Y; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);

        public static Point Position
        {
            get => GetCursorPos(out var point) ? point : default;
            set => SetCursorPos(value.X, value.Y);
        }
    }
}
