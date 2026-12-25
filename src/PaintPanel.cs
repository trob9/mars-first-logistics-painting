using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Shapes;
using TMPro;
using UnityEngine;

namespace MFLColoring
{
    /// The colour picker: copies of the game's own Colours panel pieces, so it looks and scales like the editor.
    /// Sits top left, lined up with the hint bar below it.
    sealed class PaintPanel
    {
        const int Columns = 8, Rows = Palette.Count / Columns;
        const float Cell = 0.5f, Border = 0.125f, Header = 0.5f, Margin = 0.5f; // the UI is 10 units tall
        const float Width = Columns * Cell + Border * 2, Height = Header + Rows * Cell + Border;
        const float Depth = -24; // the hint bar is at -25

        readonly GameObject root;
        readonly Renderer[] icons = new Renderer[Palette.Count];
        readonly GameObject[] selected = new GameObject[Palette.Count + 1], hovered = new GameObject[Palette.Count + 1];
        readonly Camera camera = Conf.s.uiCamera;
        readonly MaterialPropertyBlock block = new();
        int lastHover = -1;

        public PaintPanel()
        {
            var editor = Conf.g.editor;
            var source = editor.editorUI.transform.Find("Toolbar/ColorSelect");
            root = new GameObject("MFLColoringPanel") { layer = source.gameObject.layer };
            root.transform.SetParent(Conf.g.inputPrompt.go.transform.parent, false);

            Copy(source.Find("BG"), root.transform, new Vector3(Width / 2, -Height / 2, 4), new Vector3(Width, Height, 1));
            Copy(source.Find("InnerBG"), root.transform, new Vector3(Width / 2, -Header - Rows * Cell / 2, 3.5f), new Vector3(Columns * Cell, Rows * Cell, 1));
            Label(source, root.transform, new Vector3(Border, -Header / 2, 0), TextAlignmentOptions.Left);

            float s = Cell / 0.75f; // the editor's buttons are 0.75 wide
            for (int i = 0; i < Palette.Count; i++)
            {
                var button = Button(editor.colorButtonTemplate, "Colour" + (i + 1), i, new Vector3(Border + (i % Columns + 0.5f) * Cell, -Header - (i / Columns + 0.5f) * Cell, 0));
                button.localScale = new Vector3(s, s, 1);
                icons[i] = button.Find("IconSolid").GetComponent<Renderer>();
            }

            // The eraser is the same button stretched, with a label where the colour would be.
            const float w = 1.25f, h = 0.375f;
            var eraser = Button(editor.colorButtonTemplate, "Eraser", Palette.Count, new Vector3(Width - Border - w / 2, -Header / 2, 0));
            foreach (string part in new[] { "BG", "SelectedCursor", "FocusFrame" }) eraser.Find(part).localScale = new Vector3(w, h, 1);
            UnityEngine.Object.Destroy(eraser.Find("IconSolid").gameObject);
            Copy(source.Find("InnerBG"), eraser, new Vector3(0, 0, 2), new Vector3(w, h, 1));
            Label(source, eraser, Vector3.zero, TextAlignmentOptions.Center).text = "Eraser";
            Reposition();
        }

        Transform Button(GameObject template, string name, int index, Vector3 at)
        {
            var go = UnityEngine.Object.Instantiate(template, root.transform);
            go.name = name;
            // Only its looks: the editor's behaviour would react to the editor's keys.
            UnityEngine.Object.DestroyImmediate(go.GetComponent<UIColorButton>());
            UnityEngine.Object.Destroy(go.transform.Find("IconTransparent").gameObject);
            go.transform.localPosition = at;
            selected[index] = go.transform.Find("SelectedCursor").gameObject;
            hovered[index] = go.transform.Find("FocusFrame").gameObject;
            go.SetActive(true);
            return go.transform;
        }

        static TextMeshPro Label(Transform source, Transform parent, Vector3 at, TextAlignmentOptions alignment)
        {
            var label = Copy(source.Find("Title"), parent, at, null).GetComponent<TextMeshPro>();
            label.alignment = alignment;
            label.rectTransform.pivot = new Vector2(alignment == TextAlignmentOptions.Left ? 0 : 0.5f, 0.5f);
            label.transform.localPosition = at; // moving the pivot shifts it
            return label;
        }

        static Transform Copy(Transform source, Transform parent, Vector3 at, Vector3? scale)
        {
            var copy = UnityEngine.Object.Instantiate(source.gameObject, parent).transform;
            copy.name = source.name;
            foreach (var text in copy.GetComponents<I2.Loc.Localize>()) UnityEngine.Object.DestroyImmediate(text); // already in the player's language
            copy.localPosition = at;
            if (scale != null) copy.localScale = scale.Value;
            copy.gameObject.SetActive(true);
            return copy;
        }

        void Reposition()
        {
            // As the game's own anchors do: hug the corner, but not on screens wider than 2:1.
            float half = camera.orthographicSize, aspect = Mathf.Min(camera.aspect, Anchor.maxAspect);
            root.transform.position = new Vector3(-half * aspect + Margin, half - Margin, Depth);
        }

        /// Which button is under the mouse: 0-31 colours, 32 eraser, -1 none. onPanel is also true between buttons.
        public int ButtonAt(Vector2 mouse, out bool onPanel)
        {
            Vector3 p = camera.ScreenToWorldPoint(mouse) - root.transform.position;
            onPanel = root.activeSelf && p.x >= 0 && p.x <= Width && p.y <= 0 && p.y >= -Height;
            if (!onPanel) return -1;
            if (p.y > -Header) return p.x > Width - Border - 1.25f && p.x < Width - Border ? Palette.Count : -1;
            int col = Mathf.FloorToInt((p.x - Border) / Cell), row = Mathf.FloorToInt((-p.y - Header) / Cell);
            return col >= 0 && col < Columns && row < Rows ? row * Columns + col : -1;
        }

