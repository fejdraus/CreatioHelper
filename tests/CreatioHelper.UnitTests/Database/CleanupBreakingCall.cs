using System.Reflection;

namespace CreatioHelper.Tests.Database;

public class CleanupBreakingCall<T> : DispatchProxy
    where T : class
{
    private T _inner = null!;
    private string _call = string.Empty;
    private int _onCall;
    private int _seen;
    private Func<Task>? _instead;

    public static T Over(T inner, string call, int onCall, Func<Task>? before = null)
    {
        var proxy = Create<T, CleanupBreakingCall<T>>();
        var breaking = (CleanupBreakingCall<T>)(object)proxy;
        breaking._inner = inner;
        breaking._call = call;
        breaking._onCall = onCall;
        breaking._instead = before;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == _call && ++_seen == _onCall)
        {
            if (_instead is null)
            {
                throw new InvalidOperationException("the run is stopped here by the test");
            }

            _instead().GetAwaiter().GetResult();
        }

        return targetMethod.Invoke(_inner, args);
    }
}
