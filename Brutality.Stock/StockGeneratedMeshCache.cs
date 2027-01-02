using Meitou.Game.Rendering.Gpu;
using Meitou.Game.Rendering.Frame;
using System.Collections;
using System.Numerics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Modding;

namespace Meitou.Brutality;

/// <summary>Evicts retired generated looks through the stock render thread, after their native preparation has finished.</summary>
internal sealed class StockGeneratedMeshCache
{
    const int RetirePerUpdate = 8;
    static StockGeneratedMeshCache? installed;
    static readonly bool trace = Environment.GetEnvironmentVariable("MEITOU_BRUTALITY_TRACE_HITS") == "1";
    readonly object sync = new();
    readonly List<Cache> caches = [];
    readonly ConditionalWeakTable<object, Cache> byContent = new();
    readonly ConditionalWeakTable<object, MorphPool> morphs = new();
    readonly Func<object, object?> content, assets, states, bodyHeights, portraits, nativeMeshes, prepared, fetching, close, setupMap;
    readonly Func<object, object?> stateAsset, portraitAsset, gpuMesh, gpuParts, vertices, indices, knownMorphs, morphGpu, draws, rig, morphArena;
    readonly Action<object, object?>? stateAssetSet;
    readonly Func<object, Array> live;
    readonly Func<object, int> liveCount;
    readonly Func<object, long> meshGpuBytes, meshBytes;
    readonly Action<object, long>? meshBytesSet;
    readonly Func<object, int, int>? reserveMorphs;
    readonly Action<object, int, Vector4[]>? writeMorphs;
    readonly Action<object, HashSet<string>, List<object>> collectNativeKeys, collectPreparedKeys;
    readonly Action<object, object> removeFetching;
    readonly Type morphArenaType;
    readonly HashSet<CharacterAppearance> cleanCurrentLooks = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<string> cleanCurrentPaths = new(StringComparer.OrdinalIgnoreCase);
    readonly List<CharacterAppearance> cleanRetiredLooks = [];
    readonly List<PendingPath> cleanRetiredPaths = [];
    readonly HashSet<string> clearPathSelection = new(StringComparer.OrdinalIgnoreCase);
    readonly List<object> clearPendingKeys = [], clearLoadedKeys = [], clearShownKeys = [];
    readonly HashSet<object> clearRemovedAssets = new(ReferenceEqualityComparer.Instance);
    volatile bool faulted;

    internal readonly record struct Reclaimed(string Path, long Bytes);
    sealed class PendingPath(Reclaimed mesh)
    {
        public readonly Reclaimed Mesh = mesh;
        public int References;
    }
    sealed class Cache(object owner)
    {
        public readonly WeakReference<object> Content = new(owner);
        public readonly HashSet<CharacterAppearance> Looks = new(ReferenceEqualityComparer.Instance);
        public readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<Task> Workers = [];
        public readonly List<CharacterAppearance> RetiredLooks = [];
        public readonly List<PendingPath> RetiredPaths = [];
    }
    sealed class MorphPool
    {
        public readonly Dictionary<string, List<(string Key, Slot Slot)>> Active = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<int, Queue<(int Start, long Fence)>> Free = [];
    }
    readonly record struct Slot(int Start, int Capacity);

