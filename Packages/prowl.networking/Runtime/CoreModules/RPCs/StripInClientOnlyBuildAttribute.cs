using System;

using Prowl.Runtime;
namespace Prowl.Networking
{
    /// <summary>
    /// In builds compiled with NETWORKING_CLIENT_ONLY_BUILDS, the body of this method is removed and
    /// replaced with an error log.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class StripInClientOnlyBuildAttribute : Attribute
    {
    }
}
