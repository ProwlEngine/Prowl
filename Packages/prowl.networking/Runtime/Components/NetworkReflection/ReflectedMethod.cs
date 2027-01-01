using System;
using System.Reflection;

using Prowl.Runtime;
namespace Prowl.Networking
{
    internal class ReflectedMethod
    {
        public readonly string name;
        public readonly ReflectionRPCType rpcType;
        readonly MethodInfo _method;

        public ReflectedMethod(EngineObject target, ReflectionMethodData data)
        {
            var type = target.GetType();
            name = data.name;
            rpcType = data.rpcType;
            _method = data.GetMethod(type);

            if (_method == null)
                Debug.LogError($"Method '{name}' not found on {type.Name}");
        }

        public void Invoke(EngineObject target, object[] args)
        {
            if (_method == null)
            {
                Debug.LogError($"Method '{name}' is null, aborting");
                return;
            }

            _method.Invoke(target, args);
        }
    }
}
