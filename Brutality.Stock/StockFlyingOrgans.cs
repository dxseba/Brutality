using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Brutality.Anatomy;
using Meitou.Brutality.Rendering;
using Meitou.Data.Ogre;
using Meitou.Game.Host;
using Meitou.Game.Rendering.Frame;
using Meitou.Game.Rendering.Gpu;
using Meitou.Game.Rendering.Objects;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Brutality.Effects;

/// <summary>
/// Organs thrown out of a torso cleave, each cut in two. The organs are the anatomy atlas's own (heart and lungs in the chest, liver,
/// kidneys and stomach in the abdomen, bowels and bladder in the pelvis), split from its organ layer by connectivity, and every one is
/// halved through its middle with a closed cut face. The halves are drawn through the stock debris list from meshes made in memory
/// (served to the debris renderer under reserved names), on a short ballistic flight: they fly apart from where the cleave opened, land
/// with a spatter of blood and lie still until the corpse lifetime. The meshes are built on a worker when the mod loads and uploaded on
/// the first shown frame, so a cleave only adds a few pieces to a list.
/// </summary>
internal sealed class StockFlyingOrgans
{
    const string NamePrefix = "__brutality_organ_", PathPrefix = "brutality-organ:";
    const int PieceLimit = 48, PendingLimit = 8, OrgansPerCleave = 3;
    const float Size = 1.2f;
    const double MaximumSeconds = 60;
    static StockFlyingOrgans? installed;
    internal static Func<bool> Setting = () => true;

    /// <summary>The halves by reserved mesh name, read by the debris renderer through <see cref="ReadPrefix"/>.</summary>
    static readonly Dictionary<string, OgreMesh> generated = new(StringComparer.OrdinalIgnoreCase);

    readonly FieldInfo session, gpu, debris, debrisList, gpuContext, textures, find, options, blood;
    readonly MethodInfo rgba8;
    readonly ConstructorInfo textureConstructor;
    readonly ConditionalWeakTable<object, Scene> scenes = new();
    readonly ConditionalWeakTable<DebrisRenderer, Prepared> available = new();
    readonly Task<Organ[]> organs;
    readonly bool trace = Environment.GetEnvironmentVariable("MEITOU_BRUTALITY_TRACE_HITS") == "1";
    readonly bool particlesDisabled = Environment.GetCommandLineArgs().Contains("--no-particles", StringComparer.Ordinal);

    enum Tissue { Heart, Lung, Liver, Bowel }

    /// <summary>An organ: its two halves (reserved mesh names, with the debris texture mark), its centre and its cut's normal in body space.</summary>
    sealed record Organ(string[] Halves, Vector3[] Offsets, Vector3 Centre, Vector3 Normal, Tissue Tissue, int Region);

    sealed class Prepared
    {
        public readonly List<(Organ Organ, Vector3[] Extents)> Organs = [];
        public bool Ready, Faulted;
    }

    readonly record struct Request(Vector3 At, Vector2 Travel, uint Blood, ulong Seed, double Born);

    sealed class Piece
    {
        public required string Mesh;
        public Vector3 Position, Velocity, Spin, Extent;
        public Quaternion Rotation;
        public float Floor;
        public double Born;
        public uint Blood;
        public long Id;
        public int Bounces;
        public bool Resting;
    }

    sealed class Scene(World world)
    {
        public readonly World World = world;
        public readonly Queue<Request> Pending = new();
        public readonly List<Piece> Pieces = [];
        public double Clock;
        public bool ClockSet;
    }

