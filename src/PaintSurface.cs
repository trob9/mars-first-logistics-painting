using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MFLColoring
{
    /// The paint on one object, in that object's own space. No Unity types, so it can be tested outside the game.
    ///
    /// The game's shaders have no paintable texture: each vertex carries a palette number (uv.x) and an outline
    /// surface id (uv.y). So paint is geometry drawn a hair above the real surface. Each painted triangle of the
    /// object holds a grid of points, and each point knows its colour and how far it is from the edge of that
    /// colour. The edge is then drawn between points where it really falls, which keeps strokes smooth without
    /// needing a fine grid.
    public sealed class PaintSurface
    {
        public const int MaxDivisions = 100;
        public const float FeatherId = -1; // in place of an outline id: the outer rim of a soft edge

        public sealed class Cell
        {
            public int Triangle, Divisions;
            public Vector3 A, B, C, NormalA, NormalB, NormalC; // kept so paint can be drawn before its object's mesh is read
            public float SurfaceId;
            public byte[] Colors, Edges; // per point: colour (0 = bare) and distance to its edge, 255 = one step or more

            internal List<Vector3> OutPositions, OutNormals; // built triangles; null when out of date
            internal List<Vector2> OutUvs;

            public bool IsBare => Array.TrueForAll(Colors, c => c == 0);
        }

        /// What a stroke changed: each cell's points as they were before. Applying it swaps them back, so the
        /// same object serves as undo and then as redo.
        public sealed class Stroke
        {
            readonly Dictionary<(PaintSurface Surface, Cell Cell), (byte[] Colors, byte[] Edges)> before = new();
            public bool IsEmpty => before.Count == 0;
            public IEnumerable<PaintSurface> Surfaces => before.Keys.Select(k => k.Surface).Distinct();

            internal void Remember(PaintSurface surface, Cell cell)
            {
                if (!before.TryAdd((surface, cell), (cell.Colors, cell.Edges))) return;
                // The stroke works on arrays of its own: a save on another thread may be reading the old ones.
                cell.Colors = (byte[])cell.Colors.Clone();
                cell.Edges = (byte[])cell.Edges.Clone();
            }

            public void Swap()
            {
                foreach (var (surface, cell) in before.Keys.ToList())
                {
                    var old = before[(surface, cell)];
                    before[(surface, cell)] = (cell.Colors, cell.Edges);
                    (cell.Colors, cell.Edges) = old;
                    surface.Changed(cell);
                }
            }
        }

        /// A round brush in world space. View is the way the player looks; surfaces facing away stay clean.
        public struct Brush
        {
            public Vector3 Center, View;
            public float Radius;
            public byte Color;
        }

        float chunkSize = 1, lift, overlap, feather;
        bool inkEdges;
        readonly Dictionary<int, Cell> cells = new();
        readonly Dictionary<(int, int, int), List<Cell>> chunks = new();
        readonly List<int> found = new();

        public IReadOnlyCollection<Cell> Cells => cells.Values;
        public readonly HashSet<(int, int, int)> DirtyChunks = new();
        public IEnumerable<(int, int, int)> Chunks => chunks.Keys;
        public bool IsBare => cells.Values.All(c => c.IsBare);

        public PaintSurface() { }

        public PaintSurface(float chunkSize, float lift, bool inkEdges = false, float overlap = 0.02f, float feather = 0) =>
            Configure(chunkSize, lift, inkEdges, overlap, feather);

        /// Paint read from a file gets its settings once the thing it is on turns up.
        /// chunkSize splits big surfaces into separate meshes so a stroke only rebuilds nearby ones.
        /// Both lengths are in the object's own units. overlap, in steps of the grid, makes neighbouring triangles
        /// share a sliver; otherwise single pixels fall between them where their corners don't line up.
        /// inkEdges outlines every patch of colour, for things whose mesh holds no outline ids (the ground keeps its
        /// height there). Otherwise paint takes the ids of what it covers and only shows the object's own lines.
        /// feather is the width of a rim that fades out, for shaders that can fade; 0 for none.
        public void Configure(float chunkSize, float lift, bool inkEdges = false, float overlap = 0.02f, float feather = 0)
        {
            if ((this.chunkSize, this.lift, this.inkEdges, this.overlap, this.feather) == (chunkSize, lift, inkEdges, overlap, feather)) return;
            this.feather = feather;
            this.inkEdges = inkEdges;
            this.overlap = overlap;
            this.chunkSize = chunkSize;
            this.lift = lift;
            chunks.Clear();
            DirtyChunks.Clear();
            foreach (var cell in cells.Values.ToList()) Add(cell);
        }

        public void Add(Cell cell)
        {
            cells[cell.Triangle] = cell;
            var chunk = ChunkOf(cell);
            if (!chunks.TryGetValue(chunk, out var list)) chunks[chunk] = list = new List<Cell>();
            list.Add(cell);
            Changed(cell);
        }

        (int, int, int) ChunkOf(Cell cell)
        {
            var m = (cell.A + cell.B + cell.C) / (3 * chunkSize);
            return ((int)MathF.Floor(m.X), (int)MathF.Floor(m.Y), (int)MathF.Floor(m.Z));
        }

        void Changed(Cell cell)
        {
            cell.OutPositions = null;
            DirtyChunks.Add(ChunkOf(cell));
        }

        /// Shares the point arrays, which are replaced rather than changed once a stroke touches them.
        public static Cell Copy(Cell c) => new()
        {
            Triangle = c.Triangle, Divisions = c.Divisions, SurfaceId = c.SurfaceId, A = c.A, B = c.B, C = c.C,
            NormalA = c.NormalA, NormalB = c.NormalB, NormalC = c.NormalC, Colors = c.Colors, Edges = c.Edges,
        };

        static int PointCount(int n) => (n + 1) * (n + 2) / 2;
        static int Point(int n, int i, int j) => j * (n + 1) - j * (j - 1) / 2 + i;

        /// Paint every point within reach. spacing is the wanted distance between points, in world units.
        public bool Stamp(MeshData mesh, Matrix4x4 toWorld, in Brush brush, float spacing, Stroke stroke)
        {
            if (!Matrix4x4.Invert(toWorld, out var toLocal)) return false;
            bool mirrored = toWorld.GetDeterminant() < 0;
            // The box around the brush, carried into the object's space.
            float reach = brush.Radius + spacing;
            var center = Vector3.Transform(brush.Center, toLocal);
            var extent = Vector3.Abs(new Vector3(toLocal.M11, toLocal.M12, toLocal.M13)) * reach
                + Vector3.Abs(new Vector3(toLocal.M21, toLocal.M22, toLocal.M23)) * reach
                + Vector3.Abs(new Vector3(toLocal.M31, toLocal.M32, toLocal.M33)) * reach;
            found.Clear();
            mesh.Near(center - extent, center + extent, found);

            bool changed = false;
            foreach (int t in found)
            {
                int ia = mesh.Indices[t * 3], ib = mesh.Indices[t * 3 + 1], ic = mesh.Indices[t * 3 + 2];
                Vector3 a = Vector3.Transform(mesh.Positions[ia], toWorld), b = Vector3.Transform(mesh.Positions[ib], toWorld), c = Vector3.Transform(mesh.Positions[ic], toWorld);
                var face = Vector3.Cross(b - a, c - a);
                float area = face.Length();
                if (area < 1e-10f) continue;
                float facing = Vector3.Dot(face, brush.View);
                if (mirrored ? facing <= 0 : facing >= 0) continue;
                if (MathF.Abs(Vector3.Dot(brush.Center - a, face)) > reach * area) continue;

                cells.TryGetValue(t, out var cell);
                float longest = MathF.Sqrt(MathF.Max(Vector3.DistanceSquared(a, b), MathF.Max(Vector3.DistanceSquared(b, c), Vector3.DistanceSquared(c, a))));
                int n = cell?.Divisions ?? Math.Clamp((int)MathF.Ceiling(longest / spacing), 1, MaxDivisions);
                float step = longest / n;
                Vector3 du = (b - a) / n, dv = (c - a) / n;
                bool remembered = false;
                for (int j = 0, p = 0; j <= n; j++)
                {
                    var at = a + dv * j;
                    for (int i = 0; i <= n - j; i++, p++, at += du)
                    {
                        float dSq = Vector3.DistanceSquared(at, brush.Center);
                        if (dSq >= (brush.Radius + step) * (brush.Radius + step)) continue;
                        if (cell == null)
                        {
                            if (brush.Color == 0) goto nextTriangle; // nothing here to erase
                            cell = new Cell
                            {
                                Triangle = t, Divisions = n, SurfaceId = mesh.SurfaceIds[ia],
                                A = mesh.Positions[ia], B = mesh.Positions[ib], C = mesh.Positions[ic],
                                NormalA = mesh.Normals[ia], NormalB = mesh.Normals[ib], NormalC = mesh.Normals[ic],
                                Colors = new byte[PointCount(n)], Edges = new byte[PointCount(n)],
                            };
                            Array.Fill(cell.Edges, (byte)255);
                            Add(cell);
                        }
                        // Steps inside the brush's rim; negative is outside.
                        float inside = (brush.Radius - MathF.Sqrt(dSq)) / step;
                        byte color = cell.Colors[p], edge = cell.Edges[p], amount = (byte)(MathF.Min(1, MathF.Abs(inside)) * 255);
                        if (inside >= 0) edge = color == brush.Color ? Math.Max(edge, amount) : amount;
                        else if (color != brush.Color) edge = Math.Min(edge, amount);
                        if (inside >= 0) color = brush.Color;
                        if (color == cell.Colors[p] && edge == cell.Edges[p]) continue;
                        if (!remembered) stroke.Remember(this, cell);
                        remembered = true;
                        cell.Colors[p] = color;
                        cell.Edges[p] = edge;
                    }
                }
                if (remembered)
                {
                    Changed(cell);
                    changed = true;
                }
                nextTriangle:;
            }
            return changed;
        }

        /// The colour at a point on the given triangle, in the object's space; 0 = bare.
        public byte ColorAt(int triangle, Vector3 point)
        {
            if (!cells.TryGetValue(triangle, out var cell)) return 0;
            Vector3 u = cell.B - cell.A, v = cell.C - cell.A, w = point - cell.A;
            float uu = Vector3.Dot(u, u), uv = Vector3.Dot(u, v), vv = Vector3.Dot(v, v), wu = Vector3.Dot(w, u), wv = Vector3.Dot(w, v);
            float det = uu * vv - uv * uv;
            int n = cell.Divisions;
            int j = Math.Clamp((int)MathF.Round((uu * wv - uv * wu) / det * n), 0, n);
            int i = Math.Clamp((int)MathF.Round((vv * wu - uv * wv) / det * n), 0, n - j);
            return cell.Colors[Point(n, i, j)];
        }

        public void Clear(Stroke stroke)
        {
            foreach (var cell in cells.Values)
            {
                if (cell.IsBare) continue;
                stroke.Remember(this, cell);
                cell.Colors = new byte[cell.Colors.Length];
                Array.Fill(cell.Edges = new byte[cell.Colors.Length], (byte)255);
                Changed(cell);
            }
        }

        /// One chunk's painted triangles, three vertices each, ready to become a mesh.
        /// paletteSlots maps a paint colour to the palette number the shader should use.
        public void BuildChunk((int, int, int) chunk, byte[] paletteSlots, List<Vector3> positions, List<Vector3> normals, List<Vector2> uvs)
        {
            foreach (var cell in chunks[chunk])
            {
                if (cell.OutPositions == null) Build(cell, paletteSlots);
                positions.AddRange(cell.OutPositions);
                normals.AddRange(cell.OutNormals);
                uvs.AddRange(cell.OutUvs);
            }
        }

        void Build(Cell cell, byte[] slots)
        {
            var positions = cell.OutPositions = new List<Vector3>();
            var normals = cell.OutNormals = new List<Vector3>();
            var uvs = cell.OutUvs = new List<Vector2>();
            int n = cell.Divisions;
            byte[] colors = cell.Colors, edges = cell.Edges;

            void Emit(byte color, Vector2 at)
            {
                at /= n;
                var normal = cell.NormalA + (cell.NormalB - cell.NormalA) * at.X + (cell.NormalC - cell.NormalA) * at.Y;
                normal = normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : cell.NormalA;
                positions.Add(cell.A + (cell.B - cell.A) * at.X + (cell.C - cell.A) * at.Y + normal * lift);
                normals.Add(normal);
                uvs.Add(new Vector2(slots[color], inkEdges ? color : cell.SurfaceId));
            }
            void Triangle(byte color, Vector2 a, Vector2 b, Vector2 c)
            {
                if (color == 0) return;
                var middle = (a + b + c) / 3;
                Vector2 Out(Vector2 p) => p == middle ? p : p + Vector2.Normalize(p - middle) * overlap;
                Emit(color, Out(a)); Emit(color, Out(b)); Emit(color, Out(c));
            }
            // A strip along the edge from a to b, on the side away from the given point of the paint.
            void Fade(byte color, Vector2 a, Vector2 b, Vector2 paint)
            {
                if (feather == 0 || color == 0) return;
                Vector3 At(Vector2 p) => cell.A + (cell.B - cell.A) * p.X / n + (cell.C - cell.A) * p.Y / n;
                Vector3 pa = At(a), pb = At(b), along = pb - pa, outward = pa - At(paint);
                if (along.LengthSquared() == 0) return;
                outward -= along * (Vector3.Dot(outward, along) / along.LengthSquared());
                if (outward.LengthSquared() == 0) return; // the paint has no width here
                outward = Vector3.Normalize(outward) * feather;
                foreach (var (p, rim) in new[] { (pa, false), (pb, false), (pb, true), (pa, false), (pb, true), (pa, true) })
                {
                    positions.Add(rim ? p + outward : p);
                    normals.Add(cell.NormalA);
                    uvs.Add(new Vector2(slots[color], rim ? FeatherId : 0));
                }
            }

            if (Array.TrueForAll(colors, c => c == colors[0])) // whole triangle one colour: no need for the grid
            {
                Triangle(colors[0], Vector2.Zero, new Vector2(n, 0), new Vector2(0, n));
                return;
            }

            for (int j = 0; j < n; j++)
            {
                // A row is a strip of triangles alternately pointing up and down. Runs of one colour merge into one shape.
                int count = 2 * (n - j) - 1, runStart = 0;
                byte runColor = 0;
                void EndRun(int end)
                {
                    if (runColor == 0 || end == runStart) return;
                    // First and last points of the run along the strip's near and far sides.
                    Vector2 near0 = new((runStart + 1) / 2, j), near1 = new((end - 1) / 2 + 1, j);
                    Vector2 far0 = new(runStart / 2, j + 1), far1 = new(end / 2, j + 1);
                    if (near1.X > near0.X) Triangle(runColor, near0, near1, far0);
                    if (far1.X > far0.X) Triangle(runColor, near1, far1, far0);
                }
                for (int k = 0; k < count; k++)
                {
                    int i = k / 2;
                    (int X, int Y) a, b, c;
                    if (k % 2 == 0) { a = (i, j); b = (i + 1, j); c = (i, j + 1); }
                    else { a = (i + 1, j); b = (i + 1, j + 1); c = (i, j + 1); }
                    int pa = Point(n, a.X, a.Y), pb = Point(n, b.X, b.Y), pc = Point(n, c.X, c.Y);
                    byte ca = colors[pa], cb = colors[pb], cc = colors[pc];
                    bool single = ca == cb && cb == cc;
                    if (!single || ca != runColor)
                    {
                        EndRun(k);
                        runStart = k;
                        runColor = single ? ca : (byte)0;
                    }
                    if (single) continue;
                    runStart = k + 1;

                    Vector2 va = new(a.X, a.Y), vb = new(b.X, b.Y), vc = new(c.X, c.Y);
                    Vector2 Between(Vector2 p, int ip, Vector2 q, int iq)
                    {
                        float sum = edges[ip] + edges[iq];
                        return Vector2.Lerp(p, q, sum > 0 ? edges[ip] / sum : 0.5f);
                    }
                    // Turn so that the odd corner out comes first, keeping the winding.
                    if (ca == cc && cb != cc) { (va, vb, vc) = (vb, vc, va); (pa, pb, pc) = (pb, pc, pa); (ca, cb, cc) = (cb, cc, ca); }
                    else if (ca == cb) { (va, vb, vc) = (vc, va, vb); (pa, pb, pc) = (pc, pa, pb); (ca, cb, cc) = (cc, ca, cb); }
                    Vector2 ab = Between(va, pa, vb, pb), ac = Between(va, pa, vc, pc);
                    if (cb == cc)
                    {
                        Triangle(ca, va, ab, ac);
                        Triangle(cb, ab, vb, vc);
                        Triangle(cb, ab, vc, ac);
                        Fade(ca, ab, ac, va);
                        Fade(cb, ab, ac, vb);
                    }
                    else
                    {
                        Vector2 bc = Between(vb, pb, vc, pc), middle = (ab + bc + ac) / 3;
                        Triangle(ca, va, ab, middle); Triangle(ca, va, middle, ac);
                        Triangle(cb, vb, bc, middle); Triangle(cb, vb, middle, ab);
                        Triangle(cc, vc, ac, middle); Triangle(cc, vc, middle, bc);
                        Fade(ca, ab, middle, va); Fade(ca, middle, ac, va);
                        Fade(cb, bc, middle, vb); Fade(cb, middle, ab, vb);
                        Fade(cc, ac, middle, vc); Fade(cc, middle, bc, vc);
                    }
                }
                EndRun(count);
            }
        }
    }
}
