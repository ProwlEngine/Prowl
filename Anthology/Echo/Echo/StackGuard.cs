// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Prowl.Echo;

/// <summary>
/// Keeps deeply nested object graphs from overflowing the stack. Serializing and deserializing recurse
/// once per nesting level (over a kilobyte of stack per level), so a long chain of objects - a linked
/// list, say - can use up a thread's stack. A stack overflow can't be caught and kills the process, so
/// when the current stack is nearly full the rest of the work continues on a new thread with a large
/// stack, while the calling thread waits for it.
/// </summary>
internal static class StackGuard
{
    // Each continuation thread gets this much stack, enough for roughly ten thousand more levels.
    private const int ContinuationStackSize = 16 * 1024 * 1024; // 16MB

    /// <summary>Returns <c>true</c> when the current thread's stack is too full to safely recurse further.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsStackLow() => !RuntimeHelpers.TryEnsureSufficientExecutionStack();

    /// <summary>
    /// Runs <paramref name="func"/> on a new thread with a large stack and waits for it to finish. Only one
    /// thread runs at a time, so state the caller shares with it (such as a serialization context) needs
    /// no locking. The caller's culture and execution context (AsyncLocal values) carry over.
    /// </summary>
    /// <typeparam name="T">The type of value <paramref name="func"/> returns.</typeparam>
    /// <param name="func">The work to run.</param>
    /// <returns>The value <paramref name="func"/> returned.</returns>
    /// <exception cref="Exception">Whatever <paramref name="func"/> threw, rethrown with its original stack trace.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static T RunOnNewStack<T>(Func<T> func)
    {
        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo uiCulture = CultureInfo.CurrentUICulture;
        T result = default!;
        ExceptionDispatchInfo? error = null;

        var thread = new Thread(() =>
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        }, ContinuationStackSize)
        {
            IsBackground = true,
            Name = "Echo deep graph",
        };
        thread.Start();
        thread.Join();

        error?.Throw();
        return result;
    }
}