    StockGeneratedMeshCache(Type type, Type renderer)
    {
        content = StockHostParts.FieldOf<object?>(Field(renderer, "_content"));
        assets = StockHostParts.FieldOf<object?>(Field(renderer, "_assets"));
        draws = PropertyOf<object?>(Property(renderer, "Draws"));
        var statesInfo = Field(renderer, "_states");
        states = StockHostParts.FieldOf<object?>(statesInfo);
        var assetInfo = Field(statesInfo.FieldType.GetGenericArguments()[1], "Asset");
        stateAsset = StockHostParts.FieldOf<object?>(assetInfo);
        stateAssetSet = FieldSetOf<object?>(assetInfo);
        bodyHeights = StockHostParts.FieldOf<object?>(Field(renderer, "_bodyHeights"));
        var portraitsInfo = Field(renderer, "_portraitShown");
        portraits = StockHostParts.FieldOf<object?>(portraitsInfo);
        portraitAsset = PropertyOf<object?>(Property(portraitsInfo.FieldType.GetGenericArguments()[1], "Asset"));
        live = StockHostParts.FieldOf<Array>(Field(renderer, "_live"));
        liveCount = StockHostParts.FieldOf<int>(Field(renderer, "_liveCount"));
        var nativeInfo = Field(type, "_meshes");
        var preparedInfo = Field(type, "_prepared");
        nativeMeshes = StockHostParts.FieldOf<object?>(nativeInfo);
        prepared = StockHostParts.FieldOf<object?>(preparedInfo);
        collectNativeKeys = BuildCollector(nativeInfo.FieldType);
        collectPreparedKeys = BuildCollector(preparedInfo.FieldType);
        var fetchingInfo = Field(type, "_fetching");
        fetching = StockHostParts.FieldOf<object?>(fetchingInfo);
        removeFetching = BuildKeyRemover(fetchingInfo.FieldType);
        close = StockHostParts.FieldOf<object?>(Field(type, "_closeUp"));
        rig = PropertyOf<object?>(Property(type, "Rigs"));
        setupMap = StockHostParts.FieldOf<object?>(Field(typeof(CharacterRigs), "_setups"));
        var meshBytesInfo = Property(type, "MeshBytes");
        meshBytes = PropertyOf<long>(meshBytesInfo);
        meshBytesSet = PropertySetOf<long>(meshBytesInfo);
        var gpuInfo = Property(nativeInfo.FieldType.GetGenericArguments()[1], "Gpu");
        gpuMesh = PropertyOf<object?>(gpuInfo);
        meshGpuBytes = StockHostParts.FieldOf<long>(Field(gpuInfo.PropertyType, "Bytes"));
        var gpuPartsInfo = Property(gpuInfo.PropertyType, "Parts");
        gpuParts = PropertyOf<object?>(gpuPartsInfo);
        var part = gpuPartsInfo.PropertyType.GetGenericArguments()[0];
        vertices = StockHostParts.FieldOf<object?>(Field(part, "Vertices"));
        indices = StockHostParts.FieldOf<object?>(Field(part, "Indices"));
        var morphInfo = Property(type, "Morphs");
        morphArena = PropertyOf<object?>(morphInfo);
        var morph = morphArenaType = morphInfo.PropertyType;
        knownMorphs = StockHostParts.FieldOf<object?>(Field(morph, "_known"));
        morphGpu = StockHostParts.FieldOf<object?>(Field(morph, "_gpu"));
        reserveMorphs = Method1<int, int>(Method(morph, "Reserve", typeof(int)));
        writeMorphs = Action2<int, Vector4[]>(Method(morph, "Write", typeof(int), typeof(Vector4[])));
    }

