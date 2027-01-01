using System;

using Prowl.Runtime;
namespace Prowl.Networking
{
    public class BypassLoggingException : Exception
    {
        public static readonly BypassLoggingException instance = new BypassLoggingException();
    }
}
