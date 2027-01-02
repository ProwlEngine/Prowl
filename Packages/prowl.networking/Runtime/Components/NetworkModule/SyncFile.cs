using System;
using System.IO;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [Serializable]
    public abstract class SyncFile<T> : SyncBigData
    {
        [SerializeField] private string _filePath;

        private T _content;

        public T content => _content;

        public event Action<T> onDataChanged;

        public string filePath
        {
            get => _filePath;
            set
            {
                var trimmed = value?.Trim('"');
                if (_filePath != trimmed || !hasData)
                {
                    _filePath = trimmed;
                    FilePathChanged();
                }
            }
        }

        protected SyncFile(bool ownerAuth = false, int maxKBPerSec = 15, bool ownerOnly = false) : base(ownerAuth, maxKBPerSec, ownerOnly) { }

        public abstract void FromBytes(ArraySegment<byte> bytes, ref T content);

        public override void OnPoolReset()
        {
            base.OnPoolReset();
            _content = default;
        }

        private void FilePathChanged()
        {
            if (!File.Exists(_filePath))
            {
                SetData(default);
                return;
            }

            SetData(File.ReadAllBytes(_filePath));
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
