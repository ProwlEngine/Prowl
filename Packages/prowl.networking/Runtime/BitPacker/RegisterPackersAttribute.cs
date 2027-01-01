using System;
using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    [AttributeUsage(AttributeTargets.Method)]
    public class RegisterPackersAttribute : Attribute
    {
        public readonly int priority;

        /// <summary>
        /// Register packers
        /// </summary>
        /// <param name="priority">Higher priority means packer will be called first</param>
        public RegisterPackersAttribute(int priority = 0)
        {
            this.priority = priority;
        }
    }
}
