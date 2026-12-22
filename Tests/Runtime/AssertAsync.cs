using System;
using System.Threading.Tasks;

/// <summary>
/// Runs an asynchronous test body from a synchronous <c>[Test]</c> (Unity's NUnit has no
/// <c>async Task</c> tests). The body runs on the thread pool and the calling thread, in
/// PlayMode the Unity main thread, waits for it with a bound: a body that never completes fails
/// its test with <see cref="AssertAsyncTimeoutException"/> after <see cref="DefaultBound"/>
/// instead of freezing the player loop and ending the whole run (#330). The abandoned body keeps
/// running on the pool.
/// </summary>
public static class AssertAsync
{
    /// <summary>
    /// Longest a body may run. Well above every legitimate body (the slowest bound one, 30 s, plus
    /// handshakes on a contended emulator); a test that needs longer passes its own bound.
    /// </summary>
    public static readonly TimeSpan DefaultBound = TimeSpan.FromMinutes(5);

    public static void Run(Func<Task> asyncDelegate)
    {
        Run(asyncDelegate, DefaultBound);
    }

    /// <summary>Runs <paramref name="asyncDelegate"/>; fails when it does not complete within <paramref name="bound"/>.</summary>
    public static void Run(Func<Task> asyncDelegate, TimeSpan bound)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        var task = Task.Run(asyncDelegate);
        WaitBounded(task, bound);
        task.GetAwaiter().GetResult();
    }

    public static void Run(Func<ValueTask> asyncDelegate, bool preferValueTask = true)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        _ = preferValueTask;
        var task = Task.Run(async () => await asyncDelegate().ConfigureAwait(false));
        WaitBounded(task, DefaultBound);
        task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Runs <paramref name="asyncDelegate"/> and returns its result; fails when it does not complete
    /// within <see cref="DefaultBound"/>.
    /// </summary>
    public static TResult Run<TResult>(Func<Task<TResult>> asyncDelegate)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        return Wait(Task.Run(asyncDelegate));
    }

    /// <summary>
    /// Waits for a task the test already started, for an operation that must start on the calling
    /// thread (<see cref="Run(Func{Task})"/> starts its body on the thread pool). Fails when the task
    /// does not complete within <see cref="DefaultBound"/>.
    /// </summary>
    public static void Wait(Task task)
    {
        Wait(task, DefaultBound);
    }

    /// <summary>Waits for a started task; fails when it does not complete within <paramref name="bound"/>.</summary>
    public static void Wait(Task task, TimeSpan bound)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));

        WaitBounded(task, bound);
        task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Waits for a started task and returns its result; fails when it does not complete within
    /// <see cref="DefaultBound"/>.
    /// </summary>
    public static TResult Wait<TResult>(Task<TResult> task)
    {
        if (task == null)
            throw new ArgumentNullException(nameof(task));

        WaitBounded(task, DefaultBound);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Expects exactly <typeparamref name="T"/>: a subclass of <typeparamref name="T"/> fails the
    /// test (use <see cref="ThrowsInstanceOfAsync{T}(Func{Task})"/> for a base type).
    /// </summary>
    public static T ThrowsAsync<T>(Func<Task> asyncDelegate) where T : Exception
    {
        return ThrowsAsync<T>(asyncDelegate, DefaultBound);
    }

    /// <summary>
    /// Expects exactly <typeparamref name="T"/> (a subclass fails the test); fails when the body
    /// does not complete within <paramref name="bound"/>. The bound failure is never matched
    /// against <typeparamref name="T"/>.
    /// </summary>
    public static T ThrowsAsync<T>(Func<Task> asyncDelegate, TimeSpan bound) where T : Exception
    {
        return Expect<T>(RunBounded(asyncDelegate, bound), exactType: true);
    }

    /// <summary>Expects exactly <typeparamref name="T"/>; a subclass fails the test.</summary>
    public static T ThrowsAsync<T>(Func<ValueTask> asyncDelegate, bool preferValueTask = true) where T : Exception
    {
        _ = preferValueTask;
        return Expect<T>(RunBounded(asyncDelegate), exactType: true);
    }

    /// <summary>Expects exactly <typeparamref name="T"/>; a subclass fails the test.</summary>
    public static T ThrowsAsync<T, TResult>(Func<ValueTask<TResult>> asyncDelegate) where T : Exception
    {
        return Expect<T>(RunBounded(asyncDelegate), exactType: true);
    }

    /// <summary>Expects exactly <typeparamref name="T"/>; a subclass fails the test.</summary>
    public static T ThrowsAsync<T, TResult>(Func<Task<TResult>> asyncDelegate) where T : Exception
    {
        return Expect<T>(RunBounded(asyncDelegate), exactType: true);
    }

    /// <summary>
    /// Expects <typeparamref name="T"/> or any subclass of it (for call sites that mean a base
    /// type, such as cancellation surfacing as <see cref="TaskCanceledException"/>).
    /// </summary>
    public static T ThrowsInstanceOfAsync<T>(Func<Task> asyncDelegate) where T : Exception
    {
        return ThrowsInstanceOfAsync<T>(asyncDelegate, DefaultBound);
    }

    /// <summary>
    /// Expects <typeparamref name="T"/> or a subclass; fails when the body does not complete within
    /// <paramref name="bound"/>. The bound failure is never matched against <typeparamref name="T"/>,
    /// not even for <c>ThrowsInstanceOfAsync&lt;Exception&gt;</c>.
    /// </summary>
    public static T ThrowsInstanceOfAsync<T>(Func<Task> asyncDelegate, TimeSpan bound) where T : Exception
    {
        return Expect<T>(RunBounded(asyncDelegate, bound), exactType: false);
    }

    /// <summary>Expects <typeparamref name="T"/> or a subclass.</summary>
    public static T ThrowsInstanceOfAsync<T>(Func<ValueTask> asyncDelegate, bool preferValueTask = true) where T : Exception
    {
        _ = preferValueTask;
        return Expect<T>(RunBounded(asyncDelegate), exactType: false);
    }

    /// <summary>Expects <typeparamref name="T"/> or a subclass.</summary>
    public static T ThrowsInstanceOfAsync<T, TResult>(Func<ValueTask<TResult>> asyncDelegate) where T : Exception
    {
        return Expect<T>(RunBounded(asyncDelegate), exactType: false);
    }

    /// <summary>Expects <typeparamref name="T"/> or a subclass.</summary>
    public static T ThrowsInstanceOfAsync<T, TResult>(Func<Task<TResult>> asyncDelegate) where T : Exception
    {
        return Expect<T>(RunBounded(asyncDelegate), exactType: false);
    }

    private static Task RunBounded(Func<Task> asyncDelegate, TimeSpan bound)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        var task = Task.Run(asyncDelegate);
        WaitBounded(task, bound);
        return task;
    }

    private static Task RunBounded(Func<ValueTask> asyncDelegate)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        var task = Task.Run(async () => await asyncDelegate().ConfigureAwait(false));
        WaitBounded(task, DefaultBound);
        return task;
    }

    private static Task RunBounded<TResult>(Func<ValueTask<TResult>> asyncDelegate)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        Task task = Task.Run(async () => await asyncDelegate().ConfigureAwait(false));
        WaitBounded(task, DefaultBound);
        return task;
    }

    private static Task RunBounded<TResult>(Func<Task<TResult>> asyncDelegate)
    {
        if (asyncDelegate == null)
            throw new ArgumentNullException(nameof(asyncDelegate));

        Task task = Task.Run(asyncDelegate);
        WaitBounded(task, DefaultBound);
        return task;
    }

    // Before every type check: a hang fails the test even for ThrowsInstanceOfAsync<Exception>.
    private static void WaitBounded(Task task, TimeSpan bound)
    {
        if (!task.IsCompleted && !((IAsyncResult)task).AsyncWaitHandle.WaitOne(bound))
        {
            throw new AssertAsyncTimeoutException(
                "The asynchronous test body did not complete within " + bound.TotalSeconds +
                " s; the test fails so the run can go on (#330). The body keeps running on the thread pool.");
        }
    }

    // exactType: ex.GetType() == typeof(T), so ThrowsAsync<InvalidOperationException> rejects an
    // ObjectDisposedException (#882); otherwise any T, as `catch (T)` would match.
    private static T Expect<T>(Task completed, bool exactType) where T : Exception
    {
        try
        {
            completed.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            if (ex is T expected && (!exactType || ex.GetType() == typeof(T)))
                return expected;

            throw new Exception($"Expected exception of type {typeof(T).Name}, but got {ex.GetType().Name}.", ex);
        }

        throw new Exception($"Expected exception of type {typeof(T).Name}, but no exception was thrown.");
    }
}

/// <summary>An <see cref="AssertAsync"/> body did not complete within its bound (#330).</summary>
public sealed class AssertAsyncTimeoutException : Exception
{
    public AssertAsyncTimeoutException(string message)
        : base(message)
    {
    }
}
