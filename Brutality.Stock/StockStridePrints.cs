using System.Collections;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Data.World;
using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Brutality;

/// <summary>
/// Bloody footprints by the ground walked (the "Blood rivers" and "Wet blood pools" settings' companion): the stock host leaves a print where
/// the posed body's foot settles, but its feet are not fitted to the ground, so on a slope one stays under the terrain and the other above it, a
/// walker raised a footfall every 30 units or so and seldom stepped in a pool at all (Observed, testgame1). Instead every walker the host tracks
/// (<c>BloodFootprints.Update</c>) steps once per <see cref="Stride"/> of ground covered, left and right foot in turn, each
/// <see cref="FootSide"/> to its side of the path, through the host's own <c>Deposit</c>: a step in a pool or splash wets that foot, a step on dry
/// ground while it is still wet leaves a print. The posed footfalls are then dropped, so no step leaves two prints.
/// </summary>
internal static class StockStridePrints
{
    internal static Func<bool> Enabled = static () => false;

    /// <summary>The ground covered between one foot's step and the other's, and how far either foot lies to the side of the path, in units.</summary>
    const float Stride = 2.4f, FootSide = 0.45f, MaxMovement = 24;

    sealed class Walker
    {
        public Vector3 From;
        public float Walked;
        public bool NextRight;
        /// <summary>The prints each foot has left beyond the host's four since it was last wetted.</summary>
        public int ExtraLeft, ExtraRight;
    }

    /// <summary>
    /// The prints a wetted foot leaves beyond the host's four (its sole keeps one step's blood for each), fading as the host's last one, and how
    /// much stronger every print is laid: the host's alone were few and faint once its steps came by the ground walked.
    /// </summary>
    const int ExtraSteps = 5;
    const float Strength = 1.35f;

    delegate bool WalksCall(CharacterSnapshot actor, out CharacterAppearance? look);
    delegate void DepositCall(object prints, TerrainDecalStore store, object trail, bool right, Vector3 at, Vector2 across, CharacterPart? boot, CharacterAppearance look, double now);

    static Func<object, IDictionary?>? getTrails;
    static Func<object, long>? getTick, getSeen;
    static Func<object, double>? getNow;
    static Func<object, object?>? getHost, getSession;
    static Func<object, Vector3>? getPosition;
    static BeforeFillCall? beforeFill;
    static AfterLoopCall? afterLoop;
    static Func<object, int>? leftSteps, rightSteps;
    static Action<object>? leftStepsOne, rightStepsOne;
    static WalksCall? walks;
    static Func<CharacterSnapshot, bool, bool>? hasFoot;
    static Func<CharacterAppearance, CharacterPart?>? boot;
    static DepositCall? deposit;
    static readonly Dictionary<CharacterId, Walker> walkers = [];
    static readonly Dictionary<CharacterId, Vector3> before = [];
    static readonly List<CharacterId> staleWalkers = [];
    static Dictionary<CharacterId, CharacterSnapshot>? actorsCache;
    static WorldSession? actorsSession;
    static WorldSnapshot? actorsSnapshot;
    static long actorsTick = -1;

