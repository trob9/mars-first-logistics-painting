using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using MFLColoring;

int failures = 0;
void Check(string name, bool ok) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + name); if (!ok) failures++; }

// A 1m square facing -Z, clockwise from the front as Unity winds it, with a copy facing away just behind it.
var verts = new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0),
                    new Vector3(0, 0, .01f), new Vector3(0, 1, .01f), new Vector3(1, 1, .01f), new Vector3(1, 0, .01f) };
var plate = new MeshData(verts, verts.Select(v => v.Z == 0 ? -Vector3.UnitZ : Vector3.UnitZ).ToArray(),
    verts.Select(v => v.Z == 0 ? 17f : 18f).ToArray(), new[] { 0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6 });
var fwd = Vector3.UnitZ;
float Cast(MeshData m, Vector3 o, Vector3 d, bool mirrored = false) { float t = float.PositiveInfinity; m.Raycast(o, d, mirrored, ref t); return t; }

Check("ray hits front face", MathF.Abs(Cast(plate, new(.5f, .4f, -2), fwd) - 2) < 1e-4f);
Check("ray from behind hits back plate", MathF.Abs(Cast(plate, new(.5f, .4f, 2), -fwd) - 1.99f) < 1e-4f);
Check("ray misses", float.IsInfinity(Cast(plate, new(1.5f, .4f, -2), fwd)));
Check("mirrored objects hit the other winding", MathF.Abs(Cast(plate, new(.5f, .4f, -2), fwd, true) - 2.01f) < 1e-4f);

const float Spacing = .05f;
PaintSurface NewSurface() => new(1000, 0, overlap: 0);
bool Stamp(PaintSurface s, PaintSurface.Stroke k, float x, float y, float r, byte c, MeshData m = null, Matrix4x4? w = null) =>
    s.Stamp(m ?? plate, w ?? Matrix4x4.Identity, new PaintSurface.Brush { Center = new(x, y, 0), View = fwd, Radius = r, Color = c }, Spacing, k);
(List<Vector3> P, List<Vector3> N, List<Vector2> U) Build(PaintSurface s)
{
    var r = (new List<Vector3>(), new List<Vector3>(), new List<Vector2>());
    foreach (var c in s.Chunks) s.BuildChunk(c, Palette.Slots, r.Item1, r.Item2, r.Item3);
    return r;
}
// Area per colour, counting each triangle's sign so a flipped or overlapping one shows up.
double Area(PaintSurface s, byte color)
{
    var (p, _, u) = Build(s);
    double sum = 0;
    for (int i = 0; i < p.Count; i += 3) if (u[i].X == Palette.Slots[color]) sum -= Vector3.Cross(p[i + 1] - p[i], p[i + 2] - p[i]).Z / 2;
    return sum;
}

