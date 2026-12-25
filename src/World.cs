using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BepInEx;
using UnityEngine;
using N = System.Numerics;

namespace MFLColoring
{
    /// Keeps all paint, and matches it up with the things that are in the game right now.
    ///
    /// The game constantly creates and removes rocks, stations and cargo around the player, and rebuilds the
    /// vehicle on every respawn. So each thing gets a name that stays the same, paint is kept by name, and twice
    /// a second this looks for things that have come or gone.
    sealed class World
    {
        const float Reach = 500; // metres; past this the ground is drawn as a rough far-away version
        const float SkyRadius = 5900; // just inside the camera's 6000 m limit
        const string Ground = "ground:", Sky = "sky";

        sealed class Painted
        {
            public PaintSurface Surface = new();
            public Vector3d Origin;
            public Painted() { }
            public Painted(IEnumerable<PaintSurface.Cell> cells) { foreach (var cell in cells) Surface.Add(cell); }
        }

        /// A game object that holds paintable things: a rock, a station, a crate, the vehicle.
        sealed class Owner
        {
            public int Id;
            public bool Seen;
            public List<Skin> Skins;
        }

        readonly struct Candidate
        {
            public readonly string Key;
            public readonly GameObject Object;
            public readonly Kind Kind;
            public Candidate(string key, GameObject go, Kind kind) { Key = key; Object = go; Kind = kind; }
        }

        public struct Hit
        {
            public Skin Skin;
            public int Triangle;
            public N.Vector3 Point, Normal;
            public float Distance;
        }

        static readonly string Folder = Path.Combine(Paths.BepInExRootPath, "colouring");

        readonly Game game;
        readonly Dictionary<string, Painted> world = new();
        Dictionary<string, Painted> vehicle = new();
        readonly Dictionary<string, Owner> owners = new();
        readonly List<Skin> ground = new();
        readonly Dictionary<int, MeshData> meshes = new();
        readonly Dictionary<int, Material> materials = new(); // the game's material -> ours; null = not paintable
        readonly Dictionary<IntPtr, (int Row, int Col, char Size)> rockPatches = new();
        readonly Queue<Candidate> arrivals = new();
        readonly List<Skin> vehicleSkins = new();
        readonly List<Material> made = new();
        HashSet<string> vehicleParts = new();
        Skin sky;
        string design;
        int vehicleId;
        float nextSweep;
        Vector3d frameOrigin;
        int version;
        readonly Dictionary<string, int> savedVersion = new();
        int lastSaved;
        static Task writing = Task.CompletedTask;

        public bool ToolOpen;
        /// Raised when a different vehicle turns up, so old undo steps no longer apply.
        public event System.Action VehicleChanged;
        public IntPtr GamePointer => game.Pointer;

        public World(Game game, string saveFile)
        {
            this.game = game;
            frameOrigin = game.rfm.GetMainFrame().globalOrigin;
            if (saveFile == null || game.isNetClient) return;
            foreach (var (key, painted) in Read(WorldFile(saveFile))) world[key] = painted;
            NotePaint();
            if (world.Count > 0) Plugin.Logger.LogInfo($"Paint for {saveFile}: {world.Count} surface(s)");
        }

        IEnumerable<Skin> AllSkins()
        {
            foreach (var skin in vehicleSkins) yield return skin;
            foreach (var owner in owners.Values)
                foreach (var skin in owner.Skins) yield return skin;
            foreach (var skin in ground) yield return skin;
        }

        // ---- Coming and going ----

        public void Update()
        {
            if (Time.unscaledTime >= nextSweep)
            {
                nextSweep = Time.unscaledTime + 0.5f;
                TrackVehicle();
                Sweep();
            }
            if (arrivals.Count == 0) return;
            // Setting up hundreds of rocks at once would drop a frame, so spread them out.
            var clock = Stopwatch.StartNew();
            while (arrivals.Count > 0 && clock.Elapsed.TotalMilliseconds < 1.5) Arrive(arrivals.Dequeue());
        }

