using System;
using Prowl.Runtime;
namespace Prowl.Networking
{
    public enum GuardFailureAction
    {
        ReturnDefault,
        ThrowException,
        LogWarning,
        LogError,
        Ignore,
    }

    public enum GuardFailureActionOverride
    {
        Settings,
        ReturnDefault,
        ThrowException,
        LogWarning,
        LogError,
        Ignore,
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public class GuardFailureActionAttribute : Attribute
    {
        public GuardFailureActionAttribute(GuardFailureActionOverride guardFailureAction = GuardFailureActionOverride.Settings) { }
    }
}