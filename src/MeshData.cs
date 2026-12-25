using System;
using System.Collections.Generic;
using System.Numerics;

namespace MFLColoring
{
    /// A read-only copy of a game mesh with a small search tree, so rays and brush stamps only look at nearby
    /// triangles. No Unity types, so it can be tested outside the game.
    public sealed class MeshData
    {
        const int Branch = 8;

        public readonly Vector3[] Positions, Normals;
        public readonly float[] SurfaceIds; // the game outlines the border between different ids
        public readonly int[] Indices;
        // Bounds of every 8 triangles in mesh order, then of every 8 of those, and so on up to one box.
        // Meshes store neighbours close together, so this needs no sorting.
        readonly List<(Vector3 Min, Vector3 Max)[]> levels = new();

        public int TriangleCount => Indices.Length / 3;

        public MeshData(Vector3[] positions, Vector3[] normals, float[] surfaceIds, int[] indices)
        {
            if (normals.Length != positions.Length || surfaceIds.Length != positions.Length) throw new ArgumentException("needs a normal and an id for every point");
            Positions = positions;
            Normals = normals;
            SurfaceIds = surfaceIds;
            Indices = indices;

            var boxes = new (Vector3 Min, Vector3 Max)[TriangleCount];
            for (int t = 0; t < boxes.Length; t++)
            {
                Vector3 a = positions[indices[t * 3]], b = positions[indices[t * 3 + 1]], c = positions[indices[t * 3 + 2]];
                boxes[t] = (Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
            }
            do
            {
                var parents = new (Vector3 Min, Vector3 Max)[(boxes.Length + Branch - 1) / Branch];
                for (int i = 0; i < boxes.Length; i++)
                {
                    ref var p = ref parents[i / Branch];
                    p = i % Branch == 0 ? boxes[i] : (Vector3.Min(p.Min, boxes[i].Min), Vector3.Max(p.Max, boxes[i].Max));
                }
                levels.Add(parents);
                boxes = parents;
            } while (boxes.Length > 1);
        }

        /// Nearest front-facing triangle along the ray, or -1. Distance is in units of dir's length.
        /// Unity winds front faces clockwise; mirrored objects (negative scale) turn that around.
        public int Raycast(Vector3 origin, Vector3 dir, bool mirrored, ref float distance)
        {
            int hit = -1;
            var inverse = new Vector3(1 / dir.X, 1 / dir.Y, 1 / dir.Z);
            float best = distance;
            void Visit(int level, int index)
            {
                var (min, max) = levels[level][index];
                Vector3 t1 = (min - origin) * inverse, t2 = (max - origin) * inverse;
                Vector3 lo = Vector3.Min(t1, t2), hi = Vector3.Max(t1, t2);
                float near = MathF.Max(MathF.Max(lo.X, lo.Y), MathF.Max(lo.Z, 0)), far = MathF.Min(hi.X, MathF.Min(hi.Y, hi.Z));
                if (near > far * 1.0001f + 1e-5f || near > best) return; // slack keeps flat boxes hittable
                int end = Math.Min((index + 1) * Branch, level == 0 ? TriangleCount : levels[level - 1].Length);
                for (int i = index * Branch; i < end; i++)
                {
                    if (level > 0) { Visit(level - 1, i); continue; }
                    float t = Hit(i, origin, dir, mirrored);
                    if (t < best) { best = t; hit = i; }
                }
            }
            if (TriangleCount > 0) Visit(levels.Count - 1, 0);
            distance = best;
            return hit;
        }

        float Hit(int triangle, Vector3 origin, Vector3 dir, bool mirrored)
        {
            var a = Positions[Indices[triangle * 3]];
            Vector3 e1 = Positions[Indices[triangle * 3 + 1]] - a, e2 = Positions[Indices[triangle * 3 + 2]] - a;
            var p = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, p);
            if (mirrored ? det >= 0 : det <= 0) return float.PositiveInfinity; // back face or edge-on
            var s = origin - a;
            float u = Vector3.Dot(s, p) / det;
            if (!(u >= 0 && u <= 1)) return float.PositiveInfinity;
            var q = Vector3.Cross(s, e1);
            float v = Vector3.Dot(dir, q) / det;
            if (!(v >= 0 && u + v <= 1)) return float.PositiveInfinity;
            float t = Vector3.Dot(e2, q) / det;
            return t > 0 ? t : float.PositiveInfinity;
        }

        /// Triangles whose bounds touch the box.
        public void Near(Vector3 low, Vector3 high, List<int> found)
        {
            void Visit(int level, int index)
            {
                var (min, max) = levels[level][index];
                if (min.X > high.X || min.Y > high.Y || min.Z > high.Z || max.X < low.X || max.Y < low.Y || max.Z < low.Z) return;
                int end = Math.Min((index + 1) * Branch, level == 0 ? TriangleCount : levels[level - 1].Length);
                for (int i = index * Branch; i < end; i++)
                    if (level > 0) Visit(level - 1, i);
                    else found.Add(i);
            }
            if (TriangleCount > 0) Visit(levels.Count - 1, 0);
        }
    }
}