        public void LookNow()
        {
            nextSweep = 0;
            foreach (var skin in AllSkins())
                if (skin.Source != null) skin.Bounds = skin.Source.bounds;
        }

        public void LateUpdate()
        {
            foreach (var skin in vehicleSkins) skin.Follow();
            foreach (var owner in owners.Values)
                foreach (var skin in owner.Skins) skin.Follow();

            // The game keeps the player near the origin by shifting the whole world now and then.
            var origin = game.rfm.GetMainFrame().globalOrigin;
            if (origin.x != frameOrigin.x || origin.y != frameOrigin.y || origin.z != frameOrigin.z)
            {
                frameOrigin = origin;
                foreach (var skin in AllSkins())
                    if (skin.Origin != null && skin.Holder != null) Place(skin);
                    else if (skin.Source != null) skin.Bounds = skin.Source.bounds;
            }
            var camera = Conf.s.mainCamera.transform.position;
            foreach (var skin in ground)
                if (skin.Holder != null) skin.Pull(camera);
            if (sky?.Holder != null) sky.Holder.transform.position = camera;
        }

        void Place(Skin skin)
        {
            var at = game.rfm.GetMainFrame().GlobalToLocalPosition(skin.Origin.Value);
            skin.Holder.transform.position = at + Vector3.up * skin.Raise;
            if (skin.Source != null) skin.Bounds = skin.Source.bounds;
        }

        void Sweep()
        {
            var wanted = world.Keys.Where(k => k.Contains('|')).Select(k => k[..k.IndexOf('|')]).ToHashSet();
            var camera = Conf.s.mainCamera.transform.position;
            foreach (var owner in owners.Values) owner.Seen = false;
            arrivals.Clear();
            var found = new List<(float Distance, Candidate Candidate)>();
            foreach (var candidate in Candidates(wanted))
            {
                bool painted = wanted.Contains(candidate.Key);
                if (!painted && !ToolOpen) continue;
                int id = candidate.Object.GetInstanceID();
                if (owners.TryGetValue(candidate.Key, out var owner))
                {
                    if (owner.Id == id && owner.Skins.All(s => s.Alive))
                    {
                        owner.Seen = true;
                        continue;
                    }
                    Forget(candidate.Key);
                }
                float distance = painted ? 0 : (candidate.Object.transform.position - camera).magnitude;
                if (distance < Reach + 200) found.Add((distance, candidate));
            }
            foreach (var key in owners.Where(o => !o.Value.Seen).Select(o => o.Key).ToList()) Forget(key);
            foreach (var (_, candidate) in found.OrderBy(f => f.Distance)) arrivals.Enqueue(candidate);
            SweepGround();
        }

        void Forget(string key)
        {
            foreach (var skin in owners[key].Skins) skin.Remove();
            owners.Remove(key);
        }

        IEnumerable<Candidate> Candidates(HashSet<string> wanted)
        {
            bool Want(string prefix) => ToolOpen || wanted.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
            if (Want("rock:"))
            {
                // There are hundreds of rocks around; while driving, only look in the squares that have a painted one.
                var squares = ToolOpen ? null : wanted.Where(k => k.StartsWith("rock:", StringComparison.Ordinal)).Select(k => k.Split(':')).Select(k => (int.Parse(k[2]), int.Parse(k[3]))).ToHashSet();
                foreach (var patch in game.rocks.patches)
                {
                    if (patch?.rockGOsByIndex == null || patch.rockGOsByIndex.Count == 0 || squares?.Contains((patch.row, patch.col)) == false) continue;
                    foreach (var rock in patch.rockGOsByIndex)
                        if (rock.Value != null) yield return new Candidate($"rock:{SizeOf(patch, rock.Value)}:{patch.row}:{patch.col}:{rock.Key}", rock.Value, Kind.World);
                }
            }
            if (Want("station:"))
                foreach (var station in game.stations.stationList)
                    if (station.gameObject != null) yield return new Candidate($"station:{station.id}:{station.phase}", station.gameObject, Kind.World);
            if (Want("structure:"))
                foreach (var node in game.structures.spawnedStructureNodes)
                    if (node.spawned?.go != null) yield return new Candidate($"structure:{node.structureId}:{node.structureIndex}", node.spawned.go, Kind.World);
            if (Want("cargo:")) // not by instanceId, which the game hands out afresh on every load
                foreach (var parcel in game.parcels.parcels)
                    if (parcel.spawned?.go != null) yield return new Candidate($"cargo:{parcel.contractId}:{parcel.sourceStation}:{parcel.piece}", parcel.spawned.go, Kind.Cargo);
        }

