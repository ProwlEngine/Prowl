using System.Collections.Generic;
using System.Linq;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    internal static class ComponentExtensions
    {
        public static void GetComponents<T>(this GameObject go, List<T> results) where T : class
        {
            results.Clear();
            results.AddRange(go.GetComponents(typeof(T)).OfType<T>());
        }

        public static void GetComponents<T>(this Component component, List<T> results) where T : class
            => component.GameObject.GetComponents(results);

        public static void GetComponentsInChildren<T>(this GameObject go, bool includeInactive, List<T> results) where T : class
        {
            results.Clear();
            results.AddRange(go.GetComponentsInChildren(typeof(T), true, includeInactive).OfType<T>());
        }

        public static void GetComponentsInChildren<T>(this Component component, bool includeInactive, List<T> results) where T : class
            => component.GameObject.GetComponentsInChildren(includeInactive, results);

        public static void GetComponentsInChildren<T>(this GameObject go, List<T> results) where T : class
            => go.GetComponentsInChildren(false, results);

        public static bool IsValid(this Transform transform) => transform != null && transform.GameObject.IsValid();

        public static bool IsNotValid(this Transform transform) => !transform.IsValid();
    }
}
