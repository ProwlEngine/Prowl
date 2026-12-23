using System.Collections.Generic;
using Prowl.Networking.Pooling;
using Prowl.Networking.Utils;
using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Networking
{
    /// <summary>
    /// Syncs an <see cref="Animator"/>: its graph parameters, the clip it plays, speed and root motion.
    /// Call the animator methods on this component, or change parameters on the animator directly with
    /// auto sync on. Triggers are consumed before the next tick, so they always go through <see cref="SetTrigger"/>.
    /// </summary>
    [AddComponentMenu("Networking/Network Animator")]
    [PackerDependencies(typeof(NetworkID), typeof(SceneID))]
    public sealed class NetworkAnimator : NetworkIdentity, ITick
    {
        [Tooltip("The animator to sync")]
        [SerializeField]
        private Animator _animator;

        [Tooltip("If true the owner has authority over this animator, if no owner is set it is controlled by the server")]
        [SerializeField]
        private bool _ownerAuth = true;

        [Tooltip("Automatically sync parameters when they are changed, if you are using NetworkAnimator directly you should set this to false")]
        [SerializeField]
        private bool _autoSyncParameters = true;

        [SerializeField, Tooltip("Parameters names that should not be synced")]
        private List<string> _dontSyncParameters = new List<string>();

        readonly HashSet<string> _dontSync = new HashSet<string>();
        readonly Dictionary<string, NetAnimatorRPC> _lastSent = new Dictionary<string, NetAnimatorRPC>();
        readonly List<PlayerID> _reconcilePlayers = new List<PlayerID>();

        private DisposableList<NetAnimatorRPC> _dirtyList;

        private ref DisposableList<NetAnimatorRPC> _dirty
        {
            get
            {
                if (_dirtyList.isDisposed)
                    _dirtyList = DisposableList<NetAnimatorRPC>.Create();
                return ref _dirtyList;
            }
        }

        /// <summary>
        /// If true the owner has authority over this animator, if no owner is set it is controlled by the server
        /// </summary>
        public bool ownerAuth => _ownerAuth;

        /// <summary>
        /// Automatically sync parameters when they are changed,
        /// if you are using NetworkAnimator directly you should set this to false.
        /// </summary>
        public bool autoSyncParameters => _autoSyncParameters;

        /// <summary>
        /// The animator to sync
        /// </summary>
        public Animator animator => _animator;

        public List<string> dontSyncParameters => _dontSyncParameters;

        /// <summary>
        /// Sets the animator to sync and clears what was last sent from the previous one.
        /// </summary>
        public void SetAnimator(Animator animator)
        {
            _animator = animator;
            _lastSent.Clear();
            RebuildDontSync();
        }

        public override void OnAddedToScene()
        {
            if (_animator.IsNotValid())
                _animator = GetComponent<Animator>();

            RebuildDontSync();
        }

        void RebuildDontSync()
        {
            _dontSync.Clear();
            for (var i = 0; i < _dontSyncParameters.Count; i++)
                _dontSync.Add(_dontSyncParameters[i]);
        }

        protected override void OnDispose()
        {
            base.OnDispose();
            if (!_dirtyList.isDisposed)
                _dirtyList.Dispose();
        }

        internal static AnimationClip FindClip(Animator animator, string clipName)
        {
            var clips = animator.Clips;
            for (var i = 0; i < clips.Count; i++)
            {
                if (clips[i].IsValid() && clips[i].Name == clipName)
                    return clips[i];
            }

            return null;
        }

        internal static bool TryCapture(Animator animator, GraphParameterRecord param, out NetAnimatorRPC action)
        {
            switch (param.Kind)
            {
                case NodeValueKind.Number:
                    action = new NetAnimatorRPC(NetAnimatorAction.SetFloat, param.Name) { floatValue = animator.GetFloat(param.Name) };
                    return true;
                case NodeValueKind.Flag:
                    action = new NetAnimatorRPC(NetAnimatorAction.SetBool, param.Name) { boolValue = animator.GetBool(param.Name) };
                    return true;
                case NodeValueKind.Integer:
                    action = new NetAnimatorRPC(NetAnimatorAction.SetInteger, param.Name) { intValue = animator.GetInt(param.Name) };
                    return true;
                case NodeValueKind.Vector:
                    action = new NetAnimatorRPC(NetAnimatorAction.SetVector, param.Name) { vectorValue = animator.GetVector(param.Name) };
                    return true;
                default:
                    action = default;
                    return false;
            }
        }

        static bool SameValue(in NetAnimatorRPC a, in NetAnimatorRPC b)
        {
            return a.type == b.type && a.type switch
            {
                NetAnimatorAction.SetFloat => a.floatValue == b.floatValue,
                NetAnimatorAction.SetBool => a.boolValue == b.boolValue,
                NetAnimatorAction.SetInteger => a.intValue == b.intValue,
                NetAnimatorAction.SetVector => a.vectorValue == b.vectorValue,
                _ => false
            };
        }

        void Record(NetAnimatorRPC action)
        {
            if (!IsController(_ownerAuth))
                return;

            for (var i = _dirty.Count - 1; i >= 0; i--)
            {
                var other = _dirty[i];
                if (other.type == action.type && other.name == action.name && action.type is not
                        (NetAnimatorAction.SetTrigger or NetAnimatorAction.ResetTrigger or NetAnimatorAction.Play or NetAnimatorAction.CrossFade or NetAnimatorAction.Rebind))
                {
                    _dirty.RemoveAt(i);
                    break;
                }
            }

            _dirty.Add(action);

            if (action.name != null && action.type is NetAnimatorAction.SetFloat or NetAnimatorAction.SetBool or NetAnimatorAction.SetInteger or NetAnimatorAction.SetVector)
                _lastSent[action.name] = action;
        }

        public float GetFloat(string name) => _animator.GetFloat(name);

        public bool GetBool(string name) => _animator.GetBool(name);

        public int GetInt(string name) => _animator.GetInt(name);

        public Float3 GetVector(string name) => _animator.GetVector(name);

        public void SetFloat(string name, float value)
        {
            _animator.SetFloat(name, value);
            Record(new NetAnimatorRPC(NetAnimatorAction.SetFloat, name) { floatValue = value });
        }

        public void SetBool(string name, bool value)
        {
            _animator.SetBool(name, value);
            Record(new NetAnimatorRPC(NetAnimatorAction.SetBool, name) { boolValue = value });
        }

        public void SetInt(string name, int value)
        {
            _animator.SetInt(name, value);
            Record(new NetAnimatorRPC(NetAnimatorAction.SetInteger, name) { intValue = value });
        }

        public void SetVector(string name, Float3 value)
        {
            _animator.SetVector(name, value);
            Record(new NetAnimatorRPC(NetAnimatorAction.SetVector, name) { vectorValue = value });
        }

        public void SetTrigger(string name)
        {
            _animator.SetTrigger(name);
            Record(new NetAnimatorRPC(NetAnimatorAction.SetTrigger, name));
        }

        public void ResetTrigger(string name)
        {
            _animator.ResetTrigger(name);
            Record(new NetAnimatorRPC(NetAnimatorAction.ResetTrigger, name));
        }

        public void Play(string clipName, float normalizedStartTime = 0)
        {
            _animator.Play(clipName, normalizedStartTime);
            Record(new NetAnimatorRPC(NetAnimatorAction.Play, clipName) { time = normalizedStartTime });
        }

        public void Play(AnimationClip clip, float normalizedStartTime = 0) => Play(clip.Name, normalizedStartTime);

        public void CrossFade(AnimationClip clip, float normalizedStartTime = 0, float fadeDuration = 0)
        {
            _animator.CrossFade(clip, normalizedStartTime, fadeDuration);
            Record(new NetAnimatorRPC(NetAnimatorAction.CrossFade, clip.Name) { time = normalizedStartTime, floatValue = fadeDuration });
        }

        public void Rebind()
        {
            _animator.Rebind();
            Record(new NetAnimatorRPC(NetAnimatorAction.Rebind));
        }

        public float speed
        {
            get => _animator.Speed;
            set
            {
                _animator.Speed = value;
                Record(new NetAnimatorRPC(NetAnimatorAction.SetSpeed) { floatValue = value });
            }
        }

        public bool applyRootMotion
        {
            get => _animator.ApplyRootMotion;
            set
            {
                _animator.ApplyRootMotion = value;
                Record(new NetAnimatorRPC(NetAnimatorAction.SetApplyRootMotion) { boolValue = value });
            }
        }

        protected override void OnObserverAdded(PlayerID player, bool isSpawner)
        {
            // The host shares the server animator, so its snapshot could overwrite newer owner updates.
            if (isSpawner || _animator.IsNotValid() || !TryGetSendTarget(player, false, out var target))
                return;

            using var data = NetAnimatorActionBatch.CreateReconcile(_dontSync, _animator);
            ReconcileState(target, data);
            _reconcilePlayers.Add(target);
        }

        public void OnTick(float delta)
        {
            if (!IsController(_ownerAuth))
            {
                if (_dirty.Count > 0)
                    _dirty.Clear();
                return;
            }

            FlushImmediately();
        }

        /// <summary>
        /// Sends the current state of the animator to the observers.
        /// </summary>
        public void Reconcile()
        {
            if (!IsController(_ownerAuth) || _animator.IsNotValid())
                return;

            using var data = NetAnimatorActionBatch.CreateReconcile(_dontSync, _animator);

            if (isServer)
                ApplyActionsOnObservers(data);
            else ForwardThroughServer(data);
        }

        /// <summary>
        /// Sends the current state of the animator to the target player.
        /// </summary>
        public void Reconcile(PlayerID target)
        {
            if (!IsController(_ownerAuth) || _animator.IsNotValid())
                return;

            using var data = NetAnimatorActionBatch.CreateReconcile(_dontSync, _animator);

            if (isServer)
                ReconcileState(target, data);
            else ForwardThroughServerToTarget(target, data);
        }

        /// <summary>
        /// Send pending actions.
        /// (if auto sync enabled it gathers changed params first)
        /// </summary>
        public void FlushImmediately()
        {
            if (_animator.IsNotValid())
                return;

            if (_autoSyncParameters)
                CheckForParameterChanges();

            if (_dirty.Count <= 0)
                return;

            var batch = new NetAnimatorActionBatch
            {
                actions = _dirty
            };

            if (isServer)
                ApplyActionsOnObservers(batch);
            else ForwardThroughServer(batch);

            _dirty.Clear();
        }

        void CheckForParameterChanges()
        {
            var graph = _animator.Graph;
            if (graph.IsNotValid())
                return;

            foreach (var param in graph.Parameters)
            {
                if (param.Trigger || _dontSync.Contains(param.Name))
                    continue;

                if (!TryCapture(_animator, param, out var action))
                    continue;

                if (_lastSent.TryGetValue(param.Name, out var last) && SameValue(last, action))
                    continue;

                Record(action);
            }
        }

        [TargetRpc(compressionLevel: CompressionLevel.Fast)]
        private void ReconcileState(PlayerID player, NetAnimatorActionBatch actions)
        {
            using (actions)
            {
                if (IsController(_ownerAuth))
                    return;

                ExecuteBatch(actions);
            }
        }

        [ServerRpc(compressionLevel: CompressionLevel.Fast)]
        private void ForwardThroughServerToTarget(PlayerID target, NetAnimatorActionBatch actions)
        {
            using (actions)
            {
                if (_ownerAuth)
                    ReconcileState(target, actions);
            }
        }

        [ServerRpc(compressionLevel: CompressionLevel.None)]
        private void ForwardThroughServer(NetAnimatorActionBatch actions)
        {
            using (actions)
            {
                if (_ownerAuth)
                {
                    ExecuteBatch(actions);
                    ApplyActionsOnObservers(actions);
                }
            }
        }

        [ObserversRpc(excludeSender: true, compressionLevel: CompressionLevel.None)]
        private void ApplyActionsOnObservers(NetAnimatorActionBatch actions)
        {
            using (actions)
            {
                if (IsController(_ownerAuth))
                    return;

                ExecuteBatch(actions);
            }
        }

        private void ExecuteBatch(NetAnimatorActionBatch actions)
        {
            if (_animator.IsNotValid() || actions.actions.list == null)
                return;

            for (var i = 0; i < actions.actions.Count; i++)
                actions.actions[i].Apply(_animator);
        }
    }
}
