using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using N = System.Numerics;

namespace MFLColoring
{
    /// What a stroke may cover. A stroke stays on the kind of thing it started on.
    enum Kind { Vehicle, Cargo, World, Sky }

    /// One paintable thing that is in the game right now: a vehicle part, a rock, a wall, a square of ground.
    /// Its paint lives in Surface, which outlasts it; this draws that paint in the right place.
    sealed class Skin
    {
        public const string ObjectName = "MFLColoringPaint";
        static readonly int InterpMat = Shader.PropertyToID("_InterpMat");
        const float PullStart = 60, PullShare = 0.03f; // metres, and metres per metre beyond that
        static MaterialPropertyBlock block;

        sealed class Overlay
        {
            public Mesh Mesh;
            public MeshRenderer Renderer;
            public List<N.Vector2> Uvs;
            public Vector3 Middle, SeenFrom = Vector3.positiveInfinity;
        }

        public string Key;
        public Kind Kind;
        public PaintSurface Surface;
        public float Spacing; // between paint points, in metres
        public Renderer Source; // null for ground and sky
        public Material Material;
        /// Plain colours without the game's shading, ink or fog, for the sky.
        public bool Flat;
        public bool Moves; // drawn at the matrix the game hands the shader, not at its transform
        public Bounds Bounds;
        public Func<MeshData> ReadMesh;
        public Func<bool> CanRead; // for ground, whose mesh is only there when the player is near
        /// Set for things drawn by an object of our own, at this place in the world.
        public Vector3d? Origin;
        public GameObject Holder;
        public float Raise; // metres above that place

        readonly Dictionary<(int, int, int), Overlay> overlays = new();
        MeshData mesh;
        bool meshRead, drawn;

        public MeshData Mesh
        {
            get
            {
                if (meshRead || (CanRead != null && !CanRead())) return mesh;
                mesh = ReadMesh();
                meshRead = true;
                return mesh;
            }
        }

        public bool Alive => Holder != null || Source != null;

        public Matrix4x4 ToWorld()
        {
            if (Source == null || Origin != null) return Holder.transform.localToWorldMatrix;
            if (!Moves) return Source.transform.localToWorldMatrix;
            // The game smooths motion between physics steps by handing the shader this matrix.
            block ??= new MaterialPropertyBlock();
            Source.GetPropertyBlock(block);
            return block.HasMatrix(InterpMat) ? block.GetMatrix(InterpMat) : Source.transform.localToWorldMatrix;
        }

        /// Rebuild the meshes a change touched.
        public void Refresh()
        {
            if (!drawn) // first time on screen: everything that is painted, not just what changed
                foreach (var chunk in Surface.Chunks) Surface.DirtyChunks.Add(chunk);
            drawn = true;
            foreach (var chunk in Surface.DirtyChunks)
            {
                var positions = new List<N.Vector3>();
                var normals = new List<N.Vector3>();
                var uvs = new List<N.Vector2>();
                Surface.BuildChunk(chunk, Palette.Slots, positions, normals, uvs);
                if (!overlays.TryGetValue(chunk, out var overlay))
                {
                    if (positions.Count == 0) continue;
                    overlays[chunk] = overlay = NewOverlay();
                }
                overlay.Renderer.enabled = positions.Count > 0;
                overlay.Mesh.Clear();
                if (positions.Count == 0) continue;
                var triangles = new int[positions.Count];
                for (int i = 0; i < triangles.Length; i++) triangles[i] = i;
                overlay.Mesh.vertices = Convert.ToUnity(positions);
                overlay.Mesh.normals = Convert.ToUnity(normals);
                overlay.Mesh.uv = Convert.ToUnity(uvs);
                overlay.Mesh.triangles = triangles;
                overlay.Uvs = uvs;
                if (Flat) overlay.Mesh.colors = FlatColors(uvs);
                overlay.Mesh.RecalculateBounds();
                overlay.Middle = overlay.Mesh.bounds.center;
            }
            Surface.DirtyChunks.Clear();
        }

        /// Flat paint has its colours baked in, so it needs telling when the time of day changes them.
        public void Recolor()
        {
            foreach (var overlay in overlays.Values)
                if (overlay.Renderer.enabled) overlay.Mesh.colors = FlatColors(overlay.Uvs);
        }

        static Color[] FlatColors(List<N.Vector2> uvs)
        {
            var result = new Color[uvs.Count];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = LivePalette.Color(Array.IndexOf(Palette.Slots, (byte)uvs[i].X));
                result[i].a = uvs[i].Y == PaintSurface.FeatherId ? 0 : 1;
            }
            return result;
        }

        Overlay NewOverlay()
        {
            var go = new GameObject(ObjectName);
            // On the thing itself where it has an object, so the paint moves, hides and goes away with it.
            go.transform.SetParent(Holder != null ? Holder.transform : Source.transform, false);
            go.layer = Flat ? PaintCamera.Layer : Source != null ? Source.gameObject.layer : 0;
            var paintMesh = new Mesh { indexFormat = IndexFormat.UInt32 };
            go.AddComponent<MeshFilter>().sharedMesh = paintMesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = Material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            var overlay = new Overlay { Mesh = paintMesh, Renderer = renderer };
            if (Source != null)
            {
                Source.GetPropertyBlock(block ??= new MaterialPropertyBlock());
                renderer.SetPropertyBlock(block);
            }
            return overlay;
        }

        /// For the ground. With distance the game melts it into a rougher shape, metres off on a hillside, which would
        /// cover parts of the paint. So far paint is shrunk towards the camera: it looks the same from there, but
        /// is in front. Near paint stays put, or it would creep over things that stand on it.
        public void Pull(Vector3 camera)
        {
            if (overlays.Count == 0) return;
            var from = camera - Holder.transform.position;
            foreach (var overlay in overlays.Values)
            {
                float distance = (overlay.Middle - from).magnitude;
                // Moving the camera by this little shifts the paint by a fraction of a pixel.
                if ((from - overlay.SeenFrom).sqrMagnitude < distance * distance * 1e-5f) continue;
                overlay.SeenFrom = from;
                float shrink = Mathf.Max(0, distance - PullStart) * PullShare / distance;
                overlay.Renderer.transform.localPosition = from * shrink;
                overlay.Renderer.transform.localScale = Vector3.one * (1 - shrink);
            }
        }

        /// Moving things: every frame, after the game has written where they are drawn.
        /// The block also carries the outline id offset, so paint edges on objects get no outline of their own.
        public void Follow()
        {
            if (!Moves || overlays.Count == 0 || Source == null) return;
            Source.GetPropertyBlock(block);
            foreach (var overlay in overlays.Values) overlay.Renderer.SetPropertyBlock(block);
        }

        public void Remove()
        {
            foreach (var overlay in overlays.Values)
            {
                if (overlay.Renderer != null) UnityEngine.Object.Destroy(overlay.Renderer.gameObject);
                UnityEngine.Object.Destroy(overlay.Mesh); // meshes outlive their objects unless destroyed too
            }
            overlays.Clear();
            if (Holder != null) UnityEngine.Object.Destroy(Holder);
            drawn = false;
        }
    }
}