        /// Small, medium and large rocks are scattered separately, each in its own numbered squares.
        char SizeOf(Rocks.Patch patch, GameObject rock)
        {
            if (rockPatches.TryGetValue(patch.Pointer, out var known) && known.Row == patch.row && known.Col == patch.col) return known.Size;
            string name = rock.name; // e.g. RockSmooth_S3(Clone)(Clone)
            int at = name.IndexOf('_');
            char size = at >= 0 && at + 1 < name.Length ? name[at + 1] : '?';
            rockPatches[patch.Pointer] = (patch.row, patch.col, size);
            return size;
        }

        void Arrive(Candidate candidate)
        {
            if (candidate.Object == null || owners.ContainsKey(candidate.Key)) return;
            var owner = new Owner { Id = candidate.Object.GetInstanceID(), Seen = true, Skins = new List<Skin>() };
            owners[candidate.Key] = owner;
            bool rock = candidate.Key.StartsWith("rock:", StringComparison.Ordinal);
            var used = new HashSet<string>();
            foreach (var renderer in candidate.Object.GetComponentsInChildren<MeshRenderer>())
            {
                if (renderer.name == Skin.ObjectName) continue;
                var material = MaterialFor(renderer);
                if (material == null) continue;
                var filter = renderer.GetComponent<MeshFilter>();
                var mesh = filter == null ? null : filter.sharedMesh;
                if (mesh == null) continue;

                string path = "";
                for (var t = renderer.transform; t.Pointer != candidate.Object.transform.Pointer; t = t.parent) path = t.name + "/" + path;
                string key = candidate.Key + "|" + path;
                for (int i = 2; !used.Add(key); i++) key = $"{candidate.Key}|{path}#{i}";

                var scale = renderer.transform.lossyScale;
                float size = Mathf.Max(1e-3f, (Mathf.Abs(scale.x) + Mathf.Abs(scale.y) + Mathf.Abs(scale.z)) / 3);
                var skin = new Skin
                {
                    Key = key, Kind = candidate.Kind, Source = renderer, Material = material, Bounds = renderer.bounds,
                    Spacing = candidate.Kind == Kind.Cargo ? 0.06f : 0.1f,
                    Moves = candidate.Kind == Kind.Cargo, ReadMesh = () => ReadShared(mesh),
                };
                skin.Surface = SurfaceFor(world, key, 32 / size, 0.01f / size, rock);
                if (rock)
                {
                    // Rocks are recycled: the same object soon stands elsewhere. So their paint stands on its own.
                    skin.Origin = game.rfm.GetMainFrame().LocalToGlobalPosition(renderer.transform.position);
                    skin.Holder = new GameObject("MFLColoringRock");
                    skin.Holder.transform.SetPositionAndRotation(renderer.transform.position, renderer.transform.rotation);
                    skin.Holder.transform.localScale = scale;
                }
                owner.Skins.Add(skin);
                if (skin.Surface.Cells.Count > 0) skin.Refresh();
            }
        }

        MeshData ReadShared(Mesh mesh)
        {
            int id = mesh.GetInstanceID();
            if (!meshes.TryGetValue(id, out var data)) meshes[id] = data = MeshReader.Read(mesh);
            return data;
        }

