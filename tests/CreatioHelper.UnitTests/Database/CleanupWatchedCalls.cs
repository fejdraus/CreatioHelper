using System.Reflection;

namespace CreatioHelper.Tests.Database;

public class CleanupWatchedCalls<T> : DispatchProxy
    where T : class
{
    private T _inner = null!;
    private Action<string, object?[]> _seen = null!;

    public static T Over(T inner, Action<string, object?[]> seen)
    {
        var proxy = Create<T, CleanupWatchedCalls<T>>();
        var watched = (CleanupWatchedCalls<T>)(object)proxy;
        watched._inner = inner;
        watched._seen = seen;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        _seen(targetMethod!.Name, args ?? []);
        return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
    }
}
