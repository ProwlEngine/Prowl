using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    [PackerDependencies]
    public partial class RollbackModule : INetworkModule
    {
        readonly TickManager _tickManager;
        readonly HashSet<Component> _trackedColliders = new();

        ulong _lastWrittenTick = ulong.MaxValue;

        const double MaxSampleGapTicks = RollbackBroadphase.ChunkTicks;

        readonly PhysicsWorld _physics;
        private readonly List<Collider> _colliders3D = new();
        private readonly List<SimpleHistory<Collider3DState>> _histories3D = new();
        private readonly List<TrackedBounds3D> _bounds3D = new();
        readonly Dictionary<Collider, SimpleHistory<Collider3DState>> _collider3DStates = new();
        // Capture looks bounds up by collider: a list search made capturing every collider quadratic.
        readonly Dictionary<Collider, TrackedBounds3D> _collider3DBounds = new();


        public RollbackModule(TickManager tick, SceneSection scene)
        {
            _tickManager = tick;
            _physics = scene.IsValid() ? scene.Instance.Physics : null;
        }

        public void Enable(bool asServer)
        {
        }

        public void Disable(bool asServer)
        {
        }


        /// <summary>
        /// Tries to get the state of a collider at a precise tick in the past.
        /// </summary>
        public bool TryGetColliderState(double preciseTick, Collider collider, out Collider3DState state)
        {
            if (_collider3DStates.TryGetValue(collider, out var history))
                return Sample(history, preciseTick, out state);

            state = default;
            return false;
        }

        static bool Sample(SimpleHistory<Collider3DState> history, double preciseTick, out Collider3DState state)
        {
            uint tick = (uint)preciseTick;
            float tickFraction = (float)(preciseTick - tick);

            bool hasStateA = history.TryGet(tick, out var stateA);
            bool hasStateB = history.TryGet(tick + 1, out var stateB);

            if (hasStateA && hasStateB)
            {
                state = stateA.Interpolate(stateB, tickFraction);
                return true;
            }

            if (hasStateA && tickFraction == 0f)
            {
                state = stateA;
                return true;
            }

            // One side of the bracket is missing: interpolate across the gap rather than snapping
            // to whichever neighbour exists, which would shift the pose by up to a tick.
            return SampleClosest(history, preciseTick, out state);
        }

        // Ticks skipped during hitch catch-up, or captured by hand only on some ticks, have no
        // snapshot; reach for the nearest entries within MaxSampleGapTicks instead of silently
        // making the collider unhittable.
        static bool SampleClosest(SimpleHistory<Collider3DState> history, double preciseTick, out Collider3DState state)
        {
            state = default;

            if (history.Count == 0)
                return false;

            // An entry at the floor tick is the "before" side; otherwise the insertion index splits them.
            bool found = history.Find((ulong)preciseTick, out var index);
            int beforeIndex = found ? index : index - 1;
            int afterIndex = found ? index + 1 : index;

            bool hasBefore = beforeIndex >= 0;
            bool hasAfter = afterIndex < history.Count;

            ulong beforeTick = hasBefore ? history.GetEntryTick(beforeIndex) : 0;
            ulong afterTick = hasAfter ? history.GetEntryTick(afterIndex) : 0;

            double beforeGap = hasBefore ? preciseTick - beforeTick : double.MaxValue;
            double afterGap = hasAfter ? afterTick - preciseTick : double.MaxValue;

            if (beforeGap <= MaxSampleGapTicks && afterGap <= MaxSampleGapTicks)
            {
                float fraction = (float)((preciseTick - beforeTick) / (afterTick - beforeTick));
                state = history[beforeIndex].Interpolate(history[afterIndex], fraction);
                return true;
            }

            if (beforeGap <= MaxSampleGapTicks && beforeGap <= afterGap)
            {
                state = history[beforeIndex];
                return true;
            }

            if (afterGap <= MaxSampleGapTicks)
            {
                state = history[afterIndex];
                return true;
            }

            return false;
        }

        public void OnPostTick()
        {
            var tick = _tickManager.localTick;

            // on host the server and client factories share the same module instance
            if (tick == _lastWrittenTick)
                return;

            _lastWrittenTick = tick;

            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                {
                    _collider3DStates.Remove(col);
                    _collider3DBounds.Remove(col);
                    _trackedColliders.Remove(col);
                    _colliders3D.RemoveAt(i);
                    _histories3D.RemoveAt(i);
                    _bounds3D.RemoveAt(i--);
                    continue;
                }

                var state = new Collider3DState(col);
                _histories3D[i].Write(tick, state);
                _bounds3D[i].Record(tick, col, state);
            }

        }

        /// <summary>
        /// Records the collider's current pose as its state at <paramref name="tick"/>, replacing
        /// any state already recorded for that tick. Returns false when the collider is not tracked.
        /// For a module the network manager does not tick, this is the only capture, so the caller
        /// chooses both when a pose is recorded and the tick it is recorded under.
        /// </summary>
        public bool Capture(ulong tick, Collider collider)
        {
            if (collider.IsNotValid() ||
                !_collider3DStates.TryGetValue(collider, out var history) ||
                !_collider3DBounds.TryGetValue(collider, out var bounds))
                return false;

            var state = new Collider3DState(collider);
            history.Write(tick, state);
            bounds.Record((uint)tick, collider, state);
            return true;
        }


        public void Register(ColliderRollback component)
        {
            var colliders3d = component.colliders3D;
            if (colliders3d != null)
            {
                for (var i = 0; i < colliders3d.Length; i++)
                    Register(colliders3d[i], component.storeHistoryInSeconds);
            }

        }

        public void Register(Collider collider, float storeHistoryInSeconds)
        {
            if (collider.IsNotValid())
                return;

            if (!_trackedColliders.Add(collider))
                return;

            int maxEntries = Maths.CeilToInt(_tickManager.tickRate * storeHistoryInSeconds);
            var history = new SimpleHistory<Collider3DState>(maxEntries);
            var bounds = new TrackedBounds3D(maxEntries);
            _collider3DStates.Add(collider, history);
            _collider3DBounds.Add(collider, bounds);
            _colliders3D.Add(collider);
            _histories3D.Add(history);
            _bounds3D.Add(bounds);
        }

        public void Unregister(Collider collider)
        {
            if (collider.IsNotValid())
                return;

            if (!_trackedColliders.Remove(collider))
                return;

            _collider3DStates.Remove(collider);
            _collider3DBounds.Remove(collider);

            int index = _colliders3D.IndexOf(collider);
            if (index >= 0)
            {
                _colliders3D.RemoveAt(index);
                _histories3D.RemoveAt(index);
                _bounds3D.RemoveAt(index);
            }
        }


        public void Unregister(ColliderRollback component)
        {
            var colliders3d = component.colliders3D;
            if (colliders3d != null)
            {
                for (var i = 0; i < colliders3d.Length; i++)
                {
                    if (colliders3d[i].IsValid())
                        Unregister(colliders3d[i]);
                }
            }

        }
    }
}