        /// The material to draw paint with, or null for things that can't be painted, such as glass signs and lights.
        Material MaterialFor(Renderer renderer)
        {
            var source = renderer.sharedMaterial;
            if (source == null) return null;
            int id = source.GetInstanceID();
            if (materials.TryGetValue(id, out var ours)) return ours;
            switch (source.shader.name)
            {
                case "Custom/Part":
                case "Custom/Prop":
                    ours = source; // takes palette numbers as it is
                    break;
                case "Custom/PropNoShadow":
                case "Custom/PropTriplanar":
                case "Custom/PropReflectiveColorIndexStdSpec":
                case "Custom/Rock":
                case "Custom/RockTex":
                case "Custom/GlassInterior":
                    ours = PaintMaterial();
                    // Far things sink below the horizon by an amount set per material; sink with them.
                    foreach (int property in new[] { MaterialProps.planetCurveRadius, MaterialProps.planetCurveCutoff })
                        if (source.HasProperty(property)) ours.SetFloat(property, source.GetFloat(property));
                    break;
            }
            return materials[id] = ours;
        }

        Material PaintMaterial(string shader = "Custom/Prop")
        {
            var material = new Material(Shader.Find(shader));
            made.Add(material);
            return material;
        }

        PaintSurface SurfaceFor(Dictionary<string, Painted> paint, string key, float chunkSize, float lift, bool inkEdges = false, float overlap = 0.02f, float feather = 0)
        {
            if (!paint.TryGetValue(key, out var painted)) return new PaintSurface(chunkSize, lift, inkEdges, overlap, feather);
            painted.Surface.Configure(chunkSize, lift, inkEdges, overlap, feather);
            return painted.Surface;
        }

        // ---- Ground and sky ----

        static readonly Vector3 PatchMiddle = new(126, 0, 126);
        Material groundMaterial;

        void SweepGround()
        {
            // Painted ground stays drawn wherever the player is; bare ground only matters while painting.
            foreach (var skin in ground.Where(s => !world.ContainsKey(s.Key) && (!ToolOpen || GroundPatch(s.Key) == null)).ToList())
            {
                skin.Remove();
                ground.Remove(skin);
            }
            foreach (string key in world.Keys)
            {
                if (key.StartsWith(Ground, StringComparison.Ordinal)) AddGround(key, world[key].Origin);
                else if (key == Sky) Heavens();
            }
            // Far away the game draws the ground with fewer, bigger triangles that would cover parts of the paint.
            // Raised in step with the distance, it clears them by the same couple of pixels everywhere.
            var camera = Conf.s.mainCamera.transform.position;
            foreach (var skin in ground)
            {
                var away = skin.Holder.transform.position + PatchMiddle - camera;
                away.y = 0; // squares sit at sea level and hold their height in the mesh
                float raise = GroundPatch(skin.Key) != null ? 0 : 0.0015f * away.magnitude;
                if (raise == skin.Raise) continue;
                skin.Raise = raise;
                Place(skin);
            }
            if (!ToolOpen) return;
            Heavens();
            var level = game.terrainGen.levels[0];
            for (int row = level.midRow - 2; row <= level.midRow + 2; row++)
                for (int col = level.midCol - 2; col <= level.midCol + 2; col++)
                {
                    string key = $"{Ground}{row}:{col}";
                    var patch = GroundPatch(key);
                    if (patch != null) AddGround(key, patch.transformGlobalPos);
                }
        }

        /// The finest ground is in 252 m squares near the player. Null when this one isn't loaded.
        TerrainGen.Patch GroundPatch(string key)
        {
            var parts = key.Split(':');
            int row = int.Parse(parts[1]), col = int.Parse(parts[2]);
            var patch = game.terrainGen.levels[0].LookupPatch(row, col);
            return patch != null && patch.valid && patch.row == row && patch.col == col && patch.meshSynced && patch.meshFilter.sharedMesh != null ? patch : null;
        }