    StockFlyingOrgans(Type host, string folder)
    {
        session = Field(host, "Session");
        gpu = Field(host, "Gpu");
        debris = Field(gpu.FieldType, "Debris");
        debrisList = Field(gpu.FieldType, "DebrisPieces");
        gpuContext = Field(typeof(DebrisRenderer), "_gpu");
        textures = Field(typeof(DebrisRenderer), "_textures");
        find = Field(typeof(DebrisRenderer), "_find");
        var image = typeof(DebrisRenderer).Assembly.GetType("Meitou.Game.Rendering.Sky.SampledImage") ?? throw new TypeLoadException("SampledImage");
        rgba8 = AccessTools.Method(image, "Rgba8", [typeof(IGpuContext), typeof(int), typeof(int), typeof(byte[]), typeof(bool), typeof(bool), typeof(string)])
            ?? throw new MissingMethodException(image.Name, "Rgba8");
        var texture = textures.FieldType.GetGenericArguments()[1];
        textureConstructor = AccessTools.Constructor(texture, [typeof(IGpuContext), image]) ?? throw new MissingMethodException(texture.Name, ".ctor");
        options = Field(host, "WorldOptions");
        blood = Field(options.FieldType, "MeitouBlood");
        string path = Meitou.Content.GameFiles.Resolve(Path.Combine(folder, "assets", "anatomy", "Ecorche.anatomy"));
        organs = Task.Run(() => BuildOrgans(path));
    }

    internal static void Install(ModContext context)
    {
        if (installed is not null) return;
        try
        {
            var host = AccessTools.TypeByName("Meitou.Game.GameHost") ?? throw new TypeLoadException("GameHost");
            var hooks = new StockFlyingOrgans(host, context.Folder);
            context.Harmony.Patch(AccessTools.Method(Field(host, "Modding").FieldType, "UpdateModHits")
                ?? throw new MissingMethodException("UpdateModHits"), postfix: new HarmonyMethod(typeof(StockFlyingOrgans), nameof(AfterFrame)));
            context.Harmony.Patch(AccessTools.Method(host, "Run") ?? throw new MissingMethodException("Run"),
                finalizer: new HarmonyMethod(typeof(StockFlyingOrgans), nameof(AfterRun)));
            context.Harmony.Patch(AccessTools.Method(typeof(OgreMeshReader), nameof(OgreMeshReader.ReadFile), [typeof(string)])
                ?? throw new MissingMethodException("OgreMeshReader.ReadFile"), prefix: new HarmonyMethod(typeof(StockFlyingOrgans), nameof(ReadPrefix)));
            installed = hooks;
            context.Log("Brutality stock flying organs initialized");
        }
        catch (Exception error)
        {
            context.Log($"Brutality stock flying organs unavailable: {error.GetBaseException().Message}");
        }
    }

    static FieldInfo Field(Type type, string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);

    static void AfterFrame(object __instance)
    {
        if (StockHostParts.HostOf(__instance) is { } host) installed?.Update(host);
    }
    static void AfterRun(object __instance) => installed?.scenes.Remove(__instance);

    static bool ReadPrefix(string path, ref OgreMesh __result)
    {
        if (!path.StartsWith(PathPrefix, StringComparison.Ordinal)) return true;
        lock (generated)
        {
            if (!generated.TryGetValue(path[PathPrefix.Length..], out var mesh)) throw new FileNotFoundException("Brutality organ mesh", path);
            __result = mesh;
        }
        return false;
    }

    /// <summary>A lethal torso cleave: organs fall out of the opening, each torn in two.</summary>
    internal static void Torso(object host, Vector3 at, Vector2 travel, uint colour, ulong seed) => installed?.Queue(host, new(at, travel, colour, seed, 0));

    bool Enabled(object host) => !particlesDisabled && Setting()
        && options.GetValue(host) is { } world && blood.GetValue(world) is true;

    void Queue(object host, Request request)
    {
        if (!Enabled(host) || session.GetValue(host) is not WorldSession shown || !float.IsFinite(request.At.LengthSquared())) return;
        var scene = For(host, shown.World);
        if (scene.Pending.Count >= PendingLimit) scene.Pending.Dequeue();
        scene.Pending.Enqueue(request with { Born = Now(shown) });
        if (trace) Console.WriteLine($"Brutality stock flying organs queued at={request.At}");
    }

