using System;
using Prowl.Runtime;
namespace Prowl.Networking
{
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public class ServerOnlyAttribute : Attribute
    {
        public ServerOnlyAttribute(StripCodeModeOverride stripCodeMode = StripCodeModeOverride.Settings) { }
    }
}