        void AddGround(string key, Vector3d origin)
        {
            if (ground.Any(s => s.Key == key)) return;
            groundMaterial ??= PaintMaterial();
            var skin = new Skin
            {
                Key = key, Kind = Kind.World, Material = groundMaterial, Spacing = 0.15f, Origin = origin,
                Holder = new GameObject("MFLColoringGround"), Surface = SurfaceFor(world, key, 32, 0.02f, true),
                CanRead = () => GroundPatch(key) != null, ReadMesh = () => MeshReader.Read(GroundPatch(key).meshFilter.sharedMesh),
            };
            Place(skin);
            ground.Add(skin);
            if (skin.Surface.Cells.Count > 0) skin.Refresh();
        }

        /// The sky is a ball around the camera, painted on the inside.
        void Heavens()
        {
            if (sky != null) return;
            sky = new Skin
            {
                Key = Sky, Kind = Kind.Sky, Flat = true, Material = PaintMaterial("Sprites/Default"), Spacing = 25,
                Holder = new GameObject("MFLColoringSky"), Surface = SurfaceFor(world, Sky, 3000, 0, overlap: 0.2f, feather: 6),
                ReadMesh = () => Dome(SkyRadius),
            };
            if (sky.Surface.Cells.Count > 0) sky.Refresh();
        }

        public void ColorsChanged() => sky?.Recolor();

        static MeshData Dome(float radius)
        {
            const int Columns = 32, Rows = 10;
            var positions = new List<N.Vector3>();
            for (int row = 0; row <= Rows; row++)
                for (int col = 0; col <= Columns; col++)
                {
                    // From a little below the horizon to straight up.
                    float up = Mathf.Lerp(-15, 90, row / (float)Rows) * Mathf.Deg2Rad, round = col % Columns * 2 * Mathf.PI / Columns;
                    positions.Add(radius * new N.Vector3(Mathf.Cos(up) * Mathf.Cos(round), Mathf.Sin(up), Mathf.Cos(up) * Mathf.Sin(round)));
                }
            var indices = new List<int>();
            for (int row = 0; row < Rows; row++)
                for (int col = 0; col < Columns; col++)
                {
                    int i = row * (Columns + 1) + col, above = i + Columns + 1;
                    indices.AddRange(new[] { i, i + 1, above + 1 });
                    if (row < Rows - 1) indices.AddRange(new[] { i, above + 1, above });
                }
            return new MeshData(positions.ToArray(), Enumerable.Repeat(N.Vector3.UnitY, positions.Count).ToArray(), new float[positions.Count], indices.ToArray());
        }

        // ---- The vehicle ----

        /// The game rebuilds the vehicle's objects on load, respawn and edits, which drops our paint: put it back.
        void TrackVehicle()
        {
            var car = game.player?.vehicle;
            var root = car?.root;
            int id = 0;
            if (root != null && root.go != null)
                foreach (var part in car.parts) // any rebuilt part counts, not just the root
                    id = id * 31 + (part.go == null ? 0 : part.go.GetInstanceID());
            if (id == vehicleId) return;
            vehicleId = id;
            foreach (var skin in vehicleSkins) skin.Remove();
            vehicleSkins.Clear();
            if (id == 0) return;

            FindParts(car);
            string found = Design(root);
            var parts = vehicleSkins.Select(s => s.Key).ToHashSet();
            if (found != design)
            {
                var previous = vehicle;
                string file = VehicleFile(found);
                bool known = File.Exists(file);
                vehicle = known ? Read(file) : new Dictionary<string, Painted>();
                if (!known)
                {
                    // An edited vehicle is a new design. Keep the paint when most of the old one is still there,
                    // both of its parts and of its painted ones; otherwise this is another vehicle.
                    var kept = previous.Where(p => parts.Contains(p.Key)).ToList();
                    if (kept.Count > 0 && kept.Count * 2 >= previous.Count && vehicleParts.Count(parts.Contains) * 2 >= vehicleParts.Count)
                        foreach (var (key, painted) in kept)
                            vehicle[key] = new Painted(painted.Surface.Cells.Select(PaintSurface.Copy));
                    design = found;
                    if (vehicle.Count > 0) SaveVehicle();
                }
                design = found;
                NotePaint();
                VehicleChanged?.Invoke();
            }
            vehicleParts = parts;
            foreach (var skin in vehicleSkins)
            {
                skin.Surface = SurfaceFor(vehicle, skin.Key, 1000, 0.003f);
                if (skin.Surface.Cells.Count > 0) skin.Refresh();
            }
        }

