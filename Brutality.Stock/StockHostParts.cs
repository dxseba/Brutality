using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;

namespace Meitou.Brutality;

/// <summary>Resolves the feature owners extracted from the master client host.</summary>
internal static class StockHostParts
{
    static readonly Type host = AccessTools.TypeByName("Meitou.Game.GameHost") ?? throw new TypeLoadException("GameHost");
    static readonly ConcurrentDictionary<Type, Func<object, object?>> owners = new();
    static readonly FieldInfo saves = Field(host, "Saves"), epoch = Field(saves.FieldType, "WorldEpoch");
    static readonly Func<object, int> worldEpoch = EpochReader(saves, epoch);
    static readonly ConcurrentDictionary<MethodInfo, Func<object, object?>> partGetters = new();
    static readonly Func<object, CharacterId, long> drawKey = HostMethod<CharacterId, long>(Method("DrawKey", typeof(CharacterId)));

    internal static readonly FieldInfo Decapitation = Field(host, "Decapitation");
    internal static readonly FieldInfo Debris = Field(host, "Debris");
    internal static readonly FieldInfo GroundItems = Field(host, "GroundItemSync");

    static Expression Cast(Expression value, Type type) => value.Type == type ? value : Expression.Convert(value, type);

    static Func<object, T> CompiledField<T>(FieldInfo field)
    {
        var target = Expression.Parameter(typeof(object), "instance");
        var body = Expression.Field(Expression.Convert(target, field.DeclaringType!), field);
        return Expression.Lambda<Func<object, T>>(Cast(body, typeof(T)), target).Compile();
    }

    static Func<object, int> EpochReader(FieldInfo savesField, FieldInfo epochField)
    {
        var target = Expression.Parameter(typeof(object), "instance");
        var body = Expression.Field(Expression.Field(Expression.Convert(target, savesField.DeclaringType!), savesField), epochField);
        return Expression.Lambda<Func<object, int>>(body, target).Compile();
    }

    /// <summary>Compiles a typed field reader once so hot paths do not call <c>FieldInfo.GetValue</c> or box value fields per frame.</summary>
    internal static Func<object, T> FieldOf<T>(FieldInfo field) => CompiledField<T>(field);

    /// <summary>Compiles a parameterless method call on an explicit target object once.</summary>
    internal static Func<object, TResult> Getter0<TResult>(MethodInfo method)
    {
        var target = Expression.Parameter(typeof(object), "target");
        var call = Expression.Call(Expression.Convert(target, method.DeclaringType!), method);
        return Expression.Lambda<Func<object, TResult>>(Cast(call, typeof(TResult)), target).Compile();
    }

    /// <summary>Compiles a two-argument method call on an explicit target object once, without <c>object[]</c> argument arrays.</summary>
    internal static Func<object, T1, T2, TResult> Method2<T1, T2, TResult>(MethodInfo method)
    {
        var target = Expression.Parameter(typeof(object), "target");
        var a1 = Expression.Parameter(typeof(T1), "arg1");
        var a2 = Expression.Parameter(typeof(T2), "arg2");
        var parameters = method.GetParameters();
        var call = Expression.Call(Expression.Convert(target, method.DeclaringType!), method, Cast(a1, parameters[0].ParameterType), Cast(a2, parameters[1].ParameterType));
        return Expression.Lambda<Func<object, T1, T2, TResult>>(Cast(call, typeof(TResult)), target, a1, a2).Compile();
    }

    /// <summary>Compiles a one-argument method call on the host (or the host part field that declares it) without argument arrays.</summary>
    static Func<object, TArg, TResult> HostMethod<TArg, TResult>(MethodInfo method)
    {
        var hostParam = Expression.Parameter(typeof(object), "host");
        var arg = Expression.Parameter(typeof(TArg), "arg");
        var declaring = method.DeclaringType!;
        Expression ownerExpr;
        if (declaring == host)
        {
            ownerExpr = Cast(hostParam, declaring);
        }
        else
        {
            var field = AccessTools.GetDeclaredFields(host).FirstOrDefault(f => f.FieldType == declaring)
                ?? throw new MissingFieldException(host.Name, declaring.Name);
            ownerExpr = Expression.Field(Expression.Convert(hostParam, field.DeclaringType!), field);
        }
        var call = Expression.Call(ownerExpr, method, Cast(arg, method.GetParameters()[0].ParameterType));
        return Expression.Lambda<Func<object, TArg, TResult>>(Cast(call, typeof(TResult)), hostParam, arg).Compile();
    }

    internal static long DrawKey(object hostInstance, CharacterId id) => drawKey(hostInstance, id);

    internal static int WorldEpoch(object instance) => worldEpoch(instance);

    internal static object? HostOf(object feature) =>
        owners.GetOrAdd(feature.GetType(), static type => FieldGetter(Field(type, "<host>P")))(feature);

    static Func<object, object?> FieldGetter(FieldInfo field) => CompiledField<object?>(field);

    /// <summary>A host method, or, on Meitou builds that moved it into one of the host's parts (the character feed, the frame runner,
    /// the camera sync), the method on that part.</summary>
    internal static MethodInfo Method(string name, params Type[]? args)
    {
        if (AccessTools.Method(host, name, args) is { } own) return own;
        foreach (var field in AccessTools.GetDeclaredFields(host))
            if (field.FieldType.Namespace?.StartsWith("Meitou", StringComparison.Ordinal) == true && !field.FieldType.IsValueType
                && AccessTools.DeclaredMethod(field.FieldType, name, args) is { } moved) return moved;
        throw new MissingMethodException(host.FullName, name);
    }

    /// <summary>The object to call <paramref name="method"/> on: the host, or its part that declares the method.</summary>
    internal static object Target(object hostInstance, MethodInfo method)
    {
        if (method.DeclaringType is not { } owner || owner.IsInstanceOfType(hostInstance)) return hostInstance;
        return partGetters.GetOrAdd(method, static m => PartGetter(m.DeclaringType!))(hostInstance) ?? hostInstance;
    }

    static Func<object, object?> PartGetter(Type partType)
    {
        var field = AccessTools.GetDeclaredFields(host).FirstOrDefault(f => f.FieldType == partType);
        return field is null ? static _ => null : FieldGetter(field);
    }

    /// <summary>The host a patched method ran on: the instance itself when it is the host, otherwise the host its part belongs to.</summary>
    internal static object Host(object instance) => host.IsInstanceOfType(instance) ? instance : HostOf(instance) ?? instance;

    internal static FieldInfo Field(Type type, string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);

    internal static PropertyInfo Property(Type type, string name) => AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);
}