    internal static void Install(ModContext context)
    {
        try
        {
            var prints = AccessTools.TypeByName("Meitou.Game.Effects.BloodFootprints") ?? throw new TypeLoadException("BloodFootprints");
            var host = AccessTools.TypeByName("Meitou.Game.GameHost") ?? throw new TypeLoadException("GameHost");
            var trail = AccessTools.Inner(prints, "Trail") ?? throw new TypeLoadException("BloodFootprints.Trail");
            var trailsInfo = Need(prints, "_trails");
            var tickInfo = Need(prints, "_tick");
            var nowInfo = Need(prints, "_now");
            var hostInfo = AccessTools.GetDeclaredFields(prints).FirstOrDefault(f => f.FieldType == host) ?? throw new MissingFieldException("BloodFootprints", "host");
            var sessionInfo = Need(host, "Session");
            var positionInfo = Need(trail, "Position");
            var seenInfo = Need(trail, "Seen");
            var leftInfo = Need(trail, "Left");
            var rightInfo = Need(trail, "RightSole");
            var stepsInfo = AccessTools.Field(leftInfo.FieldType, "<Steps>k__BackingField") ?? Need(leftInfo.FieldType, "Steps");
            var walksInfo = AccessTools.Method(prints, "Walks") ?? throw new MissingMethodException("BloodFootprints", "Walks");
            var hasFootInfo = AccessTools.Method(prints, "HasFoot") ?? throw new MissingMethodException("BloodFootprints", "HasFoot");
            var bootInfo = AccessTools.Method(prints, "Boot") ?? throw new MissingMethodException("BloodFootprints", "Boot");
            var depositInfo = AccessTools.Method(prints, "Deposit") ?? throw new MissingMethodException("BloodFootprints", "Deposit");

            // Compile field and method delegates once so frames and steps do not box struct fields or allocate object[] argument arrays.
            getTrails = FieldGetter<IDictionary?>(trailsInfo);
            getTick = FieldGetter<long>(tickInfo);
            getNow = FieldGetter<double>(nowInfo);
            getHost = FieldGetter<object?>(hostInfo);
            getSession = FieldGetter<object?>(sessionInfo);
            getPosition = FieldGetter<Vector3>(positionInfo);
            getSeen = FieldGetter<long>(seenInfo);
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            beforeFill = (BeforeFillCall)typeof(StockStridePrints).GetMethod(nameof(FillBeforeTyped), flags)!.MakeGenericMethod(trail).CreateDelegate(typeof(BeforeFillCall));
            afterLoop = (AfterLoopCall)typeof(StockStridePrints).GetMethod(nameof(AfterLoopTyped), flags)!.MakeGenericMethod(trail).CreateDelegate(typeof(AfterLoopCall));
            leftSteps = StepsGetter(trail, leftInfo, stepsInfo);
            rightSteps = StepsGetter(trail, rightInfo, stepsInfo);
            leftStepsOne = StepsSetterOne(trail, leftInfo, stepsInfo);
            rightStepsOne = StepsSetterOne(trail, rightInfo, stepsInfo);
            walks = WalksCaller(walksInfo);
            hasFoot = StaticCaller<Func<CharacterSnapshot, bool, bool>>(hasFootInfo);
            boot = StaticCaller<Func<CharacterAppearance, CharacterPart?>>(bootInfo);
            var compiledDeposit = DepositCaller(depositInfo);

            var surfaces = AccessTools.TypeByName("Meitou.Game.Rendering.Terrain.TerrainDecalRenderer");
            context.Harmony.Patch(AccessTools.Method(surfaces, "AddFootprint"), prefix: new(typeof(StockStridePrints), nameof(BeforePrint)));
            context.Harmony.Patch(AccessTools.Method(prints, "Update"),
                prefix: new(typeof(StockStridePrints), nameof(BeforeUpdate)), postfix: new(typeof(StockStridePrints), nameof(AfterUpdate)));
            context.Harmony.Patch(AccessTools.Method(prints, "Footfall"), prefix: new(typeof(StockStridePrints), nameof(BeforeFootfall)));
            context.Harmony.Patch(AccessTools.Method(prints, "Clear"), postfix: new(typeof(StockStridePrints), nameof(Cleared)));
            deposit = compiledDeposit;
        }
        catch (Exception error)
        {
            context.Log($"Brutality stride footprints unavailable: {error.GetBaseException().Message}");
            deposit = null;
        }
    }

    static Expression Cast(Expression value, Type type) => value.Type == type ? value : Expression.Convert(value, type);

    static Func<object, T> FieldGetter<T>(FieldInfo field)
    {
        var target = Expression.Parameter(typeof(object), "instance");
        return Expression.Lambda<Func<object, T>>(Cast(Expression.Field(Expression.Convert(target, field.DeclaringType!), field), typeof(T)), target).Compile();
    }

    static TDelegate StaticCaller<TDelegate>(MethodInfo method) where TDelegate : Delegate
    {
        var parameters = method.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        return Expression.Lambda<TDelegate>(Expression.Call(method, parameters), parameters).Compile();
    }