        void FindParts(Vehicle car)
        {
            foreach (var part in car.parts)
            {
                if (part.meshRenderers == null) continue;
                string key = PartKey(part.noderef);
                for (int i = 0; i < part.meshRenderers.Length; i++)
                {
                    var renderer = part.meshRenderers[i];
                    if (renderer == null || renderer.sharedMaterial == null || renderer.sharedMaterial.shader.name != "Custom/Part") continue;
                    var filter = renderer.GetComponent<MeshFilter>();
                    var mesh = filter == null ? null : filter.sharedMesh;
                    if (mesh == null) continue;
                    vehicleSkins.Add(new Skin
                    {
                        Key = key + "#" + i, Kind = Kind.Vehicle, Source = renderer, Material = renderer.sharedMaterial,
                        Moves = true, Spacing = 0.035f, Bounds = renderer.bounds, ReadMesh = () => ReadShared(mesh),
                    });
                }
            }
        }

        static string PartKey(Vehicle.Node node)
        {
            string path = "";
            for (var n = node; n.parent != null; n = n.parent) path = "/" + n.parentChildIndex + path;
            return path + ":" + node.partId;
        }

        /// A name for the vehicle's shape: same parts in the same places give the same name.
        static string Design(Vehicle.Node root)
        {
            ulong hash = 14695981039346656037;
            void Add(int value) => hash = (hash ^ (uint)value) * 1099511628211;
            void Walk(Vehicle.Node node)
            {
                Add(node.partId);
                Add(node.parentChildIndex);
                Add(node.attachmentIndex);
                Add(node.attachAngleIndex);
                if (node.children != null)
                    foreach (var child in node.children)
                        if (child != null) Walk(child);
                Add(-1);
            }
            Walk(root);
            return hash.ToString("x16");
        }

        // ---- Painting ----

        /// What the player is pointing at; false when that is out of reach of the brush.
        /// A stroke on the sky goes on behind the hills, so that it leaves no bare strip along the skyline.
        public bool Cast(Ray ray, out Hit hit, bool behindHills = false)
        {
            hit = new Hit { Distance = Reach };
            N.Vector3 origin = ray.origin.ToNumerics(), dir = N.Vector3.Normalize(ray.direction.ToNumerics());
            foreach (var skin in AllSkins())
                if (Crosses(skin, origin, dir, hit.Distance)) Cast(skin, origin, dir, ref hit);
            if (hit.Skin == null)
            {
                if (sky == null || (!behindHills && HillAhead(ray))) return false;
                hit.Distance = SkyRadius * 2;
                Cast(sky, origin, dir, ref hit);
                hit.Normal = -dir; // round, not flattened by the facets of the ball
            }
            if (hit.Skin == null) return false;
            hit.Point = origin + dir * hit.Distance;
            return true;
        }

