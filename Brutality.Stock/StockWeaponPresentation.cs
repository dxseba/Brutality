using Meitou.Game.Host;
using Meitou.Game.Rendering.Frame;
using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Meitou.Brutality.Rendering;
using Meitou.Data.Characters;
using Meitou.Data.Ogre;
using Meitou.Data.Textures;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Brutality;

/// <summary>Builds a stock character look with only the actually stained weapon mesh replaced.</summary>
internal sealed class StockWeaponPresentation
{
    // The native renderer retains its uploaded assets. Leave most of the shared mesh budget for severed bodies.
    const int MaximumVariants = 24;
    static StockWeaponPresentation? installed;
    readonly ConditionalWeakTable<object, Display> displays = new();
    readonly ConditionalWeakTable<WeaponStainCharacter, Request> requests = new();
    readonly Func<object, object?> session, contentAssets, graphicsOptions, loadedAssets, assetParts, rendererGet, rigsGet;
    readonly Func<object, bool> blood;
    readonly List<long> staleKeys = [];
    readonly HashSet<long> visibleKeys = [];
    readonly HashSet<Key> activeVariantKeys = [];
    readonly bool trace = Environment.GetEnvironmentVariable("MEITOU_BRUTALITY_TRACE_HITS") == "1";

    readonly record struct Key(CharacterAppearance Original, string Pigments);
    sealed record Request(Key Key, IReadOnlyList<WeaponStainAttachment> Stains);
    sealed record Variant(CharacterAppearance Look, long StagingKey)
    {
        public bool Ready;
    }
    sealed record Prior(Request Request, Variant Variant);
    sealed record Pending(Request Request, Task<IReadOnlyList<(CharacterPart Part, OgreMesh Mesh)>> Work, CancellationTokenSource Cancel);
    sealed class Display(World world, object renderer, AssetLocator assets)
    {
        public readonly World World = world;
        public readonly object Renderer = renderer;
        public readonly Dictionary<Key, Variant?> Variants = [];
        public readonly Dictionary<Key, long> Touched = [];
        public long Clock;
        public readonly Dictionary<long, Prior> Shown = [];
        public readonly Dictionary<long, WeaponStainCharacter> ByKey = [];
        public readonly Lazy<WeaponBloodGeometry> Geometry = new(() => new(LoadSplatter(assets), StockWeaponWetness.Enabled));
        public WeaponBloodFrame? Frame;
        public Pending? Pending;
        public long Serial;
    }

    StockWeaponPresentation(Type host, Type characters)
    {
        session = StockHostParts.FieldOf<object?>(Field(host, "Session"));
        contentAssets = StockHostParts.FieldOf<object?>(AccessTools.GetDeclaredFields(host).Single(field => field.FieldType == typeof(AssetLocator)));
        var optionsInfo = AccessTools.GetDeclaredFields(host).Single(f => f.FieldType.Name == "WorldOptions");
        graphicsOptions = StockHostParts.FieldOf<object?>(optionsInfo);
        blood = StockHostParts.FieldOf<bool>(Field(optionsInfo.FieldType, "MeitouBlood"));
        rendererGet = StockHostParts.Getter0<object?>(AccessTools.PropertyGetter(host, "ActiveCharacters") ?? throw new MissingMethodException("GameHost.ActiveCharacters"));
        rigsGet = StockHostParts.Getter0<object?>(AccessTools.PropertyGetter(characters, "Rigs") ?? throw new MissingMethodException("CharacterRenderer.Rigs"));
        var assetsInfo = Field(characters, "_assets");
        loadedAssets = StockHostParts.FieldOf<object?>(assetsInfo);
        assetParts = StockHostParts.FieldOf<object?>(Field(assetsInfo.FieldType.GetGenericArguments()[1], "Parts"));
    }

    internal static bool Install(ModContext context)
    {
        if (!StockHeadMeshes.Install(context)) return false;
        var host = AccessTools.TypeByName("Meitou.Game.GameHost") ?? throw new TypeLoadException("GameHost");
        var characters = AccessTools.TypeByName("Meitou.Game.Rendering.Characters.CharacterRenderer") ?? throw new TypeLoadException("CharacterRenderer");
        var hooks = new StockWeaponPresentation(host, characters);
        context.Harmony.Patch(StockHostParts.Method("FillDrawListCore", typeof(CharacterDrawList)),
            postfix: new HarmonyMethod(typeof(StockWeaponPresentation), nameof(DrawListed)));
        context.Harmony.Patch(Method(host, "Run"),
            finalizer: new HarmonyMethod(typeof(StockWeaponPresentation), nameof(HostFinished)));
        installed = hooks;
        return true;
    }

