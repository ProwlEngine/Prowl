using Prowl.Runtime;

using Xunit;

namespace Prowl.Runtime.Test;

public class WindowEventTests
{
    private static void Throws(float dt) => throw new InvalidOperationException("handler broke");

    [Fact]
    public void ThrowingHandler_DoesNotStopOthers_AndIsLoggedOnce()
    {
        int ran = 0;
        Action<float> handlers = Throws;
        handlers += _ => ran++;

        var logged = new List<LogEvent>();
        void Capture(LogEvent e)
        {
            if (e.Message.Contains("handler broke")) lock (logged) logged.Add(e);
        }

        Debug.ClearReportedOnce();
        Debug.OnLog += Capture;
        try
        {
            for (int i = 0; i < 3; i++) Window.Raise(handlers, 0.016f, "Update");
        }
        finally { Debug.OnLog -= Capture; }

        Assert.Equal(3, ran);
        LogEvent log = Assert.Single(logged);
        Assert.Equal(LogSeverity.Exception, log.Severity);
    }
}
