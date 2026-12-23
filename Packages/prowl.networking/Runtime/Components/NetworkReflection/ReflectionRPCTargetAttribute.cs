using System;

using Prowl.Runtime;
namespace Prowl.Networking
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public class ReflectionRPCTargetAttribute : Attribute
    {
        public Type TargetType { get; }

        public ReflectionRPCTargetAttribute(Type targetType)
        {
            TargetType = targetType;
        }
    }
}