var s = NewSurface(); var k = new PaintSurface.Stroke();
Check("stamp paints", Stamp(s, k, .5f, .5f, .2f, 5));
Check("same stamp again changes nothing", !Stamp(s, k, .5f, .5f, .2f, 5));
var built = Build(s);
Check("only the facing side is painted, with palette slot and outline id", built.U.Count > 0 && built.U.All(u => u == new Vector2(Palette.Slots[5], 17)));
Check($"disc area is right ({Area(s, 5):F4} vs {Math.PI * .04:F4})", Math.Abs(Area(s, 5) / (Math.PI * .04) - 1) < .02);
var rim = built.P.Select(v => (v - new Vector3(.5f, .5f, 0)).Length()).ToList();
Check($"nothing pokes past the brush (max {rim.Max():F4})", rim.Max() < .2f + Spacing * .1f);
var soft = new PaintSurface(1000, 0, overlap: 0, feather: .01f);
Stamp(soft, new(), .5f, .5f, .2f, 5);
var softBuilt = Build(soft);
var faded = Enumerable.Range(0, softBuilt.P.Count).Where(i => softBuilt.U[i].Y == PaintSurface.FeatherId).Select(i => (softBuilt.P[i] - new Vector3(.5f, .5f, 0)).Length()).ToList();
Check($"a soft edge fades outwards ({faded.Min():F4} to {faded.Max():F4})", faded.Count > 0 && faded.Min() > .2f && faded.Max() < .213f);
Stamp(soft, new(), .45f, .5f, .2f, 5); Stamp(soft, new(), .5f, .55f, .1f, 9); Stamp(soft, new(), .5f, .5f, .05f, 0);
for (int i = 0; i < 40; i++) Stamp(soft, new(), i / 40f, (i * 7 % 40) / 40f, .1f + i % 3 * .05f, (byte)(i % 5));
Check("soft edges never make broken points", Build(soft).P.All(v => float.IsFinite(v.X + v.Y + v.Z)));
bool Painted(PaintSurface surface, float x, float y, byte c)
{
    var (p, _, u) = Build(surface);
    var at = new Vector3(x, y, 0);
    for (int i = 0; i < p.Count; i += 3)
    {
        if (u[i].X != Palette.Slots[c]) continue;
        float d1 = Vector3.Cross(p[i + 1] - p[i], at - p[i]).Z, d2 = Vector3.Cross(p[i + 2] - p[i + 1], at - p[i + 1]).Z, d3 = Vector3.Cross(p[i] - p[i + 2], at - p[i + 2]).Z;
        if (d1 <= 1e-7f && d2 <= 1e-7f && d3 <= 1e-7f) return true;
    }
    return false;
}
Check("edge is smooth all the way round", Enumerable.Range(0, 90).All(i =>
{
    var d = new Vector2(MathF.Cos(i * MathF.PI / 45), MathF.Sin(i * MathF.PI / 45));
    return Painted(s, .5f + d.X * .193f, .5f + d.Y * .193f, 5) && !Painted(s, .5f + d.X * .206f, .5f + d.Y * .206f, 5);
}));

double red = Area(s, 5);
var over = new PaintSurface.Stroke();
Stamp(s, over, .6f, .5f, .2f, 9);
double lens = 2 * .04 * Math.Acos(.25) - .05 * Math.Sqrt(.16 - .01);
Check($"painting over leaves no gap or overlap ({Area(s, 5):F4} + {Area(s, 9):F4})", Math.Abs(Area(s, 5) - (red - lens)) < .003 && Math.Abs(Area(s, 5) + Area(s, 9) - (2 * Math.PI * .04 - lens)) < .003);
Check("pick up a colour", s.ColorAt(0, new(.6f, .65f, 0)) == 9 && s.ColorAt(1, new(.38f, .3f + .1f, 0)) == 5 && s.ColorAt(0, new(.05f, .95f, 0)) == 0);
var third = new PaintSurface.Stroke();
Stamp(s, third, .55f, .6f, .12f, 3);
double total = Area(s, 3) + Area(s, 5) + Area(s, 9);
Check($"three colours meet without gaps ({total:F4})", Math.Abs(total - (2 * Math.PI * .04 - lens)) < .003);
third.Swap(); over.Swap();
Check("undo restores the first stroke exactly", Math.Abs(Area(s, 5) - red) < 1e-6 && Area(s, 9) == 0 && Area(s, 3) == 0);
over.Swap();
Check("redo brings the second back", Area(s, 9) > .1);
over.Swap(); k.Swap();
Check("undo to bare", s.IsBare && Build(s).P.Count == 0);
k.Swap();
var erase = new PaintSurface.Stroke();
Stamp(s, erase, .5f, .5f, .1f, 0);
Check($"eraser cuts a clean hole ({red - Area(s, 5):F4})", Math.Abs(red - Area(s, 5) - Math.PI * .01) < .002);
var clear = new PaintSurface.Stroke(); s.Clear(clear);
Check("clear", s.IsBare); clear.Swap(); Check("clear can be undone", !s.IsBare);
var none = new PaintSurface.Stroke();
Check("erasing bare surface does nothing", !Stamp(NewSurface(), none, .5f, .5f, .2f, 0) && none.IsEmpty);