        static bool Crosses(Skin skin, N.Vector3 origin, N.Vector3 dir, float limit)
        {
            if (skin.Source == null) return true; // ground: its own search tree is quicker than asking Unity
            N.Vector3 centre = skin.Bounds.center.ToNumerics(), half = skin.Bounds.extents.ToNumerics() + new N.Vector3(0.05f);
            N.Vector3 inverse = N.Vector3.One / dir, t1 = (centre - half - origin) * inverse, t2 = (centre + half - origin) * inverse;
            N.Vector3 lo = N.Vector3.Min(t1, t2), hi = N.Vector3.Max(t1, t2);
            float near = MathF.Max(MathF.Max(lo.X, lo.Y), MathF.Max(lo.Z, 0));
            return near <= MathF.Min(hi.X, MathF.Min(hi.Y, hi.Z)) && near < limit;
        }

        static void Cast(Skin skin, N.Vector3 origin, N.Vector3 dir, ref Hit hit)
        {
            if (!skin.Alive || skin.Mesh == null) return;
            var toWorld = skin.ToWorld().ToNumerics();
            if (!N.Matrix4x4.Invert(toWorld, out var toLocal)) return;
            // Left unnormalised, so distances come out in metres whatever the object's scale.
            int triangle = skin.Mesh.Raycast(N.Vector3.Transform(origin, toLocal), N.Vector3.TransformNormal(dir, toLocal), toWorld.GetDeterminant() < 0, ref hit.Distance);
            if (triangle < 0) return;
            hit.Skin = skin;
            hit.Triangle = triangle;
            var mesh = skin.Mesh;
            N.Vector3 a = mesh.Positions[mesh.Indices[triangle * 3]], b = mesh.Positions[mesh.Indices[triangle * 3 + 1]], c = mesh.Positions[mesh.Indices[triangle * 3 + 2]];
            var normal = N.Vector3.Cross(N.Vector3.TransformNormal(b - a, toWorld), N.Vector3.TransformNormal(c - a, toWorld));
            normal = N.Vector3.Normalize(normal);
            hit.Normal = N.Vector3.Dot(normal, dir) > 0 ? -normal : normal;
        }

        /// Whether distant hills are in the way of the sky. The game draws none beyond about 4 km.
        bool HillAhead(Ray ray)
        {
            var from = game.rfm.GetMainFrame().LocalToGlobalPosition(ray.origin);
            for (float d = 200; d < 4000; d *= 1.08f)
            {
                var p = ray.origin + ray.direction * d;
                double x = from.x + ray.direction.x * d, y = from.y + ray.direction.y * d, z = from.z + ray.direction.z * d;
                if (y < game.noise.GetHeight(x, z)) return true;
            }
            return false;
        }

        public byte ColorAt(in Hit hit)
        {
            N.Matrix4x4.Invert(hit.Skin.ToWorld().ToNumerics(), out var toLocal);
            return hit.Skin.Surface.ColorAt(hit.Triangle, N.Vector3.Transform(hit.Point, toLocal));
        }

        public void Stamp(Kind kind, in PaintSurface.Brush brush, PaintSurface.Stroke stroke)
        {
            if (kind == Kind.Sky)
            {
                Stamp(sky, brush, stroke);
                return;
            }
            foreach (var skin in AllSkins())
            {
                if (skin.Kind != kind) continue;
                if (skin.Source != null && (skin.Bounds.ClosestPoint(brush.Center.ToUnity()) - brush.Center.ToUnity()).sqrMagnitude > (brush.Radius + 0.1f) * (brush.Radius + 0.1f)) continue;
                Stamp(skin, brush, stroke);
            }
        }

        void Stamp(Skin skin, in PaintSurface.Brush brush, PaintSurface.Stroke stroke)
        {
            if (!skin.Alive || skin.Mesh == null) return;
            if (!skin.Surface.Stamp(skin.Mesh, skin.ToWorld().ToNumerics(), brush, skin.Spacing, stroke)) return;
            Keep(skin);
        }

        void Keep(Skin skin)
        {
            if (skin.Kind != Kind.Vehicle) version++;
            (skin.Kind == Kind.Vehicle ? vehicle : world).TryAdd(skin.Key, new Painted { Surface = skin.Surface, Origin = skin.Origin ?? default });
        }