    static Func<object, int> StepsGetter(Type trail, FieldInfo sole, FieldInfo steps)
    {
        var target = Expression.Parameter(typeof(object), "trail");
        var body = Expression.Field(Expression.Field(Expression.Convert(target, trail), sole), steps);
        return Expression.Lambda<Func<object, int>>(body, target).Compile();
    }

    static Action<object> StepsSetterOne(Type trail, FieldInfo sole, FieldInfo steps)
    {
        var target = Expression.Parameter(typeof(object), "trail");
        var body = Expression.Assign(Expression.Field(Expression.Field(Expression.Convert(target, trail), sole), steps), Expression.Constant(1));
        return Expression.Lambda<Action<object>>(body, target).Compile();
    }

    static WalksCall WalksCaller(MethodInfo method)
    {
        var actor = Expression.Parameter(typeof(CharacterSnapshot), "actor");
        var look = Expression.Parameter(method.GetParameters()[1].ParameterType, "look");
        return Expression.Lambda<WalksCall>(Expression.Call(method, actor, look), actor, look).Compile();
    }

    static DepositCall DepositCaller(MethodInfo method)
    {
        var parameters = method.GetParameters();
        var instance = Expression.Parameter(typeof(object), "prints");
        var store = Expression.Parameter(typeof(TerrainDecalStore), "store");
        var trail = Expression.Parameter(typeof(object), "trail");
        var right = Expression.Parameter(typeof(bool), "right");
        var at = Expression.Parameter(typeof(Vector3), "at");
        var across = Expression.Parameter(typeof(Vector2), "across");
        var bootPart = Expression.Parameter(typeof(CharacterPart), "boot");
        var look = Expression.Parameter(typeof(CharacterAppearance), "look");
        var now = Expression.Parameter(typeof(double), "now");
        Expression[] values = [store, trail, right, at, across, bootPart, look, now];
        var args = new Expression[values.Length];
        for (int i = 0; i < values.Length; i++) args[i] = Cast(values[i], parameters[i].ParameterType);
        var body = Expression.Call(Expression.Convert(instance, method.DeclaringType!), method, args);
        return Expression.Lambda<DepositCall>(body, instance, store, trail, right, at, across, bootPart, look, now).Compile();
    }

    static FieldInfo Need(Type type, string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);

    /// <summary>Every bloody print laid a little stronger (its alpha, the host's 50 + 45 a step of blood left, times <see cref="Strength"/>).</summary>
    static void BeforePrint(ref uint abgr)
    {
        if (deposit is null || !Enabled()) return;
        uint alpha = (uint)Math.Min(255, (abgr >> 24) * Strength);
        abgr = alpha << 24 | (abgr & 0xFFFFFF);
    }

    static bool BeforeFootfall() => deposit is null || !Enabled();

    static void Cleared()
    {
        walkers.Clear();
        before.Clear();
        staleWalkers.Clear();
        actorsCache = null;
        actorsSession = null;
        actorsSnapshot = null;
        actorsTick = -1;
    }

    private delegate void BeforeFillCall(IDictionary trails, Dictionary<CharacterId, Vector3> target);
    private delegate void AfterLoopCall(object instance, IDictionary trails, TerrainDecalStore store, WorldSession session, long tick, double now);

    static void FillBeforeTyped<TTrail>(IDictionary trailsObj, Dictionary<CharacterId, Vector3> target) where TTrail : class
    {
        var typed = (Dictionary<CharacterId, TTrail>)trailsObj;
        foreach (var pair in typed) target[pair.Key] = getPosition!(pair.Value);
    }