// The background save reads a snapshot while the player paints on.
var live = NewSurface(); Stamp(live, new(), .5f, .5f, .2f, 5);
var frozen = NewSurface(); foreach (var c in live.Cells.Select(PaintSurface.Copy).ToList()) frozen.Add(c);
double was = Area(frozen, 5);
var later = new PaintSurface.Stroke(); Stamp(live, later, .5f, .5f, .15f, 9); live.Clear(new());
var again = NewSurface(); foreach (var c in frozen.Cells.Select(PaintSurface.Copy).ToList()) again.Add(c);
Check("later strokes don't reach into a snapshot", Area(again, 5) == was && Area(again, 9) == 0);

// Paint from a file waits with stand-in settings; clearing and undoing meanwhile must survive the real ones.
var waiting = new PaintSurface(); foreach (var c in frozen.Cells.Select(PaintSurface.Copy).ToList()) waiting.Add(c);
var wiped = new PaintSurface.Stroke(); waiting.Clear(wiped);
waiting.Configure(.4f, .1f, true, 0); waiting.DirtyChunks.Clear(); wiped.Swap();
Check("undo reaches paint whose settings came later", waiting.DirtyChunks.Count > 0 && waiting.DirtyChunks.All(waiting.Chunks.Contains) && Math.Abs(Area(waiting, 5) - was) < 1e-6);
Check("the later settings are used", Build(waiting).P.All(v => MathF.Abs(v.Z + .1f) < 1e-5f) && Build(waiting).U.All(u => u.Y == 5));

var full = NewSurface(); Stamp(full, new(), .5f, .5f, 3, 7);
Check("a fully painted triangle costs one triangle", Build(full).P.Count == 6 && Math.Abs(Area(full, 7) - 1) < 1e-5);
var stripe = NewSurface(); var sk = new PaintSurface.Stroke();
for (float x = -.2f; x < 1.2f; x += .03f) Stamp(stripe, sk, x, .5f, .1f, 7);
Check($"a stroke across the join is even ({Area(stripe, 7):F4})", Math.Abs(Area(stripe, 7) - .2) < .004);
Check($"runs merge ({Build(stripe).P.Count / 3} triangles)", Build(stripe).P.Count / 3 < 420);

// The brush works in world units whatever the object's scale, including stretched and mirrored objects.
foreach (var (name, scale) in new[] { ("big", new Vector3(3, 3, 3)), ("stretched", new Vector3(2, 1, 1)), ("mirrored", new Vector3(-2, 2, 2)) })
{
    var o = NewSurface(); var m = Matrix4x4.CreateScale(scale);
    o.Stamp(plate, m, new PaintSurface.Brush { Center = Vector3.Transform(new(.5f, .5f, scale.X < 0 ? .01f : 0), m), View = fwd, Radius = .2f, Color = 1 }, Spacing, new());
    var (p, _, _) = Build(o);
    double area = 0;
    for (int i = 0; i < p.Count; i += 3) area += Vector3.Cross(Vector3.Transform(p[i + 1], m) - Vector3.Transform(p[i], m), Vector3.Transform(p[i + 2], m) - Vector3.Transform(p[i], m)).Length() / 2;
    Check($"{name} object gets the same size dab ({area:F4})", Math.Abs(area / (Math.PI * .04) - 1) < .03);
}

