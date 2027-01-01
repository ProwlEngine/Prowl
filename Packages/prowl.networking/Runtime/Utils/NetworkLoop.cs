using System;
using System.Threading.Tasks;
using Prowl.Runtime;

namespace Prowl.Networking
{
    /// <summary>Networking update phases, run from the main scene's loop.</summary>
    public static class NetworkLoop
    {
        internal static readonly ListenerList<Action> beforeUpdate = new(static action => action(), 64);
        internal static readonly ListenerList<Action> afterUpdate = new(static action => action(), 32);
        internal static readonly ListenerList<Action> beforeLateUpdate = new(static action => action(), 64);
        internal static readonly ListenerList<Action> afterLateUpdate = new(static action => action(), 64);
        internal static readonly ListenerList<Action> postLateUpdate = new(static action => action(), 8);
        internal static readonly ListenerList<Action> afterFixedUpdate = new(static action => action(), 64);

        public static event Action onBeforeUpdate
        {
            add => beforeUpdate.Add(value);
            remove => beforeUpdate.Remove(value);
        }

        public static event Action onAfterUpdate
        {
            add => afterUpdate.Add(value);
            remove => afterUpdate.Remove(value);
        }

        public static event Action onBeforeLateUpdate
        {
            add => beforeLateUpdate.Add(value);
            remove => beforeLateUpdate.Remove(value);
        }

        public static event Action onAfterLateUpdate
        {
            add => afterLateUpdate.Add(value);
            remove => afterLateUpdate.Remove(value);
        }

        /// <summary>Runs after every <see cref="onAfterLateUpdate"/> subscriber, to see everything they produced this frame.</summary>
        public static event Action onPostLateUpdate
        {
            add => postLateUpdate.Add(value);
            remove => postLateUpdate.Remove(value);
        }

        public static event Action onAfterFixedUpdate
        {
            add => afterFixedUpdate.Add(value);
            remove => afterFixedUpdate.Remove(value);
        }

        /// <summary>Completes after the next update.</summary>
        /// <remarks>Call from the main thread.</remarks>
        public static Task Yield()
        {
            var promise = new TaskCompletionSource<bool>();

            onAfterUpdate += OnUpdate;

            return promise.Task;

            void OnUpdate()
            {
                if (promise.TrySetResult(true))
                    onAfterUpdate -= OnUpdate;
            }
        }

        internal static void Reset()
        {
            beforeUpdate.Clear();
            afterUpdate.Clear();
            beforeLateUpdate.Clear();
            afterLateUpdate.Clear();
            postLateUpdate.Clear();
            afterFixedUpdate.Clear();
        }
    }
}
