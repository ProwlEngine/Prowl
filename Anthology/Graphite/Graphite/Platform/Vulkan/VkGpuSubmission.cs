namespace Prowl.Graphite.Vk;

internal sealed class VkGpuSubmission : GpuSubmission
{
    private readonly VkGraphicsDevice _gd;

    internal ulong _serial;

    internal VkGpuSubmission(VkGraphicsDevice gd)
    {
        _gd = gd;
    }

    public override bool IsComplete
    {
        get
        {
            bool done = _gd.GetCompletedSerial() >= _serial;
            if (done)
                _gd.PollSubmissions();
            return done;
        }
    }

    public override bool Wait(ulong nanosecondTimeout = ulong.MaxValue)
    {
        bool done = _gd.WaitForSerial(_serial, nanosecondTimeout);
        if (done)
            _gd.PollSubmissions();
        return done;
    }
}