        /// Undo or redo a stroke; also covers things that are out of sight by now.
        public void Swap(PaintSurface.Stroke stroke)
        {
            stroke.Swap();
            var touched = stroke.Surfaces.ToHashSet();
            if (world.Values.Any(p => touched.Contains(p.Surface))) version++;
        }

        public void ClearAll(PaintSurface.Stroke stroke)
        {
            foreach (var painted in world.Values.Concat(vehicle.Values)) painted.Surface.Clear(stroke);
            version++;
        }

        /// Rebuild whatever changed since last time.
        public void Redraw()
        {
            foreach (var skin in AllSkins())
                if (skin.Surface.DirtyChunks.Count > 0) skin.Refresh();
            if (sky != null && sky.Surface.DirtyChunks.Count > 0) sky.Refresh();
        }

        /// Whether world paint changed since the game last saved.
        public bool Unsaved => lastSaved != version;

        /// Whether there is anything to draw once the brush is away; cleared surfaces don't count.
        public bool HasSky { get; private set; }
        public bool HasPaint { get; private set; }

        public void NotePaint()
        {
            HasSky = world.TryGetValue(Sky, out var painted) && !painted.Surface.IsBare;
            HasPaint = world.Values.Concat(vehicle.Values).Any(p => !p.Surface.IsBare);
        }

        /// Takes everything this made out of the game.
        public void Remove()
        {
            foreach (var skin in AllSkins()) skin.Remove();
            sky?.Remove();
            foreach (var material in made) UnityEngine.Object.Destroy(material);
        }

        // ---- Files ----

        static string WorldFile(string saveFile)
        {
            string name = Path.GetFileName(saveFile);
            if (name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) name = name[..^4]; // the game's spare copy of the same save
            return Path.Combine(Folder, "worlds", Path.GetFileNameWithoutExtension(name) + ".paint");
        }

        static string VehicleFile(string design) => Path.Combine(Folder, "vehicles", design + ".paint");

        static Dictionary<string, Painted> Read(string file)
        {
            writing.Wait(); // it may be on its way to disk
            try
            {
                return PaintFile.Load(file)?.ToDictionary(p => p.Key, p => new Painted(p.Value.Cells) { Origin = new Vector3d(p.Value.X, p.Value.Y, p.Value.Z) }) ?? new();
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError($"Could not read paint from {file}: {e.Message}");
                try { File.Move(file, file + ".broken", true); } catch (Exception) { } // so the next save can't overwrite it
                return new();
            }
        }

        static void Write(string file, Dictionary<string, Painted> paint, bool keepEmpty = false)
        {
            var snapshot = paint.ToDictionary(p => p.Key, p => new PaintFile.Entry { X = p.Value.Origin.x, Y = p.Value.Origin.y, Z = p.Value.Origin.z, Cells = p.Value.Surface.Cells.Select(PaintSurface.Copy).ToList() });
            // Off the main thread, so the game's autosave doesn't stutter.
            writing = writing.ContinueWith(_ =>
            {
                try { PaintFile.Save(file, snapshot, keepEmpty); }
                catch (Exception e) { Plugin.Logger.LogError($"Could not save paint to {file}: {e.Message}"); }
            });
        }

        /// Paint goes with the save it belongs to: loading an older save brings back its paint too.
        public void SaveWorld(string saveFile)
        {
            if (game.isNetClient || (savedVersion.TryGetValue(saveFile, out int saved) && saved == version)) return;
            savedVersion[saveFile] = lastSaved = version;
            Write(WorldFile(saveFile), world);
        }

        public void SaveVehicle()
        {
            // A vehicle wiped clean keeps an empty file, or it would count as new and take over another's paint.
            if (design != null) Write(VehicleFile(design), vehicle, vehicle.Count > 0);
        }

        public static void FinishWriting() => writing.Wait(5000);
    }
}
