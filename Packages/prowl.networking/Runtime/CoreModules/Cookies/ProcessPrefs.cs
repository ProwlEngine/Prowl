using System.Collections.Generic;

using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    internal static class ProcessPrefs
    {
        static readonly Dictionary<string, string> _prefs = new Dictionary<string, string>();

        public static void Set(string key, string value)
        {
            _prefs[key] = value;
        }

        public static string Get(string key, string defaultValue = "")
        {
            return !_prefs.TryGetValue(key, out string value) ? defaultValue : value;
        }

        public static void Unset(string key)
        {
            _prefs.Remove(key);
        }
    }
}