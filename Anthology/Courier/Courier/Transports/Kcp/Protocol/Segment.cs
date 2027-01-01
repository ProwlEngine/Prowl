using System.IO;

namespace Prowl.Courier.Transports.Kcp.Protocol;

// KCP Segment Definition
internal sealed class Segment
{
    internal uint _cmd; // command, e.g. Kcp.CMD_ACK etc.
    internal uint _conv; // conversation

    // we need an auto scaling byte[] with a WriteBytes function.
    // MemoryStream does that perfectly, no need to reinvent the wheel.
    // note: no need to pool it, because Segment is already pooled.
    // -> starts empty, so a segment a peer sends with no data holds no buffer. pooled segments keep what they grew to.
    //
    // .data is only used for Encode(), which always fits it into a buffer.
    // the buffer is always Kcp.buffer. Kcp ctor creates the buffer of size:
    // (mtu + OVERHEAD) * 3 bytes.
    // in other words, Encode only ever writes up to the above amount of bytes.
    internal MemoryStream _data = new();

    internal uint _fastack;

    // fragment (sent as 1 byte).
    // 0 if unfragmented, otherwise fragment numbers in reverse: N,..,32,1,0
    // this way the first received segment tells us how many fragments there are.
    internal uint _frg;
    internal uint _resendts; // resend timestamp
    internal int _rto;
    internal uint _sn; // sequence number
    internal uint _ts; // timestamp
    internal uint _una;
    internal uint _wnd; // window size that the receive can currently receive
    internal uint _xmit; // retransmit count

    // ikcp_encode_seg
    // encode a segment into buffer.
    // buffer is always Kcp.buffer. Kcp ctor creates the buffer of size:
    // (mtu + OVERHEAD) * 3 bytes.
    // in other words, Encode only ever writes up to the above amount of bytes.
    internal int Encode(byte[] ptr, int offset)
    {
        int previousPosition = offset;

        offset += Utils.Encode32U(ptr, offset, _conv);
        offset += Utils.Encode8u(ptr, offset, (byte)_cmd);
        // IMPORTANT kcp encodes 'frg' as 1 byte.
        // so we can only support up to 255 fragments.
        // (which limits max message size to around 288 KB)
        offset += Utils.Encode8u(ptr, offset, (byte)_frg);
        offset += Utils.Encode16U(ptr, offset, (ushort)_wnd);
        offset += Utils.Encode32U(ptr, offset, _ts);
        offset += Utils.Encode32U(ptr, offset, _sn);
        offset += Utils.Encode32U(ptr, offset, _una);
        offset += Utils.Encode32U(ptr, offset, (uint)_data.Position);

        int written = offset - previousPosition;
        return written;
    }

    // reset to return a fresh segment to the pool
    internal void Reset()
    {
        _conv = 0;
        _cmd = 0;
        _frg = 0;
        _wnd = 0;
        _ts = 0;
        _sn = 0;
        _una = 0;
        _rto = 0;
        _xmit = 0;
        _resendts = 0;
        _fastack = 0;

        // keep buffer for next pool usage, but reset length (= bytes written)
        _data.SetLength(0);
    }
}