    static FieldInfo Field(Type type, string name) =>
        AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);
    static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.Name, name);
    static void DrawListed(object __instance, CharacterDrawList list) => installed?.Draw(StockHostParts.Host(__instance), list);
    static void HostFinished(object __instance) => installed?.Reset(__instance);

    void Draw(object host, CharacterDrawList list)
    {
        if (session(host) is not WorldSession shown) return;
        displays.TryGetValue(host, out var display);
        if (display is not null && !ReferenceEquals(display.World, shown.World))
        {
            Reset(host);
            display = null;
        }
        if (graphicsOptions(host) is not { } options || !blood(options)
            || WeaponBloodState.For(shown.World)?.FrameAt(shown.ShownTick) is not { Characters.Count: > 0 } frame
            || rendererGet(host) is not { } chars || contentAssets(host) is not AssetLocator assets)
            return;

        if (display is not null && !ReferenceEquals(display.Renderer, chars))
        {
            Reset(host);
            display = null;
        }
        display ??= displays.GetValue(host, _ => new(shown.World, chars, assets));
        display.Clock++;
        FinishPaint(display);
        if (!ReferenceEquals(display.Frame, frame))
        {
            display.Frame = frame;
            display.ByKey.Clear();
            foreach (var (owner, stain) in frame.Characters)
                display.ByKey.Add(StockHostParts.DrawKey(host, owner), stain);
            staleKeys.Clear();
            foreach (long key in display.Shown.Keys)
                if (!display.ByKey.ContainsKey(key)) staleKeys.Add(key);
            foreach (long key in staleKeys) display.Shown.Remove(key);
            staleKeys.Clear();
        }
        if (loadedAssets(chars) is not IDictionary loaded) return;

        bool noRoomThisFrame = false;
        int count = list.Items.Count;
        for (int i = 0; i < count; i++)
        {
            var item = list.Items[i];
            if (item.Hidden || !display.ByKey.TryGetValue(item.Key, out var stain)
                || !ReferenceEquals(item.Appearance, stain.Appearance)) continue;
            var request = requests.GetValue(stain, BuildRequest);
            if (request.Stains.Count == 0) continue;
            if (display.Variants.TryGetValue(request.Key, out var variant))
            {
                display.Touched[request.Key] = display.Clock;
                if (variant is not null && IsReady(display, request.Key, variant, loaded))
                {
                    display.Shown[item.Key] = new(request, variant);
                    list.Items[i] = item with { Appearance = variant.Look };
                    continue;
                }
                if (variant is not null && display.Variants[request.Key] is not null)
                    list.Add(item with { Key = variant.StagingKey, Appearance = variant.Look, Hidden = true });
            }
            // Check CanCreate and Rigs before evicting so a blocked paint does not drop a cached look.
            // Once eviction returns false, no remaining item on this frame can free a protected slot.
            else if (display.Pending is null && !noRoomThisFrame
                && StockHeadMeshes.CanCreate && rigsGet(chars) is CharacterRigs stockRigs)
            {
                if (!MakeRoomForVariant(display, list, count))
                    noRoomThisFrame = true;
                else
                {
                    var cancel = new CancellationTokenSource();
                    var geometry = display.Geometry;
                    var token = cancel.Token;
                    display.Pending = new(request, Task.Run(() => Paint(request, stockRigs, geometry.Value, token), token), cancel);
                }
            }
            if (display.Shown.TryGetValue(item.Key, out var prior) && SameItems(prior.Request, request))
                list.Items[i] = item with { Appearance = prior.Variant.Look };
        }
    }

    bool IsReady(Display display, Key key, Variant variant, IDictionary loaded)
    {
        if (variant.Ready) return true;
        if (!loaded.Contains(variant.Look)) return false;
        if (loaded[variant.Look] is { } asset && assetParts(asset) is ICollection parts
            && parts.Count == variant.Look.Parts.Count + 1)
        {
            variant.Ready = true;
            if (trace) Console.WriteLine($"Brutality stock weapon stain mesh ready body={key.Original.BodyMesh}");
            return true;
        }
        StockHeadMeshes.Retire(variant.Look);
        display.Variants[key] = null;
        return false;
    }

    void FinishPaint(Display display)
    {
        if (display.Pending is not { Work.IsCompleted: true } pending) return;
        display.Pending = null;
        pending.Cancel.Dispose();
        CharacterAppearance? variant = pending.Work.IsCompletedSuccessfully && pending.Work.Result is { Count: > 0 } parts
            ? StockHeadMeshes.CreateWeapon(pending.Request.Key.Original, parts) : null;
        if (trace && pending.Work.Exception is { } fault)
            Console.WriteLine($"Brutality stock weapon stain paint unavailable: {fault.GetBaseException().Message}");
        else _ = pending.Work.Exception;
        display.Variants.Add(pending.Request.Key, variant is null ? null : new(variant, long.MinValue | (1L << 51) | ++display.Serial));
        display.Touched[pending.Request.Key] = display.Clock;
    }

    /// <summary>True when a new variant slot is free; at the cap, evicts the least recently used variant not visible this frame and retires it.</summary>
    bool MakeRoomForVariant(Display display, CharacterDrawList list, int visibleCount)
    {
        if (display.Variants.Count < MaximumVariants) return true;
        visibleKeys.Clear();
        activeVariantKeys.Clear();
        int limit = Math.Min(visibleCount, list.Items.Count);
        for (int i = 0; i < limit; i++)
        {
            var item = list.Items[i];
            if (item.Hidden) continue;
            visibleKeys.Add(item.Key);
            if (display.ByKey.TryGetValue(item.Key, out var stain) && ReferenceEquals(item.Appearance, stain.Appearance)
                && requests.TryGetValue(stain, out var req))
                activeVariantKeys.Add(req.Key);
        }
        foreach (var pair in display.Shown)
            if (visibleKeys.Contains(pair.Key))
                activeVariantKeys.Add(pair.Value.Request.Key);

        bool found = false;
        Key oldestKey = default;
        Variant? oldestVariant = null;
        long oldestStamp = long.MaxValue;
        foreach (var pair in display.Variants)
        {
            if (activeVariantKeys.Contains(pair.Key)) continue;
            long stamp = display.Touched.GetValueOrDefault(pair.Key, 0);
            if (stamp == display.Clock) continue;
            if (stamp < oldestStamp) { found = true; oldestStamp = stamp; oldestKey = pair.Key; oldestVariant = pair.Value; }
        }
        visibleKeys.Clear();
        activeVariantKeys.Clear();
        if (!found) return false;
        display.Variants.Remove(oldestKey);
        display.Touched.Remove(oldestKey);
        // Drop off-screen Shown entries referencing the evicted variant so a returning character cannot fall back to a retired look.
        staleKeys.Clear();
        foreach (var pair in display.Shown)
            if (EqualityComparer<Key>.Default.Equals(pair.Value.Request.Key, oldestKey))
                staleKeys.Add(pair.Key);
        foreach (long key in staleKeys) display.Shown.Remove(key);
        staleKeys.Clear();
        if (oldestVariant is not null) StockHeadMeshes.Retire(oldestVariant.Look);
        return true;
    }

    void Reset(object host)
    {
        if (!displays.TryGetValue(host, out var display)) return;
        displays.Remove(host);
        foreach (var variant in display.Variants.Values)
            if (variant is not null) StockHeadMeshes.Retire(variant.Look);
        if (display.Pending is not { } pending) return;
        pending.Cancel.Cancel();
        _ = pending.Work.ContinueWith(task =>
        {
            _ = task.Exception;
            pending.Cancel.Dispose();
        }, TaskScheduler.Default);
    }

    static Request BuildRequest(WeaponStainCharacter stain)
    {
        var parts = stain.Appearance.Parts;
        var selected = new List<WeaponStainAttachment>();
        var pigment = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Field == "sheath" || part.Point == "back2"
                || part.Field != "bare sword" && part.Record.GetPath("bare sword").Length > 0) continue;
            foreach (var source in stain.Parts)
            {
                if (!ReferenceEquals(source.SourcePart, part)) continue;
                var value = Quantize(source.Blood, out int bucket);
                pigment.Append(i).Append('/').Append(bucket).Append(';');
                selected.Add(source with { Blood = value, Revision = bucket });
                break;
            }
        }
        return new(new(stain.Appearance, pigment.ToString()), selected);
    }

    internal static Vector4 Quantize(Vector4 colour, out int bucket)
    {
        int red = (int)MathF.Round(colour.X * 15), green = (int)MathF.Round(colour.Y * 15), blue = (int)MathF.Round(colour.Z * 15);
        int amount = Math.Clamp((int)MathF.Ceiling(colour.W * 6), 1, 6);
        bucket = (red << 12) | (green << 8) | (blue << 4) | amount;
        return new(red / 15f, green / 15f, blue / 15f, amount / 6f);
    }

    static bool SameItems(Request old, Request current)
    {
        if (!ReferenceEquals(old.Key.Original, current.Key.Original) || old.Stains.Count != current.Stains.Count) return false;
        for (int i = 0; i < old.Stains.Count; i++)
            if (!ReferenceEquals(old.Stains[i].Item, current.Stains[i].Item)
                || !ReferenceEquals(old.Stains[i].SourcePart, current.Stains[i].SourcePart)) return false;
        return true;
    }

    static IReadOnlyList<(CharacterPart Part, OgreMesh Mesh)> Paint(Request request, CharacterRigs rigs, WeaponBloodGeometry geometry, CancellationToken cancellation)
    {
        var result = new List<(CharacterPart Part, OgreMesh Mesh)>(request.Stains.Count);
        foreach (var stain in request.Stains)
        {
            cancellation.ThrowIfCancellationRequested();
            if (rigs.FindMesh(stain.SourcePart.Mesh) is not { } path) continue;
            try
            {
                var source = OgreMeshReader.ReadFile(path);
                var painted = geometry.Paint(source, stain);
                if (!ReferenceEquals(painted, source)) result.Add((stain.SourcePart, painted));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or OgreFormatException or UnauthorizedAccessException) { }
        }
        return result;
    }

    internal static RgbaImage? LoadSplatter(AssetLocator assets)
    {
        if (assets.Find("bloody.png") is not { } path) return null;
        try { return TextureLoader.LoadFile(path, allMips: false).Levels[0]; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }
}
