using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;

namespace MFLColoring
{
    /// Paint on disk: a list of named surfaces, compressed.
    public static class PaintFile
    {
        const int Magic = 0x324C464D; // "MFL2"

        public sealed class Entry
        {
            public double X, Y, Z; // where the surface sits in the world, for ground that has no object of its own
            public List<PaintSurface.Cell> Cells;
        }

        /// Null when the file is missing. Throws InvalidDataException if it is not a paint file.
        public static Dictionary<string, Entry> Load(string file)
        {
            if (!File.Exists(file)) return null;
            using var reader = new BinaryReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress));
            if (reader.ReadInt32() != Magic) throw new InvalidDataException("not a paint file");
            var paint = new Dictionary<string, Entry>();
            for (int n = reader.ReadInt32(); n > 0; n--)
            {
                string key = reader.ReadString();
                var entry = new Entry { X = reader.ReadDouble(), Y = reader.ReadDouble(), Z = reader.ReadDouble(), Cells = new() };
                for (int c = reader.ReadInt32(); c > 0; c--)
                {
                    var cell = new PaintSurface.Cell
                    {
                        Triangle = reader.ReadInt32(), Divisions = reader.ReadByte(), SurfaceId = reader.ReadSingle(),
                        A = Vector(reader), B = Vector(reader), C = Vector(reader),
                        NormalA = Vector(reader), NormalB = Vector(reader), NormalC = Vector(reader),
                    };
                    int points = (cell.Divisions + 1) * (cell.Divisions + 2) / 2;
                    cell.Colors = reader.ReadBytes(points);
                    cell.Edges = reader.ReadBytes(points);
                    if (cell.Divisions == 0 || cell.Edges.Length != points || cell.Colors.Any(v => v > Palette.Count)) throw new InvalidDataException("damaged paint file");
                    entry.Cells.Add(cell);
                }
                paint[key] = entry;
            }
            return paint;
        }

        /// Writes only what is painted. When nothing is, deletes the file or, with keepEmpty, writes one that says so.
        public static void Save(string file, Dictionary<string, Entry> paint, bool keepEmpty = false)
        {
            var kept = paint.Select(p => (p.Key, p.Value, Cells: p.Value.Cells.Where(c => !c.IsBare).ToList())).Where(p => p.Cells.Count > 0).ToList();
            if (kept.Count == 0 && !keepEmpty)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string temp = file + ".tmp"; // written aside first, so a crash cannot leave half a file
            using (var writer = new BinaryWriter(new GZipStream(File.Create(temp), CompressionLevel.Fastest)))
            {
                writer.Write(Magic);
                writer.Write(kept.Count);
                foreach (var (key, entry, cells) in kept)
                {
                    writer.Write(key);
                    writer.Write(entry.X); writer.Write(entry.Y); writer.Write(entry.Z);
                    writer.Write(cells.Count);
                    foreach (var c in cells)
                    {
                        writer.Write(c.Triangle); writer.Write((byte)c.Divisions); writer.Write(c.SurfaceId);
                        foreach (var v in new[] { c.A, c.B, c.C, c.NormalA, c.NormalB, c.NormalC })
                        {
                            writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z);
                        }
                        writer.Write(c.Colors);
                        writer.Write(c.Edges);
                    }
                }
            }
            File.Move(temp, file, true);
        }

        static Vector3 Vector(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    }

    /// The game's 32 part colours, numbered 1-32 as paint; 0 is bare.
    public static class Palette
    {
        public const int Count = 32;
        public const int FirstPartColor = 80; // where the editor's colours sit in the game's 256-entry palette

        /// Paint uses palette entries of its own, which nothing in the game draws with, so it can keep its colour
        /// when Colouring-in mode turns the rest of the palette white.
        public static readonly byte[] Slots = new byte[] { 0 }
            .Concat(Enumerable.Range(178, 16)).Concat(Enumerable.Range(195, 5)).Concat(Enumerable.Range(201, 11)).Select(i => (byte)i).ToArray();

        static IEnumerable<int> Concat(this byte[] first, IEnumerable<int> second) => first.Select(b => (int)b).Concat(second);
    }
}
