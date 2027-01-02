using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    public delegate void ValueModifier<T>(ref T oldValue);

    internal static class DeltaSharedEncodeInfo<T>
    {
        public static readonly bool eligible =
            !System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
            (typeof(IEquatable<T>).IsAssignableFrom(typeof(T)) || typeof(T).IsEnum);
    }

    [PackerDependencies]
    public class DeltaModule : INetworkModule, IPostFixedUpdate, IPromoteToServerModule
    {

        private readonly PlayersManager _players;
        private readonly PlayersBroadcaster _broadcaster;
        private readonly Dictionary<PlayerID, Dictionary<KeyHash, ClientDeltaTracker>> _receivingTrackers;
        private readonly Dictionary<PlayerID, Dictionary<KeyHash, ClientDeltaTracker>> _sendingTrackers;

        private readonly List<DeltaAcknowledgeBatch> _acknowledgements = new ();

        private PlayerID _cachedWritePlayer;
        private Dictionary<KeyHash, ClientDeltaTracker> _cachedWriteDict;
        private PlayerID _cachedReadPlayer;
        private Dictionary<KeyHash, ClientDeltaTracker> _cachedReadDict;

        private bool _asServer;

        internal abstract class SenderKeyState : IDisposable
        {
            public abstract uint GetAckedBaseline(int playerSlot);
            public abstract void ValidateAck(int playerSlot, uint valueId);
            public abstract void ResetAck(int playerSlot, uint missingId);
            public abstract uint Cleanup(float threshold);
            public abstract void RemovePlayer(int playerSlot);
            public abstract void Dispose();
        }

        private sealed class SenderKeyState<T> : SenderKeyState
        {
            private struct Entry
            {
                public uint id;
                public T value;
                public float enterTime;
            }

            private const int MAX_HISTORY_SIZE = 64;

            private readonly List<Entry> _history = new();
            private uint[] _acked = new uint[16];
            private uint[] _ackFloor = new uint[16];
            private int _ackedLength;
            private uint _nextId = 1;
            private bool _refreshHead;
            private uint _minAcked;
            private bool _minAckedValid;

            private struct Slot
            {
                public uint baselineId;
                public bool changed;
                public BitPacker bits;
            }

            private readonly Slot[] _slots = new Slot[8];
            private int _slotCount;

            public uint headId => _history.Count > 0 ? _history[^1].id : 0;

            private int IndexOf(uint id)
            {
                int count = _history.Count;
                if (count == 0)
                    return -1;

                uint first = _history[0].id;
                if (id < first)
                    return -1;

                ulong offset = id - first;
                return offset < (ulong)count ? (int)offset : -1;
            }

            public void ReconcileHead(in T value, float now)
            {
                if (!_refreshHead && _history.Count > 0 && EqualityComparer<T>.Default.Equals(_history[^1].value, value))
                    return;

                if (_history.Count >= MAX_HISTORY_SIZE)
                    _history.RemoveAt(0);

                _history.Add(new Entry { id = _nextId++, value = value, enterTime = now });
                _refreshHead = false;
                _slotCount = 0;
            }

            public override uint GetAckedBaseline(int playerSlot)
            {
                if (playerSlot >= _ackedLength)
                    return 0;

                uint id = _acked[playerSlot];
                return id != 0 && IndexOf(id) >= 0 ? id : 0;
            }

            public bool WriteDelta(BitPacker packer, uint baselineId, in T newValue, float now)
            {
                if (baselineId != 0)
                {
                    int used = IndexOf(baselineId);
                    if (used >= 0)
                    {
                        var entry = _history[used];
                        entry.enterTime = now;
                        _history[used] = entry;
                    }
                }

                for (int i = 0; i < _slotCount; i++)
                {
                    ref var slot = ref _slots[i];
                    if (slot.baselineId != baselineId)
                        continue;

                    packer.WriteBit(slot.changed);
                    if (slot.changed)
                        packer.WriteBitsWithoutConsumingIt(slot.bits, slot.bits.positionInBits);
                    return slot.changed;
                }

                T oldValue = default;
                if (baselineId != 0)
                {
                    int index = IndexOf(baselineId);
                    if (index >= 0)
                        oldValue = _history[index].value;
                }

                int slotIndex = _slotCount < _slots.Length ? _slotCount++ : _slots.Length - 1;
                ref var target = ref _slots[slotIndex];
                target.bits ??= BitPackerPool.Get();
                target.bits.ResetPositionAndMode(false);
                bool changed = DeltaPacker<T>.Write(target.bits, oldValue, newValue);
                packer.WriteBit(changed);
                if (changed)
                    packer.WriteBitsWithoutConsumingIt(target.bits, target.bits.positionInBits);

                target.baselineId = baselineId;
                target.changed = changed;
                return changed;
            }

            public override void ValidateAck(int playerSlot, uint valueId)
            {
                if (playerSlot >= _acked.Length)
                {
                    int size = _acked.Length;
                    while (size <= playerSlot)
                        size *= 2;
                    Array.Resize(ref _acked, size);
                    Array.Resize(ref _ackFloor, size);
                }

                if (playerSlot >= _ackedLength)
                    _ackedLength = playerSlot + 1;

                if (valueId <= _ackFloor[playerSlot])
                    return;

                uint existing = _acked[playerSlot];

                if (existing != 0)
                {
                    if (existing >= valueId)
                        return;

                    if (existing == _minAcked)
                        _minAckedValid = false;
                }
                else if (_minAckedValid && valueId < _minAcked)
                {
                    _minAcked = valueId;
                }

                _acked[playerSlot] = valueId;
            }

            public override void ResetAck(int playerSlot, uint missingId)
            {
                if (missingId == 0 || playerSlot >= _ackedLength)
                    return;

                uint generated = _nextId - 1;
                uint bounded = missingId < generated ? missingId : generated;
                if (bounded > _ackFloor[playerSlot])
                    _ackFloor[playerSlot] = bounded;

                _refreshHead |= headId != 0 && headId <= _ackFloor[playerSlot];

                uint acked = _acked[playerSlot];
                if (acked == 0 || acked > missingId)
                    return;

                _acked[playerSlot] = 0;
                if (acked == _minAcked)
                    _minAckedValid = false;
            }

            private uint GetMinAcked()
            {
                if (_minAckedValid)
                    return _minAcked;

                uint minAcked = uint.MaxValue;
                for (int i = 0; i < _ackedLength; i++)
                {
                    uint id = _acked[i];
                    if (id != 0 && id < minAcked)
                        minAcked = id;
                }

                _minAcked = minAcked;
                _minAckedValid = true;
                return minAcked;
            }

            public override uint Cleanup(float threshold)
            {
                if (_history.Count < MAX_HISTORY_SIZE)
                    return 0;

                uint minAcked = GetMinAcked();

                int removeUpTo = 0;
                while (removeUpTo < _history.Count &&
                       _history[removeUpTo].enterTime < threshold &&
                       _history[removeUpTo].id < minAcked)
                    removeUpTo++;

                if (removeUpTo == 0)
                    return 0;

                _history.RemoveRange(0, removeUpTo);
                return _history.Count > 0 ? _history[0].id : 0;
            }

            public override void RemovePlayer(int playerSlot)
            {
                if (playerSlot >= _ackedLength)
                    return;

                uint removed = _acked[playerSlot];
                _acked[playerSlot] = 0;
                _ackFloor[playerSlot] = 0;

                if (removed != 0 && removed == _minAcked)
                    _minAckedValid = false;
            }

            public override void Dispose()
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    _slots[i].bits?.Dispose();
                    _slots[i].bits = null;
                }
                _slotCount = 0;
                _history.Clear();
                Array.Clear(_acked, 0, _ackedLength);
                Array.Clear(_ackFloor, 0, _ackedLength);
                _ackedLength = 0;
                _refreshHead = false;
                _minAckedValid = false;
            }
        }

        private readonly Dictionary<PlayerID, int> _playerSlots = new();
        private readonly Stack<int> _freePlayerSlots = new();
        private int _playerSlotCount;
        private PlayerID _cachedSlotPlayer;
        private int _cachedSlot = -1;
        private float _frameTime;

        private float frameTime
        {
            get
            {
                if (_frameTime == 0f)
                    _frameTime = Time.UnscaledTotalTime;
                return _frameTime;
            }
        }

        internal int GetPlayerSlot(PlayerID player)
        {
            if (_cachedSlot >= 0 && _cachedSlotPlayer == player)
                return _cachedSlot;

            if (!_playerSlots.TryGetValue(player, out var slot))
            {
                slot = _freePlayerSlots.Count > 0 ? _freePlayerSlots.Pop() : _playerSlotCount++;
                _playerSlots[player] = slot;
            }

            _cachedSlotPlayer = player;
            _cachedSlot = slot;
            return slot;
        }

        private void ReleasePlayerSlot(PlayerID player)
        {
            if (!_playerSlots.Remove(player, out var slot))
                return;

            foreach (var state in _senderKeyStates.Values)
                state.RemovePlayer(slot);

            _freePlayerSlots.Push(slot);
            _cachedSlot = -1;
        }

        private readonly Dictionary<KeyHash, SenderKeyState> _senderKeyStates = new();
        private readonly Dictionary<ulong, SenderKeyState> _senderKeyStatesByWireHash = new();
        private KeyHash _cachedSenderKey;
        private SenderKeyState _cachedSenderState;

        private static ulong WireKey(uint typeHash, uint keyHash) => ((ulong)typeHash << 32) | keyHash;

        public DeltaModule(PlayersManager players, PlayersBroadcaster broadcaster)
        {
            _players = players;
            _broadcaster = broadcaster;
            _receivingTrackers = new Dictionary<PlayerID, Dictionary<KeyHash, ClientDeltaTracker>>();
            _sendingTrackers = new Dictionary<PlayerID, Dictionary<KeyHash, ClientDeltaTracker>>();
        }

        public void PromoteToServerModule()
        {
            _asServer = true;
            _acknowledgements.Clear();
            ClearTrackers();
        }

        public void PostPromoteToServerModule() { }

        public void Enable(bool asServer)
        {
            _asServer = asServer;
            _players.onPlayerLeft += OnPlayerLeft;
            _broadcaster.Subscribe<DeltaBatch>(AcknowledgeBatch);
            _broadcaster.Subscribe<DeltaAcknowledge>(Acknowledge);
            _broadcaster.Subscribe<DeltaCleanup>(Cleanup);
            _broadcaster.Subscribe<DeltaCleanupBatch>(CleanupBatch);
            _broadcaster.Subscribe<DeltaBaselineMissing>(BaselineMissing);
        }

        public void Disable(bool asServer)
        {
            _players.onPlayerLeft -= OnPlayerLeft;
            _broadcaster.Unsubscribe<DeltaBatch>(AcknowledgeBatch);
            _broadcaster.Unsubscribe<DeltaAcknowledge>(Acknowledge);
            _broadcaster.Unsubscribe<DeltaCleanup>(Cleanup);
            _broadcaster.Unsubscribe<DeltaCleanupBatch>(CleanupBatch);
            _broadcaster.Unsubscribe<DeltaBaselineMissing>(BaselineMissing);

            ClearTrackers();
        }

        private void ClearTrackers()
        {
            foreach (var clientDict in _sendingTrackers.Values)
            {
                foreach (var tracker in clientDict.Values)
                    tracker.Dispose();
            }

            foreach (var receiveDict in _receivingTrackers.Values)
            {
                foreach (var tracker in receiveDict.Values)
                    tracker.Dispose();
            }

            _sendingTrackers.Clear();
            _receivingTrackers.Clear();

            _cachedWritePlayer = default;
            _cachedWriteDict = null;
            _cachedReadPlayer = default;
            _cachedReadDict = null;

            foreach (var state in _senderKeyStates.Values)
                state.Dispose();
            _senderKeyStates.Clear();
            _senderKeyStatesByWireHash.Clear();
            _cachedSenderKey = default;
            _cachedSenderState = null;
            _playerSlots.Clear();
            _freePlayerSlots.Clear();
            _playerSlotCount = 0;
            _cachedSlot = -1;
        }

        private void OnPlayerLeft(PlayerID player, bool asServer)
        {
            ReleasePlayerSlot(player);

            if (_receivingTrackers.Remove(player, out var receiveDict))
            {
                foreach (var tracker in receiveDict.Values)
                    tracker.Dispose();

                if (_cachedReadPlayer == player)
                {
                    _cachedReadPlayer = default;
                    _cachedReadDict = null;
                }
            }

            if (_sendingTrackers.Remove(player, out var clientDict))
            {
                foreach (var tracker in clientDict.Values)
                    tracker.Dispose();

                if (_cachedWritePlayer == player)
                {
                    _cachedWritePlayer = default;
                    _cachedWriteDict = null;
                }
            }
        }

        // The server keeps one set of receiving trackers per sender, a client only ever receives from the server.
        private PlayerID GetReceivingKey(PlayerID sender)
        {
            return _asServer ? sender : _players?.localPlayerId ?? default;
        }

        private ClientDeltaTracker GetTracker(PlayerID player, KeyHash key, bool isWriting)
        {
            var dictionary = isWriting ? _sendingTrackers : _receivingTrackers;
            if (!dictionary.TryGetValue(player, out var clientDict))
            {
                clientDict = new Dictionary<KeyHash, ClientDeltaTracker>();
                dictionary[player] = clientDict;
            }
            return clientDict.GetValueOrDefault(key);
        }

        private ClientDeltaTracker<T> GetOrCreateTracker<T>(PlayerID player, uint keyHash, bool isWriting)
        {
            Dictionary<KeyHash, ClientDeltaTracker> clientDict;

            if (isWriting)
            {
                if (_cachedWritePlayer == player && _cachedWriteDict != null)
                {
                    clientDict = _cachedWriteDict;
                }
                else
                {
                    if (!_sendingTrackers.TryGetValue(player, out clientDict))
                    {
                        clientDict = new Dictionary<KeyHash, ClientDeltaTracker>();
                        _sendingTrackers[player] = clientDict;
                    }
                    _cachedWritePlayer = player;
                    _cachedWriteDict = clientDict;
                }
            }
            else
            {
                if (_cachedReadPlayer == player && _cachedReadDict != null)
                {
                    clientDict = _cachedReadDict;
                }
                else
                {
                    if (!_receivingTrackers.TryGetValue(player, out clientDict))
                    {
                        clientDict = new Dictionary<KeyHash, ClientDeltaTracker>();
                        _receivingTrackers[player] = clientDict;
                    }
                    _cachedReadPlayer = player;
                    _cachedReadDict = clientDict;
                }
            }

            var key = new KeyHash(typeof(T), keyHash);
            if (!clientDict.TryGetValue(key, out var tracker))
            {
                var result = new ClientDeltaTracker<T>();
                tracker = result;
                clientDict[key] = tracker;
                return result;
            }

            if (tracker is not ClientDeltaTracker<T> typedTracker)
                throw new Exception($"Tracker for key {key} is not of type {typeof(ClientDeltaTracker<T>).Name}");

            return typedTracker;
        }

        public bool Write<Key, T>(BitPacker packer, PlayerID player, Key key, T newValue) where Key : struct, IStableHashable
        {
            PackedUInt cache = default;
            return Write(packer, player, key, newValue, ref cache);
        }

        public bool WriteReliableWithModifier<Key, T>(BitPacker packer, PlayerID player, Key key, T newValue, ValueModifier<T> modifier) where Key : struct, IStableHashable
        {
            var hash = GetKeyHash(key);
            var tracker = GetOrCreateTracker<T>(player, hash, true);
            tracker.reliableStream = true;

            T oldValue = default;
            uint baselineId = 0;

            if (tracker.TryGetLast(out var lastKey, out var confirmedValue))
            {
                baselineId = lastKey;
                oldValue = Packer.Copy(confirmedValue);
            }

            Packer<PackedUInt>.Write(packer, baselineId);

            var pos = packer.positionInBits;
            packer.WriteBit(false);
            modifier(ref oldValue);
            bool changed = DeltaPacker<T>.Write(packer, oldValue, newValue);

            packer.WriteAt(pos, changed);

            if (changed)
            {
                uint newId = tracker.GenerateId();
                DeltaPacker<PackedUInt>.Write(packer, baselineId, newId);
                tracker.SetReliable(newId, newValue, true);
                if (oldValue is IDisposable disposable)
                    disposable.Dispose();
            }
            else
            {
                packer.SetBitPosition(pos + 1);
                if (baselineId != 0)
                    tracker.SetReliable(baselineId, oldValue, false);
                else if (oldValue is IDisposable disposable)
                    disposable.Dispose();
            }

            return changed;
        }

        public bool WriteReliable<Key, T>(BitPacker packer, PlayerID player, Key key, T newValue) where Key : struct, IStableHashable
        {
            var hash = GetKeyHash(key);
            var tracker = GetOrCreateTracker<T>(player, hash, true);
            tracker.reliableStream = true;

            T oldValue = default;
            uint baselineId = 0;

            if (tracker.TryGetLast(out var lastKey, out var confirmedValue))
            {
                baselineId = lastKey;
                oldValue = confirmedValue;
            }

            Packer<PackedUInt>.Write(packer, baselineId);

            var pos = packer.positionInBits;
            packer.WriteBit(false);
            bool changed = DeltaPacker<T>.Write(packer, oldValue, newValue);

            packer.WriteAt(pos, changed);

            if (changed)
            {
                uint newId = tracker.GenerateId();
                DeltaPacker<PackedUInt>.Write(packer, baselineId, newId);
                tracker.SetReliable(newId, newValue, true);
            }
            else
            {
                packer.SetBitPosition(pos + 1);
            }

            return changed;
        }

        public bool Write<Key, T>(BitPacker packer, PlayerID player, Key key, T newValue, ref PackedUInt cachedKey) where Key : struct, IStableHashable
        {
            var hash = GetKeyHash(key);
            return Write<T>(packer, player, hash, newValue, ref cachedKey);
        }

        public bool Write<T>(BitPacker packer, PlayerID player, uint precomputedHash, T newValue)
        {
            PackedUInt cache = default;
            return Write<T>(packer, player, precomputedHash, newValue, ref cache);
        }

        public bool Write<T>(BitPacker packer, PlayerID player, uint precomputedHash, T newValue, ref PackedUInt cachedKey)
        {

            if (DeltaSharedEncodeInfo<T>.eligible)
                return WriteSharedBaseline(packer, player, precomputedHash, newValue, ref cachedKey);

            var tracker = GetOrCreateTracker<T>(player, precomputedHash, true);

            T oldValue = default;

            int id = tracker.FindBestMatch(out var bestKey);

            if (id >= 0)
            {
                if (tracker.TryGetValueAtIndex(id, out var confirmedValue))
                    oldValue = confirmedValue;
                else
                {
                    Debug.LogError($"Confirmed value not found for key {precomputedHash} and {id} and player {player}");
                    oldValue = default;
                }
            }

            DeltaPacker<PackedUInt>.Write(packer, cachedKey, bestKey);
            cachedKey = bestKey;

            var pos = packer.positionInBits;
            packer.WriteBit(false);
            bool changed = DeltaPacker<T>.Write(packer, oldValue, newValue);

            packer.WriteAt(pos, changed);

            if (changed)
            {
                PackedUInt newId = tracker.GenerateId();
                DeltaPacker<PackedUInt>.Write(packer, cachedKey, newId);
                cachedKey = newId;
                tracker.Set(newId, newValue);
            }
            else
            {
                packer.SetBitPosition(pos + 1);
            }

            return changed;
        }

        private SenderKeyState<T> GetSenderKeyState<T>(uint precomputedHash)
        {
            var key = new KeyHash(typeof(T), precomputedHash);

            if (_cachedSenderState != null && _cachedSenderKey.Equals(key))
                return (SenderKeyState<T>)_cachedSenderState;

            if (!_senderKeyStates.TryGetValue(key, out var state))
            {
                state = new SenderKeyState<T>();
                _senderKeyStates[key] = state;
                _senderKeyStatesByWireHash[WireKey(Hasher.GetStableHashU32<T>(), precomputedHash)] = state;
            }

            _cachedSenderKey = key;
            _cachedSenderState = state;
            return (SenderKeyState<T>)state;
        }

        internal SenderKeyState PrepareFanoutKey<T>(uint precomputedHash, in T value)
        {
            var state = GetSenderKeyState<T>(precomputedHash);
            state.ReconcileHead(value, frameTime);
            return state;
        }

        private bool WriteSharedBaseline<T>(BitPacker packer, PlayerID player, uint precomputedHash, T newValue, ref PackedUInt cachedKey)
        {
            var state = GetSenderKeyState<T>(precomputedHash);
            state.ReconcileHead(newValue, frameTime);

            uint baselineId = state.GetAckedBaseline(GetPlayerSlot(player));

            DeltaPacker<PackedUInt>.Write(packer, cachedKey, baselineId);
            cachedKey = baselineId;

            bool changed = state.WriteDelta(packer, baselineId, newValue, frameTime);

            if (changed)
            {
                PackedUInt newId = state.headId;
                DeltaPacker<PackedUInt>.Write(packer, cachedKey, newId);
                cachedKey = newId;
            }

            return changed;
        }

        public void Read<Key, T>(BitPacker packer, Key key, PlayerID sender, ref T newValue) where Key : struct, IStableHashable
        {
            PackedUInt cachedKey = default;
            Read(packer, key, sender, ref newValue, ref cachedKey);
        }

        public void ReadReliable<Key, T>(BitPacker packer, Key key, ref T newValue) where Key : struct, IStableHashable
        {
            ReadReliable(packer, key, default, ref newValue);
        }

        public void ReadReliable<Key, T>(BitPacker packer, Key key, PlayerID sender, ref T newValue) where Key : struct, IStableHashable
        {
            var player = GetReceivingKey(sender);

            var keyHash = GetKeyHash(key);
            var tracker = GetOrCreateTracker<T>(player, keyHash, false);
            LastRead<T>.Clear(this);

            T oldValue = ReadReliableBaseline<T>(packer, tracker, sender, keyHash, out var baselineId, out bool changed);

            if (changed)
            {
                PackedUInt newId = default;
                DeltaPacker<T>.Read(packer, oldValue, ref newValue);
                DeltaPacker<PackedUInt>.Read(packer, baselineId, ref newId);
                tracker.SetReliable(newId, newValue, true);
                LastRead<T>.Record(this, sender, keyHash, baselineId, newId, true);
            }
            else if (baselineId != 0)
            {
                newValue = Packer.Copy(oldValue);
                LastRead<T>.Record(this, sender, keyHash, baselineId, 0, true);
            }
            else
            {
                newValue = default;
                tracker.CleanupUpTo(uint.MaxValue);
            }
        }

        public void ReadReliableWithModifier<Key, T>(BitPacker packer, Key key, ref T newValue, ValueModifier<T> modifier) where Key : struct, IStableHashable
        {
            ReadReliableWithModifier(packer, key, default, ref newValue, modifier);
        }

        public void ReadReliableWithModifier<Key, T>(BitPacker packer, Key key, PlayerID sender, ref T newValue, ValueModifier<T> modifier) where Key : struct, IStableHashable
        {
            var player = GetReceivingKey(sender);

            var keyHash = GetKeyHash(key);
            var tracker = GetOrCreateTracker<T>(player, keyHash, false);
            LastRead<T>.Clear(this);

            T baseline = ReadReliableBaseline<T>(packer, tracker, sender, keyHash, out var baselineId, out bool changed);
            var oldValue = Packer.Copy(baseline);
            modifier(ref oldValue);

            if (changed)
            {
                PackedUInt newId = default;
                DeltaPacker<T>.Read(packer, oldValue, ref newValue);
                DeltaPacker<PackedUInt>.Read(packer, baselineId, ref newId);
                tracker.SetReliable(newId, newValue, true);
                LastRead<T>.Record(this, sender, keyHash, baselineId, newId, true);

                if (oldValue is IDisposable disposable)
                    disposable.Dispose();
            }
            else
            {
                newValue = oldValue;
                if (baselineId != 0)
                {
                    tracker.SetReliable(baselineId, oldValue, true);
                    LastRead<T>.Record(this, sender, keyHash, baselineId, 0, true);
                }
                else tracker.CleanupUpTo(uint.MaxValue);
            }
        }

        private T ReadReliableBaseline<T>(BitPacker packer, ClientDeltaTracker<T> tracker, PlayerID sender,
            uint keyHash, out PackedUInt baselineId, out bool changed)
        {
            baselineId = default;
            changed = false;
            Packer<PackedUInt>.Read(packer, ref baselineId);
            Packer<bool>.Read(packer, ref changed);

            if (baselineId == 0)
                return default;

            if (tracker.TryGetLast(out var lastKey, out var value) && lastKey == baselineId)
                return value;

            SendBaselineMissing(sender, Hasher.GetStableHashU32<T>(), keyHash, baselineId);
            throw BypassLoggingException.instance;
        }

        public void Read<Key, T>(BitPacker packer, Key key, PlayerID sender, ref T newValue, ref PackedUInt cachedKey) where Key : struct, IStableHashable
        {
            var keyHash = GetKeyHash(key);
            Read<T>(packer, keyHash, sender, ref newValue, ref cachedKey);
        }

        public void Read<T>(BitPacker packer, uint precomputedHash, PlayerID sender, ref T newValue)
        {
            PackedUInt cachedKey = default;
            Read<T>(packer, precomputedHash, sender, ref newValue, ref cachedKey);
        }

        public void Read<T>(BitPacker packer, uint precomputedHash, PlayerID sender, ref T newValue, ref PackedUInt cachedKey)
        {
            var player = GetReceivingKey(sender);
            var tracker = GetOrCreateTracker<T>(player, precomputedHash, false);
            LastRead<T>.Clear(this);

            PackedUInt lastConfirmedId = default;
            DeltaPacker<PackedUInt>.Read(packer, cachedKey, ref lastConfirmedId);
            cachedKey = lastConfirmedId;

            bool changed = false;

            Packer<bool>.Read(packer, ref changed);

            T oldValue = default;

            if (lastConfirmedId != 0 && !tracker.TryGetValue(lastConfirmedId, out oldValue))
                RejectMissingBaseline<T>(tracker, sender, precomputedHash, lastConfirmedId, player);

            if (changed)
            {
                PackedUInt valueId = default;

                DeltaPacker<T>.Read(packer, oldValue, ref newValue);
                DeltaPacker<PackedUInt>.Read(packer, cachedKey, ref valueId);
                cachedKey = valueId;

                tracker.Set(valueId, newValue);
                if (valueId > tracker.highestReceivedId)
                    tracker.highestReceivedId = valueId;
                if (lastConfirmedId == 0)
                    tracker.awaitingResync = false;

                var data = new DeltaAcknowledge
                {
                    keyType = Hasher<T>.stableHash,
                    keyHash = precomputedHash,
                    valueId = valueId
                };

                Batch(sender, data);
                LastRead<T>.Record(this, sender, precomputedHash, lastConfirmedId, valueId, false);
            }
            else if (lastConfirmedId != 0)
            {
                newValue = RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? Packer.Copy(oldValue) : oldValue;
                LastRead<T>.Record(this, sender, precomputedHash, lastConfirmedId, 0, false);
            }
            else newValue = default;
        }

        private static class LastRead<T>
        {
            public static DeltaModule module;
            public static PlayerID sender;
            public static uint keyHash;
            public static uint baselineId;
            public static uint valueId;
            public static bool reliable;
            public static int frame;
            public static uint rejectedKeyHash;
            public static uint rejectedBaselineId;
            public static uint rejectedValueId;

            public static void Clear(DeltaModule owner)
            {
                if (module == owner)
                    module = null;
            }

            public static void Record(DeltaModule owner, PlayerID from, uint hash, uint baseline, uint value, bool isReliable)
            {
                module = owner;
                sender = from;
                keyHash = hash;
                baselineId = baseline;
                valueId = value;
                reliable = isReliable;
                frame = (int)Time.FrameCount;
            }
        }

        /// <summary>
        /// Discards the value most recently delta-decoded for <typeparamref name="T"/> and makes its sender
        /// re-encode from scratch. Call it from an RPC body whose delta-packed argument failed validation:
        /// a corrupt baseline otherwise keeps decoding into the same invalid value for as long as the sender
        /// considers it acknowledged.
        /// </summary>
        public static bool RejectLastRead<T>()
        {
            var owner = LastRead<T>.module;
            if (owner == null || LastRead<T>.frame != (int)Time.FrameCount)
                return false;

            LastRead<T>.module = null;

            if (LastRead<T>.rejectedKeyHash == LastRead<T>.keyHash &&
                LastRead<T>.rejectedBaselineId == LastRead<T>.baselineId &&
                LastRead<T>.rejectedValueId == LastRead<T>.valueId)
                return true;

            LastRead<T>.rejectedKeyHash = LastRead<T>.keyHash;
            LastRead<T>.rejectedBaselineId = LastRead<T>.baselineId;
            LastRead<T>.rejectedValueId = LastRead<T>.valueId;

            if (LastRead<T>.reliable)
                owner.RejectReliableRead<T>(LastRead<T>.sender, LastRead<T>.keyHash, LastRead<T>.baselineId, LastRead<T>.valueId);
            else
                owner.RejectRead<T>(LastRead<T>.sender, LastRead<T>.keyHash, LastRead<T>.baselineId, LastRead<T>.valueId);
            return true;
        }

        private void RejectRead<T>(PlayerID sender, uint precomputedHash, uint baselineId, uint valueId)
        {
            uint keyType = Hasher.GetStableHashU32<T>();
            var player = GetReceivingKey(sender);
            var tracker = GetOrCreateTracker<T>(player, precomputedHash, false);

            uint watermark = tracker.highestReceivedId;
            if (valueId > watermark) watermark = valueId;
            if (baselineId > watermark) watermark = baselineId;

            tracker.CleanupUpTo(uint.MaxValue);
            tracker.awaitingResync = true;
            if (watermark > tracker.resyncFloor)
                tracker.resyncFloor = watermark;

            if (valueId != 0)
                WithdrawAcknowledge(sender, keyType, precomputedHash, valueId);

            if (watermark != 0)
                SendBaselineMissing(sender, keyType, precomputedHash, watermark);
        }

        private void RejectReliableRead<T>(PlayerID sender, uint precomputedHash, uint baselineId, uint valueId)
        {
            var player = GetReceivingKey(sender);
            var tracker = GetOrCreateTracker<T>(player, precomputedHash, false);
            tracker.CleanupUpTo(uint.MaxValue);

            uint latest = valueId != 0 ? valueId : baselineId;
            if (latest != 0)
                SendBaselineMissing(sender, Hasher.GetStableHashU32<T>(), precomputedHash, latest);
        }

        private void WithdrawAcknowledge(PlayerID sender, uint keyType, uint keyHash, uint valueId)
        {
            for (int i = 0; i < _acknowledgements.Count; i++)
            {
                var batch = _acknowledgements[i];
                if (batch.playerId != sender)
                    continue;

                for (int j = 0; j < batch.entries.Count; j++)
                {
                    var entry = batch.entries[j];
                    if (entry.keyType.value == keyType && entry.keyHash.value == keyHash && entry.valueId.value == valueId)
                    {
                        batch.entries.RemoveAt(j);
                        return;
                    }
                }

                return;
            }
        }

        private void SendBaselineMissing(PlayerID sender, uint keyType, uint keyHash, uint missingId)
        {
            if (_broadcaster == null)
                return;

            var nack = new DeltaBaselineMissing
            {
                keyType = keyType,
                keyHash = keyHash,
                valueId = missingId
            };

            if (_asServer)
                _broadcaster.Send(sender, nack, Channel.ReliableUnordered);
            else _broadcaster.SendToServer(nack, Channel.ReliableUnordered);
        }

        private void RejectMissingBaseline<T>(ClientDeltaTracker tracker, PlayerID sender, uint precomputedHash,
            uint missingId, PlayerID player)
        {
            if (!tracker.awaitingResync && missingId > tracker.resyncFloor && missingId >= tracker.cleanupFloor &&
                tracker.reportedMissingId != missingId)
            {
                tracker.reportedMissingId = missingId;
                Debug.LogError($"Delta baseline {missingId} missing for key {precomputedHash} and player {player}; value dropped, requested a full resync from {sender}");
            }

            SendBaselineMissing(sender, Hasher<T>.stableHash, precomputedHash, missingId);
            throw BypassLoggingException.instance;
        }

        private static readonly Comparison<DeltaAcknowledge> _ackComparer = (a, b) =>
        {
            int cmp = a.keyType.value.CompareTo(b.keyType.value);
            if (cmp != 0) return cmp;
            cmp = a.keyHash.value.CompareTo(b.keyHash.value);
            if (cmp != 0) return cmp;
            return a.valueId.value.CompareTo(b.valueId.value);
        };

        private void Batch(PlayerID sender, DeltaAcknowledge acknowledge)
        {
            int c = _acknowledgements.Count;
            for (int i = 0; i < c; i++)
            {
                var entry = _acknowledgements[i];
                if (entry.playerId != sender)
                    continue;

                entry.entries.Add(acknowledge);
                return;
            }

            var entries = DisposableList<DeltaAcknowledge>.Create(16);
            entries.Add(acknowledge);
            _acknowledgements.Add(new DeltaAcknowledgeBatch
            {
                playerId = sender,
                entries = entries
            });
        }


        public static uint GetKeyHash<T>(T key) where T : struct, IStableHashable
        {
            uint typeHash = Hasher<T>.stableHash;
            uint valueHash = key.GetStableHash();
            return Hasher.CombineHashes(typeHash, valueHash);
        }

        private void Acknowledge(PlayerID player, DeltaAcknowledge data, bool asServer)
        {
            uint removeUpTo = AcknowledgeCore(player, data, asServer);
            if (removeUpTo != 0)
                SendCleanup(player, data, removeUpTo);
        }

        private uint AcknowledgeCore(PlayerID player, DeltaAcknowledge data, bool asServer)
        {
            const float MAX_HISTORY_TIME_ALIVE = 0.5f;

            if (!asServer)
                player = default;

            if (_senderKeyStatesByWireHash.TryGetValue(WireKey(data.keyType.value, data.keyHash.value),
                    out var senderState))
            {
                senderState.ValidateAck(GetPlayerSlot(player), data.valueId.value);
                return senderState.Cleanup(frameTime - MAX_HISTORY_TIME_ALIVE);
            }

            if (!Hasher.TryGetType(data.keyType.value, out var type))
                return 0;

            var keyHash = new KeyHash(type, data.keyHash.value);
            var tracker = GetTracker(player, keyHash, true);

            if (tracker == null)
                return 0;

            tracker.ValidateId(data.valueId);
            return tracker.CleanupUpTo(MAX_HISTORY_TIME_ALIVE);
        }

        private void BaselineMissing(PlayerID player, DeltaBaselineMissing data, bool asServer)
        {
            if (!asServer)
                player = default;

            ResetBaseline(player, data.keyType.value, data.keyHash.value, data.valueId.value);
        }

        private void ResetBaseline(PlayerID player, uint keyType, uint keyHash, uint missingId)
        {
            if (_senderKeyStatesByWireHash.TryGetValue(WireKey(keyType, keyHash), out var senderState))
            {
                senderState.ResetAck(GetPlayerSlot(player), missingId);
                return;
            }

            if (!Hasher.TryGetType(keyType, out var type))
                return;

            GetTracker(player, new KeyHash(type, keyHash), true)?.ResetBaseline(missingId);
        }

        private void SendCleanup(PlayerID player, DeltaAcknowledge data, uint removeUpTo)
        {
            if (removeUpTo == 0)
                return;

            var cleanupPacket = new DeltaCleanup
            {
                keyType = data.keyType,
                keyHash = data.keyHash,
                upToId = removeUpTo
            };

            if (_asServer)
                _broadcaster.Send(player, cleanupPacket, Channel.Unreliable);
            else _broadcaster.SendToServer(cleanupPacket, Channel.Unreliable);
        }

        private void Cleanup(PlayerID sender, DeltaCleanup data, bool asserver)
        {
            ApplyCleanupByWireHash(sender, data.keyType.value, data.keyHash.value, data.upToId.value);
        }

        private void CleanupBatch(PlayerID sender, DeltaCleanupBatch data, bool asserver)
        {
            var packer = data.data.packer;
            if (packer == null || data.data.bitLength.value == 0)
                return;

            int endBit = (int)data.data.bitOrigin.value + (int)data.data.bitLength.value;
            using (data.data.AutoScope())
            {
                PackedUInt prevType = default;
                PackedUInt prevHash = default;
                PackedUInt prevUpTo = default;

                while (packer.positionInBits < endBit)
                {
                    DeltaPacker<PackedUInt>.Read(packer, prevType, ref prevType);
                    DeltaPacker<PackedUInt>.Read(packer, prevHash, ref prevHash);
                    DeltaPacker<PackedUInt>.Read(packer, prevUpTo, ref prevUpTo);

                    ApplyCleanupByWireHash(sender, prevType.value, prevHash.value, prevUpTo.value);
                }
            }
        }

        private void ApplyCleanupByWireHash(PlayerID sender, uint keyType, uint keyHash, uint upToId)
        {
            var player = GetReceivingKey(sender);

            if (!Hasher.TryGetType(keyType, out var type))
                return;

            var key = new KeyHash(type, keyHash);
            if (!_receivingTrackers.TryGetValue(player, out var clientDict) ||
                !clientDict.TryGetValue(key, out var tracker))
                return;

            ApplyCleanup(tracker, upToId);
        }

        private static void ApplyCleanup(ClientDeltaTracker tracker, uint upToId)
        {
            if (upToId > tracker.cleanupFloor)
                tracker.cleanupFloor = upToId;
            tracker.CleanupUpTo(upToId);
        }

        public void PostFixedUpdate()
        {
            _frameTime = Time.UnscaledTotalTime;
            SendAllAcks();
        }

        private void SendAllAcks()
        {
            for (int i = 0; i < _acknowledgements.Count; i++)
            {
                var batch = _acknowledgements[i];
                var entries = batch.entries;
                int count = entries.Count;
                if (count == 0)
                {
                    batch.Dispose();
                    continue;
                }

                if (count > 1)
                    entries.list.Sort(_ackComparer);

                using var packer = BitPackerPool.Get();
                int mtu = _players.GetMTU(batch.playerId, Channel.Unreliable, _asServer)
                          - BroadcastModule.MAX_HEADER_SIZE;

                PackedUInt prevType = default;
                PackedUInt prevHash = default;
                PackedUInt prevVal = default;

                for (var e = 0; e < count; e++)
                {
                    var entry = entries[e];
                    // Deduplicate sorted entries with same (keyType, keyHash): keep only the last (max valueId)
                    if (e + 1 < count &&
                        entries[e + 1].keyType.value == entry.keyType.value &&
                        entries[e + 1].keyHash.value == entry.keyHash.value)
                        continue;

                    DeltaPacker<PackedUInt>.Write(packer, prevType, entry.keyType);
                    DeltaPacker<PackedUInt>.Write(packer, prevHash, entry.keyHash);
                    DeltaPacker<PackedUInt>.Write(packer, prevVal, entry.valueId);

                    prevType = entry.keyType;
                    prevHash = entry.keyHash;
                    prevVal = entry.valueId;

                    if (packer.positionInBytes + 20 >= mtu)
                    {
                        var batchData = new DeltaBatch
                        {
                            data = new BitData(packer)
                        };

                        if (_asServer)
                            _broadcaster.Send(batch.playerId, batchData, Channel.Unreliable);
                        else _broadcaster.SendToServer(batchData, Channel.Unreliable);

                        packer.ResetPositionAndMode(false);
                        prevType = default;
                        prevHash = default;
                        prevVal = default;
                    }
                }

                if (packer.positionInBits > 0)
                {
                    var batchData = new DeltaBatch
                    {
                        data = new BitData(packer)
                    };

                    if (_asServer)
                        _broadcaster.Send(batch.playerId, batchData, Channel.Unreliable);
                    else _broadcaster.SendToServer(batchData, Channel.Unreliable);
                }

                batch.Dispose();
            }

            _acknowledgements.Clear();
        }

        private void AcknowledgeBatch(PlayerID player, DeltaBatch data, bool asserver)
        {
            var packer = data.data.packer;
            if (packer == null || data.data.bitLength.value == 0)
                return;

            int endBit = (int)data.data.bitOrigin.value + (int)data.data.bitLength.value;
            BitPacker cleanupPacker = null;
            PackedUInt prevCleanType = default;
            PackedUInt prevCleanHash = default;
            PackedUInt prevCleanUpTo = default;
            int mtu = 0;

            try
            {
                using (data.data.AutoScope())
                {
                    PackedUInt prevType = default;
                    PackedUInt prevHash = default;
                    PackedUInt prevVal = default;

                    while (packer.positionInBits < endBit)
                    {
                        DeltaPacker<PackedUInt>.Read(packer, prevType, ref prevType);
                        DeltaPacker<PackedUInt>.Read(packer, prevHash, ref prevHash);
                        DeltaPacker<PackedUInt>.Read(packer, prevVal, ref prevVal);

                        var acknowledge = new DeltaAcknowledge
                        {
                            keyType = prevType,
                            keyHash = prevHash,
                            valueId = prevVal
                        };

                        uint removeUpTo = AcknowledgeCore(player, acknowledge, asserver);
                        if (removeUpTo == 0)
                            continue;

                        if (cleanupPacker == null)
                        {
                            cleanupPacker = BitPackerPool.Get();
                            mtu = _players.GetMTU(player, Channel.Unreliable, _asServer)
                                  - BroadcastModule.MAX_HEADER_SIZE;
                        }

                        var upToPacked = new PackedUInt(removeUpTo);
                        DeltaPacker<PackedUInt>.Write(cleanupPacker, prevCleanType, prevType);
                        DeltaPacker<PackedUInt>.Write(cleanupPacker, prevCleanHash, prevHash);
                        DeltaPacker<PackedUInt>.Write(cleanupPacker, prevCleanUpTo, upToPacked);

                        prevCleanType = prevType;
                        prevCleanHash = prevHash;
                        prevCleanUpTo = upToPacked;

                        if (cleanupPacker.positionInBytes + 20 >= mtu)
                        {
                            var cleanBatch = new DeltaCleanupBatch { data = new BitData(cleanupPacker) };
                            if (_asServer)
                                _broadcaster.Send(player, cleanBatch, Channel.Unreliable);
                            else _broadcaster.SendToServer(cleanBatch, Channel.Unreliable);

                            cleanupPacker.ResetPositionAndMode(false);
                            prevCleanType = default;
                            prevCleanHash = default;
                            prevCleanUpTo = default;
                        }
                    }
                }

                if (cleanupPacker != null && cleanupPacker.positionInBits > 0)
                {
                    var cleanBatch = new DeltaCleanupBatch { data = new BitData(cleanupPacker) };
                    if (_asServer)
                        _broadcaster.Send(player, cleanBatch, Channel.Unreliable);
                    else _broadcaster.SendToServer(cleanBatch, Channel.Unreliable);
                }
            }
            finally
            {
                cleanupPacker?.Dispose();
            }
        }
    }
}