    static void AfterLoopTyped<TTrail>(object instance, IDictionary trailsObj, TerrainDecalStore store, WorldSession session, long tick, double now) where TTrail : class
    {
        var typed = (Dictionary<CharacterId, TTrail>)trailsObj;
        Dictionary<CharacterId, CharacterSnapshot>? actors = null;
        foreach (var pair in typed)
        {
            if (getSeen!(pair.Value) != tick) continue;
            actors ??= ActorsFor(session);
            if (!actors.TryGetValue(pair.Key, out var actor)) continue;
            if (!walkers.TryGetValue(pair.Key, out var walker))
            {
                walkers[pair.Key] = new Walker { From = actor.Position };
                continue;
            }

            var from = before.TryGetValue(pair.Key, out var seen) ? seen : walker.From;
            walker.From = actor.Position;
            Walk(instance, store, pair.Value, actor, from, walker, now);
        }

        staleWalkers.Clear();
        foreach (var id in walkers.Keys)
            if (!typed.ContainsKey(id)) staleWalkers.Add(id);
        foreach (var id in staleWalkers) walkers.Remove(id);
        staleWalkers.Clear();
    }

    static void BeforeUpdate(object __instance)
    {
        before.Clear();
        if (deposit is null || !Enabled() || getTrails!(__instance) is not { Count: > 0 } trails) return;
        beforeFill!(trails, before);
    }

    static void AfterUpdate(object __instance, TerrainDecalStore? store)
    {
        if (deposit is null || !Enabled() || store is null || getTrails!(__instance) is not { } trails) return;
        if (trails.Count == 0)
        {
            if (walkers.Count > 0) walkers.Clear();
            return;
        }
        try
        {
            long tick = getTick!(__instance);
            double now = getNow!(__instance);
            if (getHost!(__instance) is not { } host || getSession!(host) is not WorldSession session) return;
            afterLoop!(__instance, trails, store, session, tick, now);
        }
        catch (Exception error)
        {
            deposit = null;
            Console.Error.WriteLine($"Brutality stride footprints: {error}");
        }
    }

    static Dictionary<CharacterId, CharacterSnapshot> ActorsFor(WorldSession session)
    {
        var snapshot = session.CurrentSnapshot;
        if (actorsCache is not null && ReferenceEquals(actorsSession, session) && ReferenceEquals(actorsSnapshot, snapshot) && actorsTick == snapshot.Tick)
            return actorsCache;
        var map = actorsCache ?? new Dictionary<CharacterId, CharacterSnapshot>();
        map.Clear();
        foreach (var c in snapshot.Characters) map[c.Id] = c;
        actorsCache = map;
        actorsSession = session;
        actorsSnapshot = snapshot;
        actorsTick = snapshot.Tick;
        return map;
    }

    static void Walk(object prints, TerrainDecalStore store, object trail, CharacterSnapshot actor, Vector3 from, Walker walker, double now)
    {
        var path = new Vector2(actor.Position.X - from.X, actor.Position.Z - from.Z);
        float moved = path.Length();
        if (moved < 1e-3f || moved > MaxMovement) return;
        if (!walks!(actor, out var look) || look is null) return;

        var along = path / moved;
        var across = new Vector2(along.Y, -along.X);
        walker.Walked += moved;
        while (walker.Walked >= Stride)
        {
            walker.Walked -= Stride;
            bool right = walker.NextRight;
            walker.NextRight = !right;
            if (!hasFoot!(actor, right)) continue;

            // Where the step landed: back along the path by what was walked past it, to that foot's side.
            var at = new Vector2(actor.Position.X, actor.Position.Z) - along * walker.Walked + across * (right ? FootSide : -FootSide);
            var foot = new Vector3(at.X, actor.Position.Y, at.Y);
            var stepsGet = right ? rightSteps! : leftSteps!;
            int stepsBefore = stepsGet(trail);
            deposit!(prints, store, trail, right, foot, across, boot!(look), look, now);
            int stepsAfter = stepsGet(trail);
            ref int extra = ref right ? ref walker.ExtraRight : ref walker.ExtraLeft;
            if (stepsAfter > stepsBefore) extra = ExtraSteps;   // wetted in a pool
            else if (stepsAfter == 0 && stepsBefore == 1 && extra > 0)
            {
                // The host's last print: the sole keeps one more step's blood while the extra last.
                extra--;
                if (right) rightStepsOne!(trail); else leftStepsOne!(trail);
            }
        }
    }
}