    static Action<object, object> BuildKeyRemover(Type type)
    {
        if (typeof(IDictionary).IsAssignableFrom(type))
            return static (dict, key) => ((IDictionary)dict).Remove(key);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>))
        {
            var remove = type.GetMethod("Remove", [type.GetGenericArguments()[0]])
                ?? throw new MissingMethodException(type.Name, "Remove");
            var fn = Method1<object, bool>(remove);
            return (dict, key) => _ = fn(dict, key);
        }
        throw new InvalidOperationException($"{type.Name} is not a detached-look cache");
    }

    static Action<object, HashSet<string>, List<object>> BuildCollector(Type dictType)
    {
        if (!dictType.IsGenericType || dictType.GetGenericArguments().Length != 2)
            throw new InvalidOperationException($"{dictType.Name} is not a two-argument dictionary");
        var args = dictType.GetGenericArguments();
        var keyType = args[0];
        var valueType = args[1];
        var pathMember = (MemberInfo?)keyType.GetField("Item1") ?? keyType.GetProperty("Item1")
            ?? throw new MissingMemberException(keyType.Name, "Item1");
        var key = Expression.Parameter(keyType, "key");
        Expression pathValue = pathMember is FieldInfo field ? Expression.Field(key, field) : Expression.Property(key, (PropertyInfo)pathMember);
        var pathLambdaType = typeof(Func<,>).MakeGenericType(keyType, typeof(string));
        var pathOf = Expression.Lambda(pathLambdaType, pathValue, key).Compile();
        var collect = typeof(StockGeneratedMeshCache).GetMethod(nameof(CollectKeys), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(keyType, valueType);
        var dict = Expression.Parameter(typeof(object), "dict");
        var selected = Expression.Parameter(typeof(HashSet<string>), "selected");
        var into = Expression.Parameter(typeof(List<object>), "into");
        var pairType = typeof(KeyValuePair<,>).MakeGenericType(keyType, valueType);
        var entries = Expression.Convert(Expression.Convert(dict, dictType),
            typeof(IEnumerable<>).MakeGenericType(pairType));
        var call = Expression.Call(collect, entries, Expression.Constant(pathOf, pathLambdaType), selected, into);
        return Expression.Lambda<Action<object, HashSet<string>, List<object>>>(call, dict, selected, into).Compile();
    }

    static void CollectKeys<TKey, TValue>(IEnumerable<KeyValuePair<TKey, TValue>> entries, Func<TKey, string> pathOf,
        HashSet<string> selected, List<object> into)
    {
        foreach (var entry in entries)
            if (selected.Contains(pathOf(entry.Key))) into.Add(entry.Key!);
    }

    internal static void Install(ModContext context, Type content)
    {
        var applied = new List<(MethodInfo Target, MethodInfo Callback)>();
        string step = "resolve stock cache members";
        try
        {
            var renderer = content.Assembly.GetType("Meitou.Game.Rendering.Characters.CharacterRenderer", true)!;
            var hook = new StockGeneratedMeshCache(content, renderer);
            var start = AccessTools.Method(content, "Start", [typeof(CharacterAppearance), typeof(bool), typeof(bool), typeof(bool)])
                ?? Method(content, "Start", typeof(CharacterAppearance), typeof(bool), typeof(bool));
            // Build has a filtered catch whose IL the pinned Harmony version cannot rewrite. AssetFor also covers synchronous stills.
            var asset = Method(renderer, AccessTools.Method(renderer, "BuildAsset") is null ? "AssetFor" : "BuildAsset", typeof(CharacterInstance).MakeByRefType(), typeof(Vector3), typeof(float),
                typeof(int).MakeByRefType(), typeof(double).MakeByRefType());
            var morph = Method(hook.morphArenaType, "Add", typeof(string), typeof(Vector4[]));
            var update = Method(renderer, "Update", typeof(Vector3));
            var dispose = Method(content, nameof(IDisposable.Dispose));
            Apply(start, nameof(Started));
            Apply(asset, nameof(AssetRequested), prefix: true);
            Apply(morph, nameof(Morph), prefix: true);
            Apply(update, nameof(Updated));
            Apply(dispose, nameof(Disposed));
            installed = hook;
            context.Log("Brutality stock generated mesh recycling initialized");
        }
        catch (Exception error)
        {
            installed = null;
            for (int index = applied.Count - 1; index >= 0; index--)
            {
                var (target, callback) = applied[index];
                try
                {
                    if (Harmony.GetPatchInfo(target) is { } info
                        && info.Prefixes.Concat(info.Postfixes).Any(patch => patch.PatchMethod == callback))
                        context.Harmony.Unpatch(target, callback);
                }
                catch (Exception rollback)
                {
                    context.Log($"Brutality stock recycler could not roll back {target.Name}: {rollback.GetBaseException().Message}");
                }
            }
            context.Log($"Brutality stock generated mesh recycling unavailable at {step}: {error.GetBaseException().Message}");
        }

        void Apply(MethodInfo target, string name, bool prefix = false)
        {
            step = $"{target.DeclaringType?.Name}.{target.Name}";
            var callback = typeof(StockGeneratedMeshCache).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeof(StockGeneratedMeshCache).Name, name);
            applied.Add((target, callback));
            var patch = new HarmonyMethod(callback);
            context.Harmony.Patch(target, prefix: prefix ? patch : null, postfix: prefix ? null : patch);
        }
    }

    static Expression Cast(Expression value, Type type) => value.Type == type ? value : Expression.Convert(value, type);

    static Func<object, T> PropertyOf<T>(PropertyInfo prop)
    {
        var getter = prop.GetMethod ?? throw new MissingMethodException(prop.DeclaringType?.Name, prop.Name);
        var target = Expression.Parameter(typeof(object), "instance");
        var call = Expression.Call(Expression.Convert(target, getter.DeclaringType!), getter);
        return Expression.Lambda<Func<object, T>>(Cast(call, typeof(T)), target).Compile();
    }

    static Action<object, T> PropertySetOf<T>(PropertyInfo prop)
    {
        var setter = prop.SetMethod ?? throw new MissingMethodException(prop.DeclaringType?.Name, prop.Name);
        var target = Expression.Parameter(typeof(object), "instance");
        var value = Expression.Parameter(typeof(T), "value");
        var call = Expression.Call(Expression.Convert(target, setter.DeclaringType!), setter, Cast(value, setter.GetParameters()[0].ParameterType));
        return Expression.Lambda<Action<object, T>>(call, target, value).Compile();
    }

    static Action<object, T> FieldSetOf<T>(FieldInfo field)
    {
        var target = Expression.Parameter(typeof(object), "instance");
        var value = Expression.Parameter(typeof(T), "value");
        var body = Expression.Assign(Expression.Field(Expression.Convert(target, field.DeclaringType!), field), Cast(value, field.FieldType));
        return Expression.Lambda<Action<object, T>>(body, target, value).Compile();
    }

    static Func<object, TArg, TResult> Method1<TArg, TResult>(MethodInfo method)
    {
        var target = Expression.Parameter(typeof(object), "target");
        var arg = Expression.Parameter(typeof(TArg), "arg1");
        var call = Expression.Call(Expression.Convert(target, method.DeclaringType!), method, Cast(arg, method.GetParameters()[0].ParameterType));
        return Expression.Lambda<Func<object, TArg, TResult>>(Cast(call, typeof(TResult)), target, arg).Compile();
    }

    static Action<object, T1, T2> Action2<T1, T2>(MethodInfo method)
    {
        var target = Expression.Parameter(typeof(object), "target");
        var a1 = Expression.Parameter(typeof(T1), "arg1");
        var a2 = Expression.Parameter(typeof(T2), "arg2");
        var parameters = method.GetParameters();
        var call = Expression.Call(Expression.Convert(target, method.DeclaringType!), method, Cast(a1, parameters[0].ParameterType), Cast(a2, parameters[1].ParameterType));
        return Expression.Lambda<Action<object, T1, T2>>(call, target, a1, a2).Compile();
    }

    static FieldInfo Field(Type type, string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);
    static PropertyInfo Property(Type type, string name) => AccessTools.Property(type, name) ?? throw new MissingMemberException(type.Name, name);
    static MethodInfo Method(Type type, string name, params Type[] args) => AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name);
    static void Started(object __instance, CharacterAppearance c, Task? __result) => installed?.Track(__instance, c, __result);
    static void AssetRequested(object __instance, in CharacterInstance inst)
    {
        if (installed is not { faulted: false } hook || !StockHeadMeshes.HasGeneratedPath(inst.Appearance)
            || hook.content(__instance) is not { } owner) return;
        hook.Track(owner, inst.Appearance, null);
    }
    static void Updated(object __instance)
    {
        if (installed is not { faulted: false } hook) return;
        try { hook.Clean(__instance); }
        catch (Exception error)
        {
            hook.faulted = true;
            Console.Error.WriteLine($"Brutality stopped recycling stock mesh caches: {error.GetBaseException().Message}");
        }
    }
    static void Disposed(object __instance) => installed?.Forget(__instance);

    void Track(object owner, CharacterAppearance look, Task? worker)
    {
        if (faulted || !StockHeadMeshes.HasGeneratedPath(look)) return;
        lock (sync)
        {
            if (!byContent.TryGetValue(owner, out var cache))
            {
                cache = new(owner);
                byContent.Add(owner, cache);
                caches.Add(cache);
            }
            if (cache.Looks.Add(look)) StockHeadMeshes.AddGeneratedPaths(look, cache.Paths);
            if (worker is { IsCompleted: false })
            {
                cache.Workers.RemoveAll(task => task.IsCompleted);
                cache.Workers.Add(worker);
            }
        }
    }

    /// <returns>False when the recycler is not running, so nothing will report the meshes recycled.</returns>
    internal static bool Retire(CharacterAppearance look, IReadOnlyList<Reclaimed> paths)
    {
        if (installed is not { faulted: false } hook) return false;   // Preserve the conservative process ceiling without the native seam.
        lock (hook.sync)
        {
            for (int i = hook.caches.Count - 1; i >= 0; i--)
            {
                var cache = hook.caches[i];
                if (!cache.Content.TryGetTarget(out _)) { hook.Release(cache); continue; }
                if (cache.Looks.Remove(look)) cache.RetiredLooks.Add(look);
            }
            for (int p = 0; p < paths.Count; p++)
            {
                var path = paths[p];
                var pending = new PendingPath(path);
                for (int c = 0; c < hook.caches.Count; c++)
                {
                    var cache = hook.caches[c];
                    if (!cache.Paths.Remove(path.Path)) continue;
                    pending.References++;
                    cache.RetiredPaths.Add(pending);
                }
                if (pending.References == 0) StockHeadMeshes.Recycled(path);
            }
        }
        return true;
    }

    void Clean(object renderer)
    {
        if (content(renderer) is not { } owner || !byContent.TryGetValue(owner, out var cache)
            || draws(renderer) is not CharacterDrawList list) return;
        lock (sync)
        {
            if (cache.RetiredLooks.Count == 0 && cache.RetiredPaths.Count == 0) return;
            cache.Workers.RemoveAll(task => task.IsCompleted);
            if (cache.Workers.Count != 0) return;
            try
            {
                cleanCurrentLooks.Clear();
                cleanRetiredLooks.Clear();
                cleanRetiredPaths.Clear();
                cleanCurrentPaths.Clear();
                // Update has rebuilt the list for this frame. Do not dispose anything it can still draw or blend.
                var items = list.Items;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (StockHeadMeshes.HasGeneratedPath(item.Appearance)) cleanCurrentLooks.Add(item.Appearance);
                    if (item.BlendFrom is { } from && StockHeadMeshes.HasGeneratedPath(from)) cleanCurrentLooks.Add(from);
                }
                var distant = list.Distant;
                for (int i = 0; i < distant.Count; i++)
                {
                    var item = distant[i];
                    if (StockHeadMeshes.HasGeneratedPath(item.Appearance)) cleanCurrentLooks.Add(item.Appearance);
                    if (item.BlendFrom is { } from && StockHeadMeshes.HasGeneratedPath(from)) cleanCurrentLooks.Add(from);
                }
                for (int i = cache.RetiredLooks.Count - 1; i >= 0 && cleanRetiredLooks.Count < RetirePerUpdate; i--)
                {
                    var look = cache.RetiredLooks[i];
                    if (cleanCurrentLooks.Contains(look)) continue;
                    cleanRetiredLooks.Add(look);
                    cache.RetiredLooks.RemoveAt(i);
                }
                if (cleanRetiredLooks.Count > 0) ClearLooks(renderer, owner, cleanRetiredLooks);
                // The earlier frame's cached assets may retain these buffers until their looks have also been retired.
                if (cache.RetiredLooks.Count != 0) return;
                foreach (var look in cleanCurrentLooks) StockHeadMeshes.AddGeneratedPaths(look, cleanCurrentPaths);
                for (int i = cache.RetiredPaths.Count - 1; i >= 0 && cleanRetiredPaths.Count < RetirePerUpdate; i--)
                {
                    var pending = cache.RetiredPaths[i];
                    if (cleanCurrentPaths.Contains(pending.Mesh.Path)) continue;
                    cleanRetiredPaths.Add(pending);
                    cache.RetiredPaths.RemoveAt(i);
                }
                if (cleanRetiredPaths.Count == 0) return;
                ClearPaths(renderer, owner, cleanRetiredPaths);
                for (int i = 0; i < cleanRetiredPaths.Count; i++) Complete(cleanRetiredPaths[i]);
                if (trace) Console.WriteLine($"Brutality stock recycled generated meshes={cleanRetiredPaths.Count}");
            }
            finally
            {
                ClearCleanScratch();
            }
        }

        void ClearCleanScratch()
        {
            cleanCurrentLooks.Clear();
            cleanRetiredLooks.Clear();
            cleanRetiredPaths.Clear();
            cleanCurrentPaths.Clear();
        }
    }

    void ClearLooks(object renderer, object owner, IReadOnlyList<CharacterAppearance> looks)
    {
        var loaded = (IDictionary)assets(renderer)!;
        var jobs = fetching(owner)!;
        var closeUps = (HashSet<CharacterAppearance>)close(owner)!;
        var shapes = (IDictionary)setupMap(rig(owner)!)!;
        clearRemovedAssets.Clear();
        for (int i = 0; i < looks.Count; i++)
        {
            var look = looks[i];
            if (loaded[look] is { } asset) clearRemovedAssets.Add(asset);
            loaded.Remove(look);
            removeFetching(jobs, look);
            closeUps.Remove(look);
            shapes.Remove(look);
        }
        if (clearRemovedAssets.Count == 0) return;
        foreach (object state in ((IDictionary)states(renderer)!).Values)
            if (stateAsset(state) is { } asset && clearRemovedAssets.Contains(asset)) stateAssetSet!(state, null);
        var shown = (IDictionary)portraits(renderer)!;
        clearShownKeys.Clear();
        foreach (object key in shown.Keys)
            if (portraitAsset(shown[key]!) is { } asset && clearRemovedAssets.Contains(asset)) clearShownKeys.Add(key);
        for (int i = 0; i < clearShownKeys.Count; i++) shown.Remove(clearShownKeys[i]);
        clearShownKeys.Clear();
        clearRemovedAssets.Clear();
        var previous = live(renderer);
        int count = liveCount(renderer);
        Array.Clear(previous, count, previous.Length - count);
    }

    void ClearPaths(object renderer, object owner, IReadOnlyList<PendingPath> paths)
    {
        clearPathSelection.Clear();
        for (int i = 0; i < paths.Count; i++) clearPathSelection.Add(paths[i].Mesh.Path);
        var loaded = (IDictionary)nativeMeshes(owner)!;
        var pending = (IDictionary)prepared(owner)!;
        var heights = (IDictionary)bodyHeights(renderer)!;
        clearPendingKeys.Clear();
        collectPreparedKeys(pending, clearPathSelection, clearPendingKeys);
        for (int i = 0; i < clearPendingKeys.Count; i++) pending.Remove(clearPendingKeys[i]);
        clearPendingKeys.Clear();
        clearLoadedKeys.Clear();
        collectNativeKeys(loaded, clearPathSelection, clearLoadedKeys);
        long bytes = 0;
        for (int i = 0; i < clearLoadedKeys.Count; i++)
        {
            object key = clearLoadedKeys[i];
            object? mesh = loaded[key];
            loaded.Remove(key);
            if (mesh is null || gpuMesh(mesh) is not { } gpu) continue;
            bytes += meshGpuBytes(gpu);
            foreach (object part in (IEnumerable)gpuParts(gpu)!)
            {
                ((DeviceBuffer)vertices(part)!).Dispose();
                ((DeviceBuffer)indices(part)!).Dispose();
            }
        }
        clearLoadedKeys.Clear();
        meshBytesSet!(owner, Math.Max(0, meshBytes(owner) - bytes));
        foreach (string path in clearPathSelection) heights.Remove(path);
        if (morphArena(owner) is { } arena && morphs.TryGetValue(arena, out var pool))
        {
            var known = (Dictionary<string, uint>)knownMorphs(arena)!;
            long fence = ((IGpuContext)morphGpu(arena)!).Frame.Number;
            foreach (string path in clearPathSelection)
                if (pool.Active.Remove(path, out var retired))
                    foreach (var (key, slot) in retired)
                    {
                        known.Remove(key);
                        if (!pool.Free.TryGetValue(slot.Capacity, out var free)) pool.Free.Add(slot.Capacity, free = new());
                        free.Enqueue((slot.Start, fence));
                    }
        }
        clearPathSelection.Clear();
    }

    static bool Morph(object __instance, string key, Vector4[] deltas, ref uint __result)
    {
        if (installed is not { faulted: false } hook || deltas.Length == 0 || StockHeadMeshes.MorphPath(key) is not { } path) return true;
        __result = hook.AddMorph(__instance, key, path, deltas);
        return false;
    }

    uint AddMorph(object arena, string key, string path, Vector4[] deltas)
    {
        var known = (Dictionary<string, uint>)knownMorphs(arena)!;
        if (known.TryGetValue(key, out uint value)) return value;
        var pool = morphs.GetOrCreateValue(arena);
        var gpu = (IGpuContext)morphGpu(arena)!;
        int capacity = checked((int)BitOperations.RoundUpToPowerOf2((uint)deltas.Length));
        int start = pool.Free.TryGetValue(capacity, out var free) && free.TryPeek(out var candidate) && gpu.FrameCompleted(candidate.Fence)
            ? free.Dequeue().Start : reserveMorphs!(arena, capacity);
        writeMorphs!(arena, start, deltas);
        known.Add(key, value = (uint)(start - 1));
        if (!pool.Active.TryGetValue(path, out var active)) pool.Active.Add(path, active = []);
        active.Add((key, new(start, capacity)));
        return value;
    }

    void Forget(object owner)
    {
        lock (sync)
            if (byContent.TryGetValue(owner, out var cache))
            {
                byContent.Remove(owner);
                Release(cache);
            }
    }

    void Release(Cache cache)
    {
        foreach (var path in cache.RetiredPaths) Complete(path);
        cache.RetiredLooks.Clear();
        cache.RetiredPaths.Clear();
        caches.Remove(cache);
    }

    static void Complete(PendingPath path)
    {
        if (--path.References == 0) StockHeadMeshes.Recycled(path.Mesh);
    }
}
