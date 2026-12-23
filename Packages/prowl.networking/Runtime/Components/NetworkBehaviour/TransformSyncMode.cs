using System;
using Prowl.Runtime;
namespace Prowl.Networking
{
    [Flags]
    [Serializable]
    public enum TransformSyncMode : byte
    {
        None,
        Position = 1,
        Rotation = 2,
        Scale = 4
    }
}