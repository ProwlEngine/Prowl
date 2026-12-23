using System;
using Prowl.Runtime;
namespace Prowl.Networking
{
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class ServerAttribute : Attribute
    {
        public ServerAttribute() { }
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class OwnerAttribute : Attribute
    {
        public OwnerAttribute() { }
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class ClientAttribute : Attribute
    {
        public ClientAttribute() { }
    }
}