    static double Now(WorldSession shown) => (shown.ShownTick + (shown.TimeScale > 0 ? shown.SimulationAlpha : 0)) * shown.World.TickSeconds;

    Scene For(object host, World world)
    {
        if (scenes.TryGetValue(host, out var scene))
        {
            if (ReferenceEquals(scene.World, world)) return scene;
            scenes.Remove(host);
        }
        return scenes.GetValue(host, _ => new(world));
    }

    void Update(object host)
    {
        if (session.GetValue(host) is not WorldSession shown || gpu.GetValue(host) is not { } frame
            || debris.GetValue(frame) is not DebrisRenderer render || debrisList.GetValue(frame) is not List<DebrisPiece> drawn) return;
        // Uploaded with the first shown frame once the worker has built them, ahead of the first cleave.
        var prepared = available.GetValue(render, static _ => new());
        if (!prepared.Ready && organs.IsCompleted) Prepare(render, prepared);
        if (!scenes.TryGetValue(host, out var scene)) return;
        if (!Enabled(host) || !ReferenceEquals(scene.World, shown.World)) { scenes.Remove(host); return; }
        double now = Now(shown);
        if (prepared.Organs.Count > 0)
            while (scene.Pending.TryDequeue(out var request))
                if (now - request.Born <= 2) Begin(scene, request, prepared.Organs, now);
        Advance(host, scene, now, Math.Min(MaximumSeconds, Meitou.Simulation.Bodies.BodySystem.CorpseTicksOf(shown.World) * shown.World.TickSeconds));
        foreach (var p in scene.Pieces)
            drawn.Add(new DebrisPiece(p.Mesh, Size, p.Rotation, p.Position, Id: p.Resting ? 0 : p.Id));
    }

