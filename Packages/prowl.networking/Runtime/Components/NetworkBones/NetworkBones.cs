using System;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Network Bones")]
    public class NetworkBones : NetworkIdentity
    {
        [Header("Settings")]
        [SerializeField] private bool _ownerAuth = true;
        [SerializeField, Range(1, 128)] private int _sendRatePerSecond = 10;
        [SerializeField] private Transform[] _extraBones;
        [Header("Accuracy")]
        [SerializeField] private float _positionAccuracy = 0.01f;
        [SerializeField] private float _angleAccuracy = 0.5f;
        [SerializeField] private float _scaleAccuracy = 0.05f;
        [Header("Interpolation")]
        [SerializeField] private int _minBufferSize = 2;
        [SerializeField] private int _maxBufferSize = 3;

        private DisposableList<Transform> _bones;
        [System.NonSerialized] private BoneInfo[] _bonesInfo;

        /// <summary>
        /// Extra bones to sync on top of the ones gathered from SkinnedMeshRenderers.
        /// Must be set before this identity is spawned.
        /// </summary>
        public Transform[] extraBones
        {
            get => _extraBones;
            set => _extraBones = value;
        }

        /// <summary>
        /// Number of bones gathered for syncing. Populated once spawned.
        /// </summary>
        public int boneCount => _bones.Count;

        private Interpolated<Float3>[] _positions;
        private Interpolated<Quaternion>[] _rotations;
        private Interpolated<Float3>[] _scales;

        private DeltaModule _clientDeltaModule;
        private DeltaModule _serverDeltaModule;

        private float _sendDelta;
        private bool _cachedIsController;
        private bool _cachedConnectedOwner;

        private Action _onAfterLateUpdate;
        private int _afterLateUpdateHandle = ListenerList<Action>.InvalidHandle;

        private bool _loggedBoneMismatch;

        protected override void OnDispose()
        {
            base.OnDispose();
            if (!_bones.isDisposed)
                _bones.Dispose();
        }

        protected override void OnSpawned()
        {
            _sendDelta = 1f / _sendRatePerSecond;

            GatherBones();
            GatherBonesInfo(ref _bonesInfo);
        }

        protected override void OnSpawned(bool asServer)
        {
            _cachedConnectedOwner = hasConnectedOwner;
            _cachedIsController = IsController(_ownerAuth);

            if (asServer)
                 networkManager.TryGetModule<DeltaModule>(out _serverDeltaModule, true);
            else networkManager.TryGetModule<DeltaModule>(out _clientDeltaModule, false);
        }

        protected override void PromoteToServer()
        {
            networkManager.TryGetModule<DeltaModule>(out _serverDeltaModule, true);
            networkManager.TryGetModule<DeltaModule>(out _clientDeltaModule, false);
            _cachedIsController = IsController(_ownerAuth);
        }

        protected override void OnOwnerChanged(PlayerID? oldOwner, PlayerID? newOwner, bool asServer)
        {
            _cachedConnectedOwner = hasConnectedOwner;
            _cachedIsController = IsController(_ownerAuth);
        }

        protected override void OnOwnerDisconnected(PlayerID ownerId)
        {
            _cachedConnectedOwner = false;
            _cachedIsController = IsController(_ownerAuth);
        }

        protected override void OnOwnerReconnected(PlayerID ownerId)
        {
            _cachedConnectedOwner = hasConnectedOwner;
            _cachedIsController = IsController(_ownerAuth);
        }

        public override void OnEnable()
        {
            _onAfterLateUpdate ??= AfterLateUpdate;
            _afterLateUpdateHandle = NetworkLoop.afterLateUpdate.Add(_onAfterLateUpdate);

            if (!isSpawned)
                return;

            for (var bIdx = 0; bIdx < _bones.Count; bIdx++)
            {
                _positions[bIdx].Teleport(_bones[bIdx].LocalPosition);
                _rotations[bIdx].Teleport(_bones[bIdx].LocalRotation);
                _scales[bIdx].Teleport(_bones[bIdx].LocalScale);
            }
        }

        public override void OnDisable()
        {
            NetworkLoop.afterLateUpdate.RemoveAt(_afterLateUpdateHandle, _onAfterLateUpdate);
            _afterLateUpdateHandle = ListenerList<Action>.InvalidHandle;
        }

        private void GatherBones()
        {
            using var renderers = DisposableList<SkinnedMeshRenderer>.Create(32);

            GameObject.GetComponentsInChildren<SkinnedMeshRenderer>(true, renderers.list);
            if (_bones.isDisposed)
                _bones = DisposableList<Transform>.Create(512);
            else _bones.Clear();

            for (var rIdx = 0; rIdx < renderers.list.Count; rIdx++)
            {
                var r = renderers.list[rIdx];
                var bones = r.Bones;
                if (bones == null)
                    continue;

                for (int bIdx = 0; bIdx < bones.Length; bIdx++)
                {
                    if (bones[bIdx] != null && !_bones.Contains(bones[bIdx]))
                        _bones.Add(bones[bIdx]);
                }
            }

            if (_extraBones != null)
            {
                for (var bIdx = 0; bIdx < _extraBones.Length; bIdx++)
                {
                    var bone = _extraBones[bIdx];

                    if (bone.IsNotValid())
                        continue;

                    if (!_bones.Contains(bone))
                        _bones.Add(bone);
                }
            }

            _positions = new Interpolated<Float3>[_bones.Count];
            _rotations = new Interpolated<Quaternion>[_bones.Count];
            _scales = new Interpolated<Float3>[_bones.Count];
            _bonesInfo = new BoneInfo[_bones.Count];

            var nid = id!.Value;

            for (var bIdx = 0; bIdx < _bones.Count; bIdx++)
            {
                var posId = new NetworkBoneID(sceneId, nid, bIdx, BoneInfoType.Position);
                var rotId = new NetworkBoneID(sceneId, nid, bIdx, BoneInfoType.Rotation);
                var scaleId = new NetworkBoneID(sceneId, nid, bIdx, BoneInfoType.Scale);
                _bonesInfo[bIdx] = new BoneInfo
                {
                    posHash = posId,
                    rotHash = rotId,
                    scaleHash = scaleId,
                    posKeyHash = DeltaModule.GetKeyHash(posId),
                    rotKeyHash = DeltaModule.GetKeyHash(rotId),
                    scaleKeyHash = DeltaModule.GetKeyHash(scaleId),
                };
                _positions[bIdx] = new Interpolated<Float3>(Maths.Lerp, _sendDelta, _bones[bIdx].LocalPosition, _maxBufferSize, _minBufferSize);
                _rotations[bIdx] = new Interpolated<Quaternion>(Quaternion.Slerp, _sendDelta, _bones[bIdx].LocalRotation, _maxBufferSize, _minBufferSize);
                _scales[bIdx] = new Interpolated<Float3>(Maths.Lerp, _sendDelta, _bones[bIdx].LocalScale, _maxBufferSize, _minBufferSize);
            }
        }

        private void GatherBonesInfo(ref BoneInfo[] info)
        {
            for (var i = 0; i < _bones.Count; i++)
            {
                var bone = _bones[i];
                ref var boneInfo = ref info[i];
                boneInfo.localScale = bone.LocalScale;
                boneInfo.localPosition = bone.LocalPosition;
                boneInfo.localRotation = bone.LocalRotation;
            }
        }

        private float _accumulateTime;

        private void AfterLateUpdate()
        {
            if (!isSpawned)
                return;

            if (_bones.Count == 0)
                return;

            bool asServer = isServer;

            _accumulateTime += Time.UnscaledDeltaTime;

            // if we dont control it, update from incoming data
            if (!_cachedIsController)
            {
                UpdateVisuals();

                // if we are server we still need to propagate it to the rest
                if (asServer && ConsumeTick() && _serverDeltaModule != null)
                    SendTransforms(_serverDeltaModule, true);
                return;
            }

            if (!ConsumeTick())
                return;

            var module = asServer ? _serverDeltaModule : _clientDeltaModule;

            if (module != null)
            {
                GatherBonesInfo(ref _bonesInfo);
                SendTransforms(module, asServer);
            }
        }

        private bool ConsumeTick()
        {
            if (_accumulateTime < _sendDelta)
                return false;

            int deltasNeeded = (int)(_accumulateTime / _sendDelta);
            _accumulateTime -= _sendDelta * deltasNeeded;
            return true;
        }

        private void UpdateVisuals()
        {
            float dt = Time.UnscaledDeltaTime;
            for (var i = 0; i < _bones.Count; i++)
            {
                var bone = _bones[i];
                ref var boneInfo = ref _bonesInfo[i];

                var locPos = _positions[i].Advance(dt);
                var locRot = _rotations[i].Advance(dt);
                var locScale = _scales[i].Advance(dt);

                bone.SetLocalPositionAndRotation(locPos, locRot);
                bone.LocalScale = locScale;

                boneInfo.localPosition = locPos;
                boneInfo.localRotation = locRot;
                boneInfo.localScale = locScale;
            }
        }

        const int MAX_BONE_ENTRY_SIZE = 32; // worst-case single bone delta write ~26 bytes, rounded up
        const int RPC_BONE_PARAMS_SIZE = 10; // startingIdx + count + BitPacker size prefix per bone RPC

        void SendTransforms(DeltaModule module, bool asServer)
        {
            if (asServer)
            {
                bool checkOwner = _ownerAuth && _cachedConnectedOwner;
                for (var i = 0; i < observers.Count; i++)
                {
                    if (!TryGetSendTarget(observers[i], checkOwner, out var observer))
                        continue;

                    int mtu = networkManager.GetMTU(observer, Channel.Unreliable, true) -
                              RPCBatch.MAX_HEADER_SIZE - RPC_BONE_PARAMS_SIZE;

                    SendPositions(observer, mtu, module);
                    SendRotations(observer, mtu, module);
                    SendScales(observer, mtu, module);
                }
            }
            else if (!isServer)
            {
                int mtu = networkManager.GetMTU(PlayerID.Server, Channel.Unreliable, false) -
                          RPCBatch.MAX_HEADER_SIZE - RPC_BONE_PARAMS_SIZE;

                SendPositions(default, mtu, module);
                SendRotations(default, mtu, module);
                SendScales(default, mtu, module);
            }
        }

        private Int3 CompressPosition(Float3 position)
        {
            int x = Maths.RoundToInt(position.X / _positionAccuracy);
            int y = Maths.RoundToInt(position.Y / _positionAccuracy);
            int z = Maths.RoundToInt(position.Z / _positionAccuracy);
            return new Int3(x, y, z);
        }

        private Float3 DecompressPosition(Int3 position)
        {
            return new Float3(
                position.X * _positionAccuracy,
                position.Y * _positionAccuracy,
                position.Z * _positionAccuracy
            );
        }

        private Int3 CompressEuler(Float3 euler)
        {
            int x = Maths.RoundToInt(euler.X / _angleAccuracy);
            int y = Maths.RoundToInt(euler.Y / _angleAccuracy);
            int z = Maths.RoundToInt(euler.Z / _angleAccuracy);
            return new Int3(x, y, z);
        }

        private Float3 DecompressEuler(Int3 euler)
        {
            return new Float3(
                euler.X * _angleAccuracy,
                euler.Y * _angleAccuracy,
                euler.Z * _angleAccuracy
            );
        }

        private Int3 CompressScale(Float3 scale)
        {
            int x = Maths.RoundToInt(scale.X / _scaleAccuracy);
            int y = Maths.RoundToInt(scale.Y / _scaleAccuracy);
            int z = Maths.RoundToInt(scale.Z / _scaleAccuracy);
            return new Int3(x, y, z);
        }

        private Float3 DecompressScale(Int3 scale)
        {
            return new Float3(
                scale.X * _scaleAccuracy,
                scale.Y * _scaleAccuracy,
                scale.Z * _scaleAccuracy
            );
        }

        private bool ValidateBoneRange(PackedUInt startingIdx, PackedUInt count)
        {
            if (startingIdx.value + count.value <= (uint)_bones.Count)
                return true;

            if (!_loggedBoneMismatch)
            {
                _loggedBoneMismatch = true;
                Debug.LogError($"NetworkBones '{Name}': bone set mismatch, peer synced bones {startingIdx.value}..{startingIdx.value + count.value} but only {_bones.Count} were gathered locally. " +
                    "The rigs differ between peers (mesh import settings, stripped transforms or extraBones mismatch); ignoring their bone data.");
            }

            return false;
        }

        delegate void Forward(PlayerID observer, PackedUInt startingIdx, PackedUInt count, BitPacker data);
        delegate bool Write(BitPacker packer, DeltaModule module, PlayerID player, BoneInfo info, ref PackedUInt cachedKey);

        void Pack(PlayerID observer, int MTU, DeltaModule module, Forward forward, Write write)
        {
            using var packer = BitPackerPool.Get();
            PackedUInt cache = default;
            uint lastIndex = 0;
            bool writtenAny = false;

            for (uint b = 0; b < _bones.Count; b++)
            {
                if (writtenAny && packer.positionInBytes + MAX_BONE_ENTRY_SIZE > MTU)
                {
                    var count = b - lastIndex;
                    forward(observer, lastIndex, count, packer);

                    cache = default;
                    lastIndex = b;
                    packer.ResetPosition();
                    writtenAny = false;
                }

                writtenAny = write(packer, module, observer, _bonesInfo[b], ref cache) || writtenAny;
            }

            if (writtenAny && packer.positionInBits > 0)
            {
                var count = (uint)_bones.Count - lastIndex;
                forward(observer, lastIndex, count, packer);
            }
        }

        private void SendPositions(PlayerID observer, int MTU, DeltaModule module) =>
            Pack(observer, MTU, module, ForwardPositions, WritePosition);

        bool WritePosition(BitPacker packer, DeltaModule module, PlayerID player, BoneInfo info, ref PackedUInt cachedKey)
        {
            var newPos = CompressPosition(info.localPosition);
            return module.Write<Int3>(packer, player, info.posKeyHash, newPos, ref cachedKey);
        }

        private void ForwardPositions(PlayerID observer, PackedUInt startingIdx, PackedUInt count, BitPacker data)
        {
            if (observer == default)
                 RpcPositionsToServer(startingIdx, count, data);
            else RpcPositions(observer, startingIdx, count, data);
        }

        [TargetRpc(channel: Channel.Unreliable)]
        private void RpcPositions(PlayerID target, PackedUInt startingIdx, PackedUInt count, BitPacker data,
            RPCInfo info = default)
        {
            using (data)
                ReadPositions(info.sender, startingIdx, count, data, _clientDeltaModule);
        }

        [ServerRpc(channel: Channel.Unreliable)]
        private void RpcPositionsToServer(PackedUInt startingIdx, PackedUInt count, BitPacker data, RPCInfo info = default)
        {
            using (data)
            {
                if (!_ownerAuth)
                    return;
                ReadPositions(info.sender, startingIdx, count, data, _serverDeltaModule);
            }
        }

        private void ReadPositions(PlayerID sender, PackedUInt startingIdx, PackedUInt count, BitPacker packer, DeltaModule module)
        {
            if (_bonesInfo == null)
                return;

            if (!ValidateBoneRange(startingIdx, count))
                return;

            uint lastIndex = startingIdx + count;
            PackedUInt cache = default;

            for (uint i = startingIdx; i < lastIndex; i++)
            {
                var boneInfo = _bonesInfo[(int)i];
                Int3 newPos = default;
                module.Read<Int3>(packer, boneInfo.posKeyHash, sender, ref newPos, ref cache);
                _positions[i].Add(DecompressPosition(newPos));
            }
        }

        private void SendRotations(PlayerID observer, int MTU, DeltaModule module)
            => Pack(observer, MTU, module, ForwardRotations, WriteRotation);

        bool WriteRotation(BitPacker packer, DeltaModule module, PlayerID player, BoneInfo info, ref PackedUInt cachedKey)
        {
            var newRot = CompressEuler(info.localRotation.EulerAngles);
            return module.Write<Int3>(packer, player, info.rotKeyHash, newRot, ref cachedKey);
        }

        private void ForwardRotations(PlayerID observer, PackedUInt startingIdx, PackedUInt count, BitPacker data)
        {
            if (observer == default)
                RpcRotationsToServer(startingIdx, count, data);
            else RpcRotations(observer, startingIdx, count, data);
        }

        [TargetRpc(channel: Channel.Unreliable)]
        private void RpcRotations(PlayerID target, PackedUInt startingIdx, PackedUInt count, BitPacker data,
            RPCInfo info = default)
        {
            using (data)
                ReadRotations(info.sender, startingIdx, count, data, _clientDeltaModule);
        }

        [ServerRpc(channel: Channel.Unreliable)]
        private void RpcRotationsToServer(PackedUInt startingIdx, PackedUInt count, BitPacker data, RPCInfo info = default)
        {
            using (data)
            {
                if (!_ownerAuth)
                    return;
                ReadRotations(info.sender, startingIdx, count, data, _serverDeltaModule);
            }
        }

        private void ReadRotations(PlayerID sender, PackedUInt startingIdx, PackedUInt count, BitPacker packer, DeltaModule module)
        {
            if (_bonesInfo == null)
                return;

            if (!ValidateBoneRange(startingIdx, count))
                return;

            uint lastIndex = startingIdx + count;
            PackedUInt cache = default;

            for (uint i = startingIdx; i < lastIndex; i++)
            {
                var boneInfo = _bonesInfo[(int)i];
                Int3 newRot = default;
                module.Read<Int3>(packer, boneInfo.rotKeyHash, sender, ref newRot, ref cache);
                _rotations[i].Add(Quaternion.FromEuler(DecompressEuler(newRot)));
            }
        }

        private void SendScales(PlayerID observer, int MTU, DeltaModule module)
            => Pack(observer, MTU, module, ForwardScales, WriteScale);

        bool WriteScale(BitPacker packer, DeltaModule module, PlayerID player, BoneInfo info, ref PackedUInt cachedKey)
        {
            var newScale = CompressScale(info.localScale);
            return module.Write<Int3>(packer, player, info.scaleKeyHash, newScale, ref cachedKey);
        }

        private void ForwardScales(PlayerID observer, PackedUInt startingIdx, PackedUInt count, BitPacker data)
        {
            if (observer == default)
                RpcScalesToServer(startingIdx, count, data);
            else RpcScales(observer, startingIdx, count, data);
        }

        [TargetRpc(channel: Channel.Unreliable)]
        private void RpcScales(PlayerID target, PackedUInt startingIdx, PackedUInt count, BitPacker data,
            RPCInfo info = default)
        {
            using (data)
                ReadScales(info.sender, startingIdx, count, data, _clientDeltaModule);
        }

        [ServerRpc(channel: Channel.Unreliable)]
        private void RpcScalesToServer(PackedUInt startingIdx, PackedUInt count, BitPacker data, RPCInfo info = default)
        {
            using (data)
            {
                if (!_ownerAuth)
                    return;
                ReadScales(info.sender, startingIdx, count, data, _serverDeltaModule);
            }
        }

        private void ReadScales(PlayerID sender, PackedUInt startingIdx, PackedUInt count, BitPacker packer, DeltaModule module)
        {
            if (_bonesInfo == null)
                return;

            if (!ValidateBoneRange(startingIdx, count))
                return;

            uint lastIndex = startingIdx + count;
            PackedUInt cache = default;

            for (uint i = startingIdx; i < lastIndex; i++)
            {
                var boneInfo = _bonesInfo[(int)i];
                Int3 newScale = default;
                module.Read<Int3>(packer, boneInfo.scaleKeyHash, sender, ref newScale, ref cache);
                _scales[i].Add(DecompressScale(newScale));
            }
        }
    }
}
