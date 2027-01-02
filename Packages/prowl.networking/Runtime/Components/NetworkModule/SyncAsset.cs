using System;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [Serializable]
    public abstract class SyncAsset<T> : SyncBigData where T : EngineObject
    {
        private T _content;

        public T asset => _content;

        public event Action<T> onDataChanged;

        public T assetToSync
        {
            get => _content;
            set
            {
                if (_content != value)
                {
                    _content = value;
                    AssetChanged();
                }
            }
        }

        protected SyncAsset(bool ownerAuth = false, int maxKBPerSec = 15, bool ownerOnly = false) : base(ownerAuth, maxKBPerSec, ownerOnly) { }

        public abstract void FromBytes(ArraySegment<byte> bytes, ref T content);

        public abstract ArraySegment<byte> GetBytes(T content);

        public override void OnPoolReset()
        {
            base.OnPoolReset();
            _content = default;
        }

        private void AssetChanged()
        {
            if (_content.IsNotValid())
            {
                SetData(default);
                return;
            }

            SetData(GetBytes(_content));
        }

        protected override void OnDataReady()
        {
            if (data.Count == 0)
            {
                _content = default;
                onDataChanged?.Invoke(_content);
                return;
            }

            FromBytes(data, ref _content);
            onDataChanged?.Invoke(_content);
        }
    }
}