        /// color is a paint colour: 1-32, or 0 for the eraser.
        public void Draw(bool visible, int color, int hover)
        {
            if (root.activeSelf != visible) root.SetActive(visible);
            if (!visible) return;
            Reposition();
            int chosen = color == 0 ? Palette.Count : color - 1;
            for (int i = 0; i < selected.Length; i++)
            {
                if (selected[i].activeSelf != (i == chosen)) selected[i].SetActive(i == chosen);
                if (hovered[i].activeSelf != (i == hover)) hovered[i].SetActive(i == hover);
            }
            for (int i = 0; i < icons.Length; i++)
            {
                icons[i].GetPropertyBlock(block);
                block.SetColor(MaterialProps.color, LivePalette.Color(i + 1));
                icons[i].SetPropertyBlock(block);
            }
            if (hover != lastHover && hover >= 0) Audio.PlayUISelect();
            lastHover = hover;
        }

        public void Destroy() => UnityEngine.Object.Destroy(root);
    }

    /// The ring that shows where the brush will paint. It lies on the surface, at the size of the dab.
    sealed class BrushRing
    {
        static readonly Color Ink = new(0.12f, 0.12f, 0.12f), Paper = new(1, 0.953f, 0.835f);

        readonly GameObject root = new("MFLColoringBrush");
        readonly Disc outer, inner;

        public BrushRing()
        {
            outer = Ring(Ink);
            outer.SortingOrder = 10; // above painted sky
            inner = Ring(Paper);
            inner.SortingOrder = 11; // the colour sits on the ink
        }

        Disc Ring(Color color)
        {
            var go = new GameObject("Ring") { layer = PaintCamera.Layer };
            go.transform.SetParent(root.transform, false);
            var disc = go.AddComponent<Disc>();
            disc.Type = DiscType.Ring;
            disc.Geometry = DiscGeometry.Flat2D;
            disc.ThicknessSpace = ThicknessSpace.Pixels;
            disc.ZTest = UnityEngine.Rendering.CompareFunction.Always;
            disc.Color = color;
            return disc;
        }

        public void Hide() => root.SetActive(false);

        public void Show(Vector3 at, Vector3 normal, float radius, int color)
        {
            root.SetActive(true);
            root.transform.SetPositionAndRotation(at, Quaternion.LookRotation(normal));
            float px = Screen.height / 1440f;
            outer.Radius = inner.Radius = radius;
            outer.Thickness = 9 * px;
            inner.Thickness = 5 * px;
            inner.Color = color == 0 ? Paper : LivePalette.Color(color);
        }

        public void Destroy() => UnityEngine.Object.Destroy(root);
    }

    /// Draws the ring and the painted sky after the world's ink and colours are done. The game has such a camera
    /// for its in-world signs, but turns it off in Colouring-in mode.
    static class PaintCamera
    {
        public const int Layer = 31; // the game's layers and cameras leave this one alone
        static Camera camera;

        public static void Update(bool needed)
        {
            var main = Conf.s.mainCamera;
            if (camera == null)
            {
                if (!needed) return;
                var go = new GameObject("MFLColoringCamera");
                go.transform.SetParent(main.transform, false);
                camera = go.AddComponent<Camera>();
                camera.clearFlags = CameraClearFlags.Nothing;
                camera.cullingMask = 1 << Layer;
                camera.nearClipPlane = main.nearClipPlane;
                camera.farClipPlane = main.farClipPlane;
                camera.depth = main.depth + 0.5f;
            }
            camera.enabled = needed && main.isActiveAndEnabled;
            camera.fieldOfView = main.fieldOfView;
        }
    }

    /// The game's 32 part colours as they look at this moment (they darken at night), kept in palette entries
    /// that only paint uses. Colouring-in mode turns the rest of the palette white; paint keeps its colour.
    static class LivePalette
    {
        static readonly Vector4[] colors = new Vector4[Palette.Count + 1];
        static readonly Vector4[] reported = new Vector4[Palette.Count + 1];

        public static Color Color(int color) => new(colors[color].x, colors[color].y, colors[color].z);

        /// Brings the colours up to date; true when any has changed visibly since the last time this said so.
        public static bool Update(Game game)
        {
            bool changed = false;
            var cycle = game.dayNightCycle;
            var palette = cycle.colors;
            bool white = cycle.currentPaletteEffect == DayNightCycle.PaletteEffect.Coloring || IsBlank(palette);
            for (int i = 1; i <= Palette.Count; i++)
            {
                if (!white || colors[i].w == 0)
                {
                    colors[i] = palette[Palette.FirstPartColor + i - 1];
                    changed |= (colors[i] - reported[i]).sqrMagnitude > 1e-5f;
                }
                palette[Palette.Slots[i]] = colors[i];
            }
            game.mainCamPPMat.SetVectorArray(MaterialProps.palette, palette);
            if (changed) colors.CopyTo(reported, 0);
            return changed;
        }

        /// The palette changes back a frame or so after the mode does, so look at the colours themselves.
        static bool IsBlank(Il2CppStructArray<Vector4> palette)
        {
            for (int i = 0; i < Palette.Count; i++)
            {
                var c = palette[Palette.FirstPartColor + i];
                if (c.x < 0.99f || c.y < 0.99f || c.z < 0.99f) return false;
            }
            return true;
        }
    }
}