string dir = Path.Combine(Path.GetTempPath(), "mfl-paint-test-" + Guid.NewGuid());
string file = Path.Combine(dir, "a.paint");
Dictionary<string, PaintFile.Entry> One(PaintSurface surface) => new() { ["part"] = new() { X = -10020.6771240234, Y = 1, Z = 2, Cells = surface.Cells.ToList() }, ["bare"] = new() { Cells = new() } };
try
{
    Check("missing file loads as null", PaintFile.Load(file) == null);
    Stamp(s, new(), .6f, .5f, .2f, 9);
    PaintFile.Save(file, One(s));
    var back = PaintFile.Load(file);
    var copy = NewSurface(); foreach (var c in back["part"].Cells) copy.Add(c);
    Check("file round trip", back.Count == 1 && back["part"].X == -10020.6771240234 && Build(copy).P.SequenceEqual(Build(s).P) && Build(copy).U.SequenceEqual(Build(s).U));
    Check("no temp file left", Directory.GetFiles(dir).Length == 1);
    var bytes = File.ReadAllBytes(file); File.WriteAllBytes(file, bytes[..(bytes.Length / 2)]);
    bool threw = false; try { PaintFile.Load(file); } catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { threw = true; }
    Check("a cut-off file is refused, not half loaded", threw);
    PaintFile.Save(file, One(NewSurface()));
    Check("saving nothing removes the file", !File.Exists(file));
    PaintFile.Save(file, One(NewSurface()), true);
    Check("a wiped vehicle keeps an empty file", PaintFile.Load(file)?.Count == 0);
}
finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

Check("32 separate palette slots, clear of the game's own", Palette.Slots.Length == 33 && Palette.Slots.Skip(1).Distinct().Count() == 32 && !Palette.Slots.Contains((byte)194) && !Palette.Slots.Contains((byte)200));

// Speed on a mesh the size of one ground patch: 128 x 128 squares of 2 m.
const int G = 128;
var gp = new Vector3[(G + 1) * (G + 1)];
for (int z = 0; z <= G; z++) for (int x = 0; x <= G; x++) gp[z * (G + 1) + x] = new(x * 2, MathF.Sin(x * .2f) * 3, z * 2);
var gi = new List<int>();
for (int z = 0; z < G; z++) for (int x = 0; x < G; x++) { int i = z * (G + 1) + x; gi.AddRange(new[] { i, i + G + 1, i + G + 2, i, i + G + 2, i + 1 }); }
var sw = Stopwatch.StartNew();
var ground = new MeshData(gp, gp.Select(_ => Vector3.UnitY).ToArray(), new float[gp.Length], gi.ToArray());
double buildMs = sw.Elapsed.TotalMilliseconds;
sw.Restart(); int hits = 0;
for (int i = 0; i < 2000; i++) if (!float.IsInfinity(Cast(ground, new(10 + i * .1f, 40, 20), Vector3.Normalize(new(.2f, -1, .5f))))) hits++;
double rayUs = sw.Elapsed.TotalMilliseconds / 2;
Check("rays all hit the ground", hits == 2000);
var gs = new PaintSurface(32, .02f); var gk = new PaintSurface.Stroke();
sw.Restart(); double worst = 0;
for (int i = 0; i < 200; i++)
{
    double t0 = sw.Elapsed.TotalMilliseconds;
    gs.Stamp(ground, Matrix4x4.Identity, new() { Center = new(20 + i, MathF.Sin((20 + i) * .1f) * 3, 100), View = -Vector3.UnitY, Radius = 2, Color = 3 }, .15f, gk);
    foreach (var c in gs.DirtyChunks) gs.BuildChunk(c, Palette.Slots, new(), new(), new());
    gs.DirtyChunks.Clear();
    if (i > 20) worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - t0);
}
Console.WriteLine($"ground patch: read {buildMs:F1} ms, ray {rayUs:F1} us, 2 m brush step {sw.Elapsed.TotalMilliseconds / 200:F2} ms (worst {worst:F1}), 200 m stroke = {Build(gs).P.Count / 3} triangles");

Console.WriteLine(failures == 0 ? "all passed" : failures + " FAILED");
return failures;