    void Begin(Scene scene, Request request, List<(Organ Organ, Vector3[] Extents)> choices, double now)
    {
        ulong random = Rng.Mix(request.Seed ^ 0x4F5247414EUL);
        float floor = scene.World.Walkability.GroundHeight(request.At.X, request.At.Z, request.At.Y);
        if (!float.IsFinite(floor)) return;
        var travel = request.Travel.LengthSquared() > 1e-6f ? Vector2.Normalize(request.Travel) : Vector2.UnitX;
        // Mostly from the chest and the abdomen the cleave opens, one organ from each of three regions when it can.
        var picked = new List<(Organ Organ, Vector3[] Extents)>(OrgansPerCleave);
        for (int region = 0; region < 3 && picked.Count < OrgansPerCleave; region++)
        {
            var pool = choices.Where(choice => choice.Organ.Region == region).ToArray();
            if (pool.Length > 0) picked.Add(pool[Math.Min((int)(Next(ref random) * pool.Length), pool.Length - 1)]);
        }
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-travel.Y, travel.X));
        foreach (var (organ, extents) in picked)
        {
            float angle = Next(ref random) * MathF.Tau;
            var aside = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var flat = aside * (6 + Next(ref random) * 8) + travel * (8 + Next(ref random) * 8);
            var common = new Vector3(flat.X, 8 + Next(ref random) * 9, flat.Y);
            var rotation = Quaternion.Normalize(turn * Quaternion.CreateFromYawPitchRoll(Next(ref random) * .6f - .3f, Next(ref random) * .6f - .3f, 0));
            var apart = Vector3.Transform(organ.Normal, rotation);
            var start = request.At + new Vector3(aside.X * .2f, Next(ref random) * .4f - .2f, aside.Y * .2f);
            for (int half = 0; half < 2; half++)
            {
                float side = half == 0 ? 1 : -1;   // half 0 is the organ's positive side
                var axis = new Vector3(Next(ref random) - .5f, Next(ref random) - .5f, Next(ref random) - .5f);
                axis = axis.LengthSquared() > 1e-8f ? Vector3.Normalize(axis) : Vector3.UnitY;
                scene.Pieces.Add(new Piece
                {
                    Mesh = organ.Halves[half], Extent = extents[half] * Size, Floor = floor, Born = now, Blood = request.Blood, Id = DebrisPiece.NewId(),
                    // The halves start whole, each where it sits in the organ, and tear apart along the cut.
                    Position = start + Vector3.Transform(organ.Offsets[half] * Size, rotation), Rotation = rotation,
                    Velocity = common + apart * side * (2.5f + Next(ref random) * 3),
                    Spin = axis * (2 + Next(ref random) * 5),
                });
            }
        }
        if (scene.Pieces.Count > PieceLimit) scene.Pieces.RemoveRange(0, scene.Pieces.Count - PieceLimit);
        if (trace) Console.WriteLine($"Brutality stock flying organs thrown={picked.Count} active={scene.Pieces.Count}");
    }

    static void Advance(object host, Scene scene, double now, double lifetime)
    {
        float dt = scene.ClockSet ? (float)Math.Clamp(now - scene.Clock, 0, .5) : 0;
        scene.Clock = now; scene.ClockSet = true;
        scene.Pieces.RemoveAll(p => now - p.Born >= lifetime);
        if (dt <= 0) return;
        int steps = Math.Clamp((int)MathF.Ceiling(dt * 60), 1, 8);
        float h = dt / steps;
        foreach (var p in scene.Pieces)
            for (int i = 0; i < steps && !p.Resting; i++)
            {
                p.Velocity.Y -= 98 * h; p.Position += p.Velocity * h;
                float spin = p.Spin.Length();
                if (spin > 0) p.Rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(p.Spin / spin, spin * h) * p.Rotation);
                float thin = MathF.Min(p.Extent.X, MathF.Min(p.Extent.Y, p.Extent.Z));
                if (p.Position.Y - thin > p.Floor) continue;
                p.Position.Y = p.Floor + thin;

                // An organ lands wetly: a spatter where it first hits, and almost no bounce.
                if (p.Bounces++ == 0)
                    MasterImpactFeed.SplashFlesh(host, p.Position, new(p.Velocity.X, p.Velocity.Z), p.Floor, p.Blood);
                if (MathF.Abs(p.Velocity.Y) < 18 || p.Bounces > 2)
                {
                    p.Resting = true; p.Velocity = p.Spin = Vector3.Zero;
                    var axis = p.Extent.X <= p.Extent.Y && p.Extent.X <= p.Extent.Z ? Vector3.UnitX : p.Extent.Y <= p.Extent.Z ? Vector3.UnitY : Vector3.UnitZ;
                    var up = Vector3.Transform(axis, p.Rotation); if (up.Y < 0) up = -up;
                    var tilt = Vector3.Cross(up, Vector3.UnitY); float sine = tilt.Length();
                    if (sine >= 1e-5f) p.Rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(tilt / sine, MathF.Atan2(sine, up.Y)) * p.Rotation);
                }
                else { p.Velocity = new(p.Velocity.X * .3f, MathF.Abs(p.Velocity.Y) * .15f, p.Velocity.Z * .3f); p.Spin *= .3f; }
            }
    }

    void Prepare(DebrisRenderer renderer, Prepared prepared)
    {
        if (prepared.Faulted) return;
        prepared.Ready = true;
        try
        {
            if (!organs.IsCompletedSuccessfully) throw organs.Exception?.GetBaseException() ?? new InvalidOperationException("no organs");
            // The renderer finds a mesh file by name: the reserved names resolve to the generated halves.
            if (find.GetValue(renderer) is Func<string, string?> original && original.Target is not Resolver)
                find.SetValue(renderer, (Func<string, string?>)new Resolver(original).Find);
            var context = (IGpuContext)gpuContext.GetValue(renderer)!;
            context.EnsureFrame();
            var cache = (IDictionary)textures.GetValue(renderer)!;
            foreach (var tissue in Enum.GetValues<Tissue>())
            {
                string name = TextureName(tissue);
                if (cache.Contains(name)) continue;
                var image = rgba8.Invoke(null, [context, 32, 16, TissuePixels(tissue), true, false, name]);
                if (image is not IDisposable resource) throw new InvalidOperationException("Organ texture upload failed.");
                // The stock DebrisRenderer owns the texture from here and releases it with its cache.
                try { cache[name] = textureConstructor.Invoke([context, image]); }
                catch { resource.Dispose(); throw; }
            }
            foreach (var organ in organs.Result)
            {
                var extents = new Vector3[2];
                bool ok = true;
                for (int half = 0; half < 2 && ok; half++)
                    ok = renderer.Extent(organ.Halves[half]) is { } extent && float.IsFinite(extent.LengthSquared()) && (extents[half] = extent) != default;
                if (ok) prepared.Organs.Add((organ, extents));
            }
            if (trace) Console.WriteLine($"Brutality stock flying organs prepared organs={prepared.Organs.Count}");
        }
        catch (Exception error)
        {
            prepared.Faulted = true;
            Console.WriteLine($"Brutality stock flying organs unavailable: {error.GetBaseException().Message}");
        }
    }

    sealed class Resolver(Func<string, string?> original)
    {
        public string? Find(string name) => name.StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase) ? PathPrefix + name : original(name);
    }

    static string TextureName(Tissue tissue) => "__brutality_organ_tissue_" + tissue;

    // ---- Building the organs (worker) ----

    static Organ[] BuildOrgans(string path)
    {
        IReadOnlyList<AnatomyBatch> batches;
        using (var stream = File.OpenRead(path)) batches = AnatomyFile.Read(stream);
        var result = new List<Organ>();
        foreach (var batch in batches)
        {
            if (batch.Layer != 4) continue;
            int region = batch.Bone switch { "Bip01 Spine2" => 0, "Bip01 Spine1" => 1, "Bip01 Pelvis" => 2, _ => -1 };
            if (region < 0) continue;
            var components = Components(batch.Vertices).Where(c => c.Count >= 900).OrderByDescending(c => c.Count).ToList();
            for (int c = 0; c < components.Count; c++)
            {
                // The chest's largest piece is the heart, the rest its lungs.
                var tissue = region switch { 0 => c == 0 ? Tissue.Heart : Tissue.Lung, 1 => Tissue.Liver, _ => Tissue.Bowel };
                if (Halve(batch.Vertices, components[c], tissue, region, result.Count) is { } organ) result.Add(organ);
            }
        }
        return [.. result];
    }

    /// <summary>The organ layer's triangles grouped by shared corners (welded by position): one group per organ.</summary>
    static List<List<int>> Components(AnatomyVertex[] vertices)
    {
        var ids = new int[vertices.Length];
        var weld = new Dictionary<(int, int, int), int>();
        for (int i = 0; i < vertices.Length; i++)
        {
            var p = vertices[i].Position;
            var key = ((int)MathF.Round(p.X * 1000), (int)MathF.Round(p.Y * 1000), (int)MathF.Round(p.Z * 1000));
            if (!weld.TryGetValue(key, out ids[i])) weld.Add(key, ids[i] = weld.Count);
        }
        var parent = Enumerable.Range(0, weld.Count).ToArray();
        int Root(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        for (int t = 0; t + 2 < vertices.Length; t += 3)
        {
            int a = Root(ids[t]);
            parent[Root(ids[t + 1])] = a;
            parent[Root(ids[t + 2])] = a;
        }
        var groups = new Dictionary<int, List<int>>();
        for (int t = 0; t + 2 < vertices.Length; t += 3)
        {
            int root = Root(ids[t]);
            if (!groups.TryGetValue(root, out var list)) groups.Add(root, list = []);
            list.Add(t);
        }
        return [.. groups.Values];
    }

    /// <summary>
    /// Cuts the organ through its centre across its longest extent and closes each half with a fan over the cut's rim. Each half is
    /// centred on its own middle (the debris renderer draws a mesh about its centre); <see cref="Organ.Offsets"/> puts it back in place.
    /// </summary>
    static Organ? Halve(AnatomyVertex[] vertices, List<int> triangles, Tissue tissue, int region, int index)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (int t in triangles)
            for (int k = 0; k < 3; k++) { min = Vector3.Min(min, vertices[t + k].Position); max = Vector3.Max(max, vertices[t + k].Position); }
        var centre = (min + max) / 2;
        var size = max - min;
        var normal = size.X >= size.Y && size.X >= size.Z ? Vector3.UnitX : size.Y >= size.Z ? Vector3.UnitY : Vector3.UnitZ;
        // Slightly off the axis, so the face is not a perfect plane of symmetry.
        normal = Vector3.Normalize(normal + new Vector3(.17f, .11f, -.13f));
        float d = -Vector3.Dot(normal, centre);

        var halves = new string[2];
        var offsets = new Vector3[2];
        for (int half = 0; half < 2; half++)
        {
            float keep = half == 0 ? -1 : 1;   // keeps the points whose distance has the sign opposite to keep: half 0 the positive side
            var surface = new List<Vertex>();
            var rim = new List<(Vector3 A, Vector3 B)>();
            foreach (int t in triangles)
                ClipTriangle(vertices[t].Position, vertices[t + 1].Position, vertices[t + 2].Position,
                    vertices[t].Normal, vertices[t + 1].Normal, vertices[t + 2].Normal, normal, d, keep, surface, rim);
            if (surface.Count < 30) return null;
            // The face looks out of the half, towards the side cut away.
            var outward = normal * keep;
            var cut = new List<Vertex>(rim.Count * 3);
            if (rim.Count >= 3)
            {
                var hub = Vector3.Zero;
                foreach (var (a, b) in rim) hub += a + b;
                hub /= rim.Count * 2;
                foreach (var (a, b) in rim)
                {
                    bool facing = Vector3.Dot(Vector3.Cross(a - hub, b - hub), outward) > 0;
                    var (p, q) = facing ? (a, b) : (b, a);
                    cut.Add(Cap(hub, outward, centre, true));
                    cut.Add(Cap(p, outward, centre, false));
                    cut.Add(Cap(q, outward, centre, false));
                }
            }
            var all = new List<Vertex>(surface.Count + cut.Count);
            all.AddRange(surface);
            all.AddRange(cut);
            var bmin = new Vector3(float.MaxValue);
            var bmax = new Vector3(float.MinValue);
            foreach (var v in all) { bmin = Vector3.Min(bmin, v.Position); bmax = Vector3.Max(bmax, v.Position); }
            offsets[half] = (bmin + bmax) / 2 - centre;
            var mesh = MeshCut.FromTriangles(all);
            mesh.SkeletallyAnimated = false;
            string name = $"{NamePrefix}{index}_{half}.mesh";
            lock (generated) generated[name] = mesh;
            halves[half] = name + DebrisPiece.TextureMark + TextureName(tissue);
        }
        return new(halves, offsets, centre, normal, tissue, region);
    }

    static void ClipTriangle(Vector3 a, Vector3 b, Vector3 c, Vector3 na, Vector3 nb, Vector3 nc, Vector3 normal, float d, float keep,
        List<Vertex> output, List<(Vector3, Vector3)> rim)
    {
        Span<Vector3> p = [a, b, c];
        Span<Vector3> n = [na, nb, nc];
        Span<float> s = [(Vector3.Dot(normal, a) + d) * keep, (Vector3.Dot(normal, b) + d) * keep, (Vector3.Dot(normal, c) + d) * keep];
        // Kept where the signed distance is on the kept side (s <= 0 after the sign flip, so keep the "inside" negative).
        int inside = 0;
        for (int i = 0; i < 3; i++) if (s[i] <= 0) inside++;
        if (inside == 3) { output.Add(Surface(a, na)); output.Add(Surface(b, nb)); output.Add(Surface(c, nc)); return; }
        if (inside == 0) return;
        var polygon = new List<(Vector3 P, Vector3 N)>(4);
        var crossings = new List<Vector3>(2);
        for (int i = 0; i < 3; i++)
        {
            int j = (i + 1) % 3;
            if (s[i] <= 0) polygon.Add((p[i], n[i]));
            if (s[i] <= 0 != s[j] <= 0)
            {
                float f = s[i] / (s[i] - s[j]);
                var at = Vector3.Lerp(p[i], p[j], f);
                polygon.Add((at, Vector3.Normalize(Vector3.Lerp(n[i], n[j], f))));
                crossings.Add(at);
            }
        }
        for (int i = 1; i + 1 < polygon.Count; i++)
        {
            output.Add(Surface(polygon[0].P, polygon[0].N));
            output.Add(Surface(polygon[i].P, polygon[i].N));
            output.Add(Surface(polygon[i + 1].P, polygon[i + 1].N));
        }
        if (crossings.Count == 2) rim.Add((crossings[0], crossings[1]));
    }

    // The tissue textures: the organ's outside in the left half (u 0-0.5), its cut flesh in the right (u 0.5-1).
    static Vertex Surface(Vector3 at, Vector3 normal) => new()
    {
        Position = at, Normal = normal, Colour = Vector4.One, Weights = new(1, 0, 0, 0),
        Uv = new(.02f + Fraction(at.X * 1.7f + at.Z * 1.3f) * .46f, Fraction(at.Y * 1.9f + at.Z * .7f)),
    };

    static Vertex Cap(Vector3 at, Vector3 normal, Vector3 centre, bool hub) => new()
    {
        Position = at, Normal = normal, Colour = Vector4.One, Weights = new(1, 0, 0, 0),
        Uv = hub ? new(.75f, .5f) : new(.52f + Fraction((at - centre).Length() * 2.3f) * .46f, Fraction(at.X * 2.1f + at.Y * 1.7f)),
    };

    static float Fraction(float value) => value - MathF.Floor(value);

    static byte[] TissuePixels(Tissue tissue)
    {
        const int width = 32, height = 16;
        // Outside and cut colours: the heart a dark muscle red, the lungs a mottled pink, the liver deep red-brown, the bowels pale pink-tan.
        var (outside, inside) = tissue switch
        {
            Tissue.Heart => ((r: 70, g: 12, b: 14), (r: 96, g: 16, b: 18)),
            Tissue.Lung => ((r: 112, g: 44, b: 50), (r: 98, g: 24, b: 30)),
            Tissue.Liver => ((r: 52, g: 14, b: 12), (r: 72, g: 18, b: 16)),
            _ => ((r: 128, g: 72, b: 64), (r: 104, g: 34, b: 32)),
        };
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                bool cut = x >= width / 2;
                var (r, g, b) = cut ? inside : outside;
                int grain = (x * 13 + y * 29 + x * y * 7) % 17 - 8;
                bool vessel = !cut && (x * 5 + y * 3) % 23 == 0;
                bool fibre = cut && (x + y * 2) % 7 == 0;
                if (vessel) (r, g, b) = (r * 3 / 5, g / 2, b * 4 / 5 + 10);
                if (fibre) (r, g, b) = (r * 4 / 5, g * 4 / 5, b * 4 / 5);
                // The debris shader lights the albedo brightly under the desert sun: the tissue is kept dark.
                (r, g, b) = (r * 11 / 20, g * 11 / 20, b * 11 / 20);
                pixels[i] = (byte)Math.Clamp(r + grain * 2, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(g + grain, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(b + grain, 0, 255);
                pixels[i + 3] = (byte)(cut ? 110 : 150 + grain * 3);
            }
        return pixels;
    }

    static float Next(ref ulong value) => RobotVisualRandom.Next(ref value);
}
