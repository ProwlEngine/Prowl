// Kcp based on https://github.com/skywind3000/kcp
// Kept as close to original as possible.

using System;
using System.Collections.Generic;

namespace Prowl.Courier.Transports.Kcp.Protocol;

public sealed class Kcp
{
    // original Kcp has a define option, which is not defined by default:
    // #define FASTACK_CONSERVE

    public const int RTO_NDL = 30; // no delay min rto
    public const int RTO_MIN = 100; // normal min rto
    public const int RTO_DEF = 200; // default RTO
    public const int RTO_MAX = 60000; // maximum RTO
    public const int CMD_PUSH = 81; // cmd: push data
    public const int CMD_ACK = 82; // cmd: ack
    public const int CMD_WASK = 83; // cmd: window probe (ask)
    public const int CMD_WINS = 84; // cmd: window size (tell/insert)
    public const int ASK_SEND = 1; // need to send CMD_WASK
    public const int ASK_TELL = 2; // need to send CMD_WINS
    public const int WND_SND = 32; // default send window
    public const int WND_RCV = 128; // default receive window. must be >= max fragment size

    public const int
        MTU_DEF = 1200; // default MTU (reduced to 1200 to fit all cases: https://en.wikipedia.org/wiki/Maximum_transmission_unit ; steam uses 1200 too!)

    public const int ACK_FAST = 3;
    public const int INTERVAL = 100;
    public const int OVERHEAD = 24;

    public const int
        FRG_MAX = byte.MaxValue; // kcp encodes 'frg' as byte. so we can only ever send up to 255 fragments.

    public const int
        DEADLINK = 20; // default maximum amount of 'xmit' retransmissions until a segment is considered lost

    public const int THRESH_INIT = 2;
    public const int THRESH_MIN = 2;
    public const int PROBE_INIT = 7000; // 7 secs to probe window size
    public const int PROBE_LIMIT = 120000; // up to 120 secs to probe window
    public const int FASTACK_LIMIT = 5; // max times to trigger fastack

    // segment pool to avoid allocations in C#.
    // this is not part of the original C code.
    internal readonly Pool<Segment> _segmentPool = new(
        // create new segment
        () => new Segment(),
        // reset segment before reuse
        segment => segment.Reset(),
        // initial capacity. filled on demand, so idle conversations stay small.
        0
    );

    // not part of the original C code. the pool is trimmed every second to what the busiest moment of that
    // second needed, so steady traffic reuses segments and a burst doesn't pin memory.
    private const int POOL_KEEP_MIN = 32;
    private const int POOL_TRIM_INTERVAL = 1000;
    private int _pool_peak;
    private int _segments_out;
    private uint _ts_pool_trim;

    internal readonly List<AckItem> _acklist = [with(16)];
    private readonly uint _conv; // conversation

    // output function of type <buffer, size>
    private readonly Action<byte[], int> _output;

    // rcv_buffer needs index insertions and backwards iteration.
    // C# LinkedList allocates for each entry, so let's keep List for now.
    internal readonly List<Segment> _rcv_buf = [with(16)]; // receive buffer

    internal readonly Queue<Segment> _rcv_queue = new(16); // receive queue

    // snd_buffer needs index removals.
    // C# LinkedList allocates for each entry, so let's keep List for now.
    internal readonly List<Segment> _snd_buf = [with(16)]; // send buffer
    internal readonly Queue<Segment> _snd_queue = new(16); // send queue

    // memory buffer
    // size depends on MTU.
    // MTU can be changed at runtime, which resizes the buffer.
    internal byte[] _buffer;
    internal uint _current; // current time (milliseconds). set by Update.
    internal uint _cwnd; // congestion window
    internal uint _dead_link; // maximum amount of 'xmit' retransmissions until a segment is considered lost
    internal int _fastlimit;

    internal int _fastresend;
    internal uint _incr;
    internal uint _interval;
    internal uint _mss; // maximum segment size := MTU - OVERHEAD
    internal uint _mtu;
    internal bool _nocwnd; // congestion control, negated. heavily restricts send/recv window sizes.
    internal uint _nodelay; // not a bool. original Kcp has '<2 else' check.
    internal uint _probe;
    internal uint _probe_wait;
    internal uint _rcv_nxt; // forever growing receive counter for sequence numbers
    internal uint _rcv_wnd; // receive window
    internal uint _rmt_wnd; // remote window
    internal int _rx_maxrto = RTO_MAX;
    internal int _rx_minrto;
    internal int _rx_rto;
    internal int _rx_rttval; // average deviation of rtt, used to measure the jitter of rtt
    internal int _rx_srtt; // smoothed round trip time (a weighted average of rtt)
    internal uint _snd_nxt; // forever growing send counter for sequence numbers
    internal uint _snd_una; // unacknowledged. e.g. snd_una is 9 it means 8 has been confirmed, 9 and 10 have been sent
    internal uint _snd_wnd; // send window
    internal uint _ssthresh; // slow start threshold

    // kcp members.
    internal int _state;
    internal uint _ts_flush; // last flush timestamp in milliseconds
    internal uint _ts_probe; // probe timestamp
    internal bool _updated;
    internal uint _xmit;

    // not part of the original C code. every resend, timed out or fast, for statistics.
    internal long _retransmits;

    // not part of the original C code. how many new segments the next flushes may start sending.
    internal int _send_budget = int.MaxValue;

    // ikcp_create
    // create a new kcp control object, 'conv' must equal in two endpoint
    // from the same connection.
    public Kcp(uint conv, Action<byte[], int> output)
    {
        this._conv = conv;
        this._output = output;
        _snd_wnd = WND_SND;
        _rcv_wnd = WND_RCV;
        _rmt_wnd = WND_RCV;
        _mtu = MTU_DEF;
        _mss = _mtu - OVERHEAD;
        _rx_rto = RTO_DEF;
        _rx_minrto = RTO_MIN;
        _interval = INTERVAL;
        _ts_flush = INTERVAL;
        _ssthresh = THRESH_INIT;
        _fastlimit = FASTACK_LIMIT;
        _dead_link = DEADLINK;
        _buffer = new byte[(_mtu + OVERHEAD) * 3];
    }

    // calculate how many packets are waiting to be sent
    public int WaitSnd => _snd_buf.Count + _snd_queue.Count;

    // ikcp_segment_new
    // we keep the original function and add our pooling to it.
    // this way we'll never miss it anywhere.
    private Segment SegmentNew()
    {
        _pool_peak = Math.Max(_pool_peak, ++_segments_out);
        return _segmentPool.Take();
    }

    // ikcp_segment_delete
    // we keep the original function and add our pooling to it.
    // this way we'll never miss it anywhere.
    private void SegmentDelete(Segment seg)
    {
        _segments_out--;
        _segmentPool.Return(seg);
    }

    private void TrimPool()
    {
        if (Utils.TimeDiff(_current, _ts_pool_trim) < POOL_TRIM_INTERVAL)
        {
            return;
        }

        _segmentPool.Trim(Math.Max(0, Math.Max(POOL_KEEP_MIN, _pool_peak) - _segments_out));
        _pool_peak = _segments_out;
        _ts_pool_trim = _current;
    }

    // ikcp_wnd_unused
    // returns the remaining space in receive window (rcv_wnd - rcv_queue)
    internal uint WndUnused()
    {
        if (_rcv_queue.Count < _rcv_wnd)
        {
            return _rcv_wnd - (uint)_rcv_queue.Count;
        }

        return 0;
    }

    // ikcp_recv
    // receive data from kcp state machine
    //   returns number of bytes read.
    //   returns negative on error.
    // note: pass negative length to peek.
    public int Receive(byte[] buffer, int len)
    {
        // kcp's ispeek feature is not supported.
        // this makes 'merge fragment' code significantly easier because
        // we can iterate while queue.Count > 0 and dequeue each time.
        // if we had to consider ispeek then count would always be > 0 and
        // we would have to remove only after the loop.
        //
        //bool ispeek = len < 0;
        if (len < 0)
        {
            throw new NotSupportedException("Receive ispeek for negative len is not supported!");
        }

        if (_rcv_queue.Count == 0)
        {
            return -1;
        }

        if (len < 0)
        {
            len = -len;
        }

        int peeksize = PeekSize();

        if (peeksize < 0)
        {
            return -2;
        }

        if (peeksize > len)
        {
            return -3;
        }

        bool recover = _rcv_queue.Count >= _rcv_wnd;

        // merge fragment.
        int offset = 0;
        len = 0;
        // original KCP iterates rcv_queue and deletes if !ispeek.
        // removing from a c# queue while iterating is not possible, but
        // we can change to 'while Count > 0' and remove every time.
        // (we can remove every time because we removed ispeek support!)
        while (_rcv_queue.Count > 0)
        {
            // unlike original kcp, we dequeue instead of just getting the
            // entry. this is fine because we remove it in ANY case.
            Segment seg = _rcv_queue.Dequeue();

            // copy segment data into our buffer
            Buffer.BlockCopy(seg._data.GetBuffer(), 0, buffer, offset, (int)seg._data.Position);
            offset += (int)seg._data.Position;

            len += (int)seg._data.Position;
            uint fragment = seg._frg;

            // note: ispeek is not supported in order to simplify this loop

            // unlike original kcp, we don't need to remove seg from queue
            // because we already dequeued it.
            // simply delete it
            SegmentDelete(seg);

            if (fragment == 0)
            {
                break;
            }
        }

        // move available data from rcv_buf -> rcv_queue
        int removed = 0;
        foreach (Segment seg in _rcv_buf)
        {
            if (seg._sn == _rcv_nxt && _rcv_queue.Count < _rcv_wnd)
            {
                // can't remove while iterating. remember how many to remove
                // and do it after the loop.
                // note: don't return segment. we only add it to rcv_queue
                ++removed;
                // add
                _rcv_queue.Enqueue(seg);
                // increase sequence number for next segment
                _rcv_nxt++;
            }
            else
            {
                break;
            }
        }

        _rcv_buf.RemoveRange(0, removed);

        // fast recover
        if (_rcv_queue.Count < _rcv_wnd && recover)
        {
            // ready to send back CMD_WINS in flush
            // tell remote my window size
            _probe |= ASK_TELL;
        }

        return len;
    }

    // ikcp_peeksize
    // check the size of next message in the recv queue.
    // returns -1 if there is no message, or if the message is still incomplete.
    public int PeekSize()
    {
        int length = 0;

        // empty queue?
        if (_rcv_queue.Count == 0)
        {
            return -1;
        }

        // peek the first segment
        Segment seq = _rcv_queue.Peek();

        // seg.frg is 0 if the message requires no fragmentation.
        // in that case, the segment's size is the final message size.
        if (seq._frg == 0)
        {
            return (int)seq._data.Position;
        }

        // check if all fragment parts were received yet.
        // seg.frg is the n-th fragment, but in reverse.
        // this way the first received segment tells us how many fragments there are for the message.
        // for example, if a message contains 3 segments:
        //   first segment:  .frg is 2 (index in reverse)
        //   second segment: .frg is 1 (index in reverse)
        //   third segment:  .frg is 0 (index in reverse)
        if (_rcv_queue.Count < seq._frg + 1)
        {
            return -1;
        }

        // recv_queue contains all the fragments necessary to reconstruct the message.
        // sum all fragment's sizes to get the full message size.
        foreach (Segment seg in _rcv_queue)
        {
            length += (int)seg._data.Position;
            if (seg._frg == 0)
            {
                break;
            }
        }

        return length;
    }

    // ikcp_send
    // splits message into MTU sized fragments, adds them to snd_queue.
    public int Send(byte[] buffer, int offset, int len)
    {
        // fragment count
        int count;

        if (len < 0)
        {
            return -1;
        }

        // streaming mode: removed. we never want to send 'hello' and
        // receive 'he' 'll' 'o'. we want to always receive 'hello'.

        // calculate amount of fragments necessary for 'len'
        if (len <= _mss)
        {
            count = 1;
        }
        else
        {
            count = (int)((len + _mss - 1) / _mss);
        }

        // IMPORTANT kcp encodes 'frg' as 1 byte.
        // so we can only support up to 255 fragments.
        // (which limits max message size to around 288 KB)
        // this is difficult to debug. let's make this 100% obvious.
        if (count > FRG_MAX)
        {
            throw new Exception(
                $"Send len={len} requires {count} fragments, but kcp can only handle up to {FRG_MAX} fragments.");
        }

        // original kcp uses WND_RCV const instead of rcv_wnd runtime:
        // https://github.com/skywind3000/kcp/pull/291/files
        // which always limits max message size to 144 KB:
        //if (count >= WND_RCV) return -2;
        // using configured rcv_wnd uncorks max message size to 'any':
        if (count >= _rcv_wnd)
        {
            return -2;
        }

        if (count == 0)
        {
            count = 1;
        }

        // fragment
        for (int i = 0; i < count; i++)
        {
            int size = len > (int)_mss ? (int)_mss : len;
            Segment seg = SegmentNew();

            if (len > 0)
            {
                seg._data.Write(buffer, offset, size);
            }
            // seg.len = size: WriteBytes sets segment.Position!

            // set fragment number.
            // if the message requires no fragmentation, then
            // seg.frg becomes 1-0-1 = 0
            seg._frg = (uint)(count - i - 1);
            _snd_queue.Enqueue(seg);
            offset += size;
            len -= size;
        }

        return 0;
    }

    // ikcp_update_ack
    private void UpdateAck(int rtt) // round trip time
    {
        // https://tools.ietf.org/html/rfc6298
        if (_rx_srtt == 0)
        {
            _rx_srtt = rtt;
            _rx_rttval = rtt / 2;
        }
        else
        {
            int delta = rtt - _rx_srtt;
            if (delta < 0)
            {
                delta = -delta;
            }

            _rx_rttval = (3 * _rx_rttval + delta) / 4;
            _rx_srtt = (7 * _rx_srtt + rtt) / 8;
            if (_rx_srtt < 1)
            {
                _rx_srtt = 1;
            }
        }

        int rto = _rx_srtt + Math.Max((int)_interval, 4 * _rx_rttval);
        _rx_rto = Utils.Clamp(rto, _rx_minrto, RTO_MAX);
    }

    // ikcp_shrink_buf
    internal void ShrinkBuf()
    {
        if (_snd_buf.Count > 0)
        {
            Segment seg = _snd_buf[0];
            _snd_una = seg._sn;
        }
        else
        {
            _snd_una = _snd_nxt;
        }
    }

    // ikcp_parse_ack
    // removes the segment with 'sn' from send buffer
    internal void ParseAck(uint sn)
    {
        if (Utils.TimeDiff(sn, _snd_una) < 0 || Utils.TimeDiff(sn, _snd_nxt) >= 0)
        {
            return;
        }

        // for-int so we can erase while iterating
        for (int i = 0; i < _snd_buf.Count; ++i)
        {
            // is this the segment?
            Segment seg = _snd_buf[i];
            if (sn == seg._sn)
            {
                // remove and return
                _snd_buf.RemoveAt(i);
                SegmentDelete(seg);
                break;
            }

            if (Utils.TimeDiff(sn, seg._sn) < 0)
            {
                break;
            }
        }
    }

    // ikcp_parse_una
    // removes all unacknowledged segments with sequence numbers < una from send buffer
    internal void ParseUna(uint una)
    {
        int removed = 0;
        foreach (Segment seg in _snd_buf)
        {
            // if (Utils.TimeDiff(una, seg.sn) > 0)
            if (Utils.TimeDiff(seg._sn, una) < 0)
            {
                // can't remove while iterating. remember how many to remove
                // and do it after the loop.
                ++removed;
                SegmentDelete(seg);
            }
            else
            {
                break;
            }
        }

        _snd_buf.RemoveRange(0, removed);
    }

    // ikcp_parse_fastack
    internal void ParseFastack(uint sn, uint ts) // serial number, timestamp
    {
        // sn needs to be between snd_una and snd_nxt
        // if !(snd_una <= sn && sn < snd_nxt) return;

        // if (Utils.TimeDiff(sn, snd_una) < 0)
        if (Utils.TimeDiff(sn, _snd_una) < 0)
        {
            return;
        }

        // if (Utils.TimeDiff(sn, snd_nxt) >= 0)
        if (Utils.TimeDiff(sn, _snd_nxt) >= 0)
        {
            return;
        }

        foreach (Segment seg in _snd_buf)
        {
            // if (Utils.TimeDiff(sn, seg.sn) < 0)
            if (Utils.TimeDiff(sn, seg._sn) < 0)
            {
                break;
            }

            if (sn != seg._sn)
            {
#if !FASTACK_CONSERVE
                seg._fastack++;
#else
                    if (Utils.TimeDiff(ts, seg.ts) >= 0)
                        seg.fastack++;
#endif
            }
        }
    }

    // ikcp_ack_push
    // appends an ack.
    private void AckPush(uint sn, uint ts) // serial number, timestamp
        =>
            _acklist.Add(new AckItem { _serialNumber = sn, _timestamp = ts });

    // ikcp_parse_data
    private void ParseData(Segment newseg)
    {
        uint sn = newseg._sn;

        if (Utils.TimeDiff(sn, _rcv_nxt + _rcv_wnd) >= 0 ||
            Utils.TimeDiff(sn, _rcv_nxt) < 0)
        {
            SegmentDelete(newseg);
            return;
        }

        InsertSegmentInReceiveBuffer(newseg);
        MoveReceiveBufferReadySegmentsToQueue();
    }

    // inserts the segment into rcv_buf, ordered by seg.sn.
    // drops the segment if one with the same seg.sn already exists.
    // goes through receive buffer in reverse order for performance.
    //
    // note: see KcpTests.InsertSegmentInReceiveBuffer test!
    // note: 'insert or delete' can be done in different ways, but let's
    //       keep consistency with original C kcp.
    internal void InsertSegmentInReceiveBuffer(Segment newseg)
    {
        bool repeat = false; // 'duplicate'

        // original C iterates backwards, so we need to do that as well.
        // note if rcv_buf.Count == 0, i becomes -1 and no looping happens.
        int i;
        for (i = _rcv_buf.Count - 1; i >= 0; i--)
        {
            Segment seg = _rcv_buf[i];
            if (seg._sn == newseg._sn)
            {
                // duplicate segment found. nothing will be added.
                repeat = true;
                break;
            }

            if (Utils.TimeDiff(newseg._sn, seg._sn) > 0)
            {
                // this entry's sn is < newseg.sn, so let's stop
                break;
            }
        }

        // no duplicate? then insert.
        if (!repeat)
        {
            _rcv_buf.Insert(i + 1, newseg);
        }
        // duplicate. just delete it.
        else
        {
            SegmentDelete(newseg);
        }
    }

    // move ready segments from rcv_buf -> rcv_queue.
    // moves only the ready segments which are in rcv_nxt sequence order.
    // some may still be missing an inserted later.
    private void MoveReceiveBufferReadySegmentsToQueue()
    {
        int removed = 0;
        foreach (Segment seg in _rcv_buf)
        {
            // move segments while they are in 'rcv_nxt' sequence order.
            // some may still be missing and inserted later, in this case it stops immediately
            // because segments always need to be received in the exact sequence order.
            if (seg._sn == _rcv_nxt && _rcv_queue.Count < _rcv_wnd)
            {
                // can't remove while iterating. remember how many to remove
                // and do it after the loop.
                ++removed;
                _rcv_queue.Enqueue(seg);
                // increase sequence number for next segment
                _rcv_nxt++;
            }
            else
            {
                break;
            }
        }

        _rcv_buf.RemoveRange(0, removed);
    }

    // ikcp_input
    // used when you receive a low level packet (e.g. UDP packet)
    // => original kcp uses offset=0, we made it a parameter so that high
    //    level can skip the channel byte more easily
    public int Input(byte[] data, int offset, int size)
    {
        uint prev_una = _snd_una;
        uint maxack = 0;
        uint latest_ts = 0;
        int flag = 0;

        if (data == null || size < OVERHEAD)
        {
            return -1;
        }

        while (true)
        {
            // enough data left to decode segment (aka OVERHEAD bytes)?
            if (size < OVERHEAD)
            {
                break;
            }

            // decode segment
            offset += Utils.Decode32U(data, offset, out uint conv_);
            if (conv_ != _conv)
            {
                return -1;
            }

            offset += Utils.Decode8u(data, offset, out byte cmd);
            // IMPORTANT kcp encodes 'frg' as 1 byte.
            // so we can only support up to 255 fragments.
            // (which limits max message size to around 288 KB)
            offset += Utils.Decode8u(data, offset, out byte frg);
            offset += Utils.Decode16U(data, offset, out ushort wnd);
            offset += Utils.Decode32U(data, offset, out uint ts);
            offset += Utils.Decode32U(data, offset, out uint sn);
            offset += Utils.Decode32U(data, offset, out uint una);
            offset += Utils.Decode32U(data, offset, out uint len);

            // reduce remaining size by what was read
            size -= OVERHEAD;

            // enough remaining to read 'len' bytes of the actual payload?
            // note: original kcp casts uint len to int for <0 check.
            if (size < len || (int)len < 0)
            {
                return -2;
            }

            // validate command type
            if (cmd != CMD_PUSH && cmd != CMD_ACK &&
                cmd != CMD_WASK && cmd != CMD_WINS)
            {
                return -3;
            }

            _rmt_wnd = wnd;
            ParseUna(una);
            ShrinkBuf();

            if (cmd == CMD_ACK)
            {
                if (Utils.TimeDiff(_current, ts) >= 0)
                {
                    UpdateAck(Utils.TimeDiff(_current, ts));
                }

                ParseAck(sn);
                ShrinkBuf();
                if (flag == 0)
                {
                    flag = 1;
                    maxack = sn;
                    latest_ts = ts;
                }
                else
                {
                    if (Utils.TimeDiff(sn, maxack) > 0)
                    {
#if !FASTACK_CONSERVE
                        maxack = sn;
                        latest_ts = ts;
#else
                            if (Utils.TimeDiff(ts, latest_ts) > 0)
                            {
                                maxack = sn;
                                latest_ts = ts;
                            }
#endif
                    }
                }
            }
            else if (cmd == CMD_PUSH)
            {
                if (Utils.TimeDiff(sn, _rcv_nxt + _rcv_wnd) < 0)
                {
                    AckPush(sn, ts);
                    if (Utils.TimeDiff(sn, _rcv_nxt) >= 0)
                    {
                        Segment seg = SegmentNew();
                        seg._conv = conv_;
                        seg._cmd = cmd;
                        seg._frg = frg;
                        seg._wnd = wnd;
                        seg._ts = ts;
                        seg._sn = sn;
                        seg._una = una;
                        if (len > 0)
                        {
                            seg._data.Write(data, offset, (int)len);
                        }

                        ParseData(seg);
                    }
                }
            }
            else if (cmd == CMD_WASK)
            {
                // ready to send back CMD_WINS in flush
                // tell remote my window size
                _probe |= ASK_TELL;
            }
            else if (cmd == CMD_WINS)
            {
                // do nothing
            }
            else
            {
                return -3;
            }

            offset += (int)len;
            size -= (int)len;
        }

        if (flag != 0)
        {
            ParseFastack(maxack, latest_ts);
        }

        // cwnd update when packet arrived
        if (Utils.TimeDiff(_snd_una, prev_una) > 0)
        {
            if (_cwnd < _rmt_wnd)
            {
                if (_cwnd < _ssthresh)
                {
                    _cwnd++;
                    _incr += _mss;
                }
                else
                {
                    if (_incr < _mss)
                    {
                        _incr = _mss;
                    }

                    _incr += _mss * _mss / _incr + _mss / 16;
                    if ((_cwnd + 1) * _mss <= _incr)
                    {
                        _cwnd = (_incr + _mss - 1) / (_mss > 0 ? _mss : 1);
                    }
                }

                if (_cwnd > _rmt_wnd)
                {
                    _cwnd = _rmt_wnd;
                    _incr = _rmt_wnd * _mss;
                }
            }
        }

        return 0;
    }

    // flush helper function
    private void MakeSpace(ref int size, int space)
    {
        if (size + space > _mtu)
        {
            _output(_buffer, size);
            size = 0;
        }
    }

    // flush helper function
    private void FlushBuffer(int size)
    {
        // flush buffer up to 'offset' (<= MTU)
        if (size > 0)
        {
            _output(_buffer, size);
        }
    }

    // ikcp_flush
    // flush remain ack segments.
    // flush may output multiple <= MTU messages from MakeSpace / FlushBuffer.
    // the amount of messages depends on the sliding window.
    // configured by send/receive window sizes + congestion control.
    // with congestion control, the window will be extremely small(!).
    public void Flush()
    {
        int size = 0; // amount of bytes to flush. 'buffer ptr' in C.
        bool lost = false; // lost segments

        // update needs to be called before flushing
        if (!_updated)
        {
            return;
        }

        // kcp only stack allocates a segment here for performance, leaving
        // its data buffer null because this segment's data buffer is never
        // used. that's fine in C, but in C# our segment is a class so we
        // need to allocate and most importantly, not forget to deallocate
        // it before returning.
        Segment seg = SegmentNew();
        seg._conv = _conv;
        seg._cmd = CMD_ACK;
        seg._wnd = WndUnused();
        seg._una = _rcv_nxt;

        // flush acknowledges
        foreach (AckItem ack in _acklist)
        {
            MakeSpace(ref size, OVERHEAD);
            // ikcp_ack_get assigns ack[i] to seg.sn, seg.ts
            seg._sn = ack._serialNumber;
            seg._ts = ack._timestamp;
            size += seg.Encode(_buffer, size);
        }

        _acklist.Clear();

        // probe window size (if remote window size equals zero)
        if (_rmt_wnd == 0)
        {
            if (_probe_wait == 0)
            {
                _probe_wait = PROBE_INIT;
                _ts_probe = _current + _probe_wait;
            }
            else
            {
                if (Utils.TimeDiff(_current, _ts_probe) >= 0)
                {
                    if (_probe_wait < PROBE_INIT)
                    {
                        _probe_wait = PROBE_INIT;
                    }

                    _probe_wait += _probe_wait / 2;
                    if (_probe_wait > PROBE_LIMIT)
                    {
                        _probe_wait = PROBE_LIMIT;
                    }

                    _ts_probe = _current + _probe_wait;
                    _probe |= ASK_SEND;
                }
            }
        }
        else
        {
            _ts_probe = 0;
            _probe_wait = 0;
        }

        // flush window probing commands
        if ((_probe & ASK_SEND) != 0)
        {
            seg._cmd = CMD_WASK;
            MakeSpace(ref size, OVERHEAD);
            size += seg.Encode(_buffer, size);
        }

        // flush window probing commands
        if ((_probe & ASK_TELL) != 0)
        {
            seg._cmd = CMD_WINS;
            MakeSpace(ref size, OVERHEAD);
            size += seg.Encode(_buffer, size);
        }

        _probe = 0;

        // calculate the window size which is currently safe to send.
        // it's send window, or remote window, whatever is smaller.
        // for our max
        uint cwnd_ = Math.Min(_snd_wnd, _rmt_wnd);

        // double negative: if congestion window is enabled:
        // limit window size to cwnd.
        //
        // note this may heavily limit window sizes.
        // for our max message size test with super large windows of 32k,
        // 'congestion window' limits it down from 32.000 to 2.
        if (!_nocwnd)
        {
            cwnd_ = Math.Min(_cwnd, cwnd_);
        }

        // move cwnd_ 'window size' messages from snd_queue to snd_buf
        //   'snd_nxt' is what we want to send.
        //   'snd_una' is what hasn't been acked yet.
        //   copy up to 'cwnd_' difference between them (sliding window)
        while (Utils.TimeDiff(_snd_nxt, _snd_una + cwnd_) < 0)
        {
            if (_snd_queue.Count == 0 || _send_budget <= 0)
            {
                break;
            }

            if (_send_budget != int.MaxValue)
            {
                _send_budget--;
            }

            Segment newseg = _snd_queue.Dequeue();

            newseg._conv = _conv;
            newseg._cmd = CMD_PUSH;
            newseg._wnd = seg._wnd;
            newseg._ts = _current;
            newseg._sn = _snd_nxt;
            _snd_nxt += 1; // increase sequence number for next segment
            newseg._una = _rcv_nxt;
            newseg._resendts = _current;
            newseg._rto = _rx_rto;
            newseg._fastack = 0;
            newseg._xmit = 0;
            _snd_buf.Add(newseg);
        }

        // calculate resent
        uint resent = _fastresend > 0 ? (uint)_fastresend : 0xffffffff;
        uint rtomin = _nodelay == 0 ? (uint)_rx_rto >> 3 : 0;

        // flush data segments
        int change = 0;
        foreach (Segment segment in _snd_buf)
        {
            bool needsend = false;

            // initial transmit
            if (segment._xmit == 0)
            {
                needsend = true;
                segment._xmit++;
                segment._rto = _rx_rto;
                segment._resendts = _current + (uint)segment._rto + rtomin;
            }
            // RTO
            else if (Utils.TimeDiff(_current, segment._resendts) >= 0)
            {
                needsend = true;
                segment._xmit++;
                _xmit++;
                if (_nodelay == 0)
                {
                    segment._rto += Math.Max(segment._rto, _rx_rto);
                }
                else
                {
                    int step = _nodelay < 2 ? segment._rto : _rx_rto;
                    segment._rto += step / 2;
                }

                segment._rto = Math.Min(segment._rto, Math.Max(_rx_maxrto, _rx_rto));

                segment._resendts = _current + (uint)segment._rto;
                lost = true;
                _retransmits++;
            }
            // fast retransmit
            else if (segment._fastack >= resent)
            {
                if (segment._xmit <= _fastlimit || _fastlimit <= 0)
                {
                    needsend = true;
                    segment._xmit++;
                    segment._fastack = 0;
                    segment._resendts = _current + (uint)segment._rto;
                    change++;
                    _retransmits++;
                }
            }

            if (needsend)
            {
                segment._ts = _current;
                segment._wnd = seg._wnd;
                segment._una = _rcv_nxt;

                int need = OVERHEAD + (int)segment._data.Position;
                MakeSpace(ref size, need);

                size += segment.Encode(_buffer, size);

                if (segment._data.Position > 0)
                {
                    Buffer.BlockCopy(segment._data.GetBuffer(), 0, _buffer, size, (int)segment._data.Position);
                    size += (int)segment._data.Position;
                }

                // dead link happens if a message was resent N times, but an
                // ack was still not received.
                if (segment._xmit >= _dead_link)
                {
                    _state = -1;
                }
            }
        }

        // kcp stackallocs 'seg'. our C# segment is a class though, so we
        // need to properly delete and return it to the pool now that we are
        // done with it.
        SegmentDelete(seg);

        // flush remaining segments
        FlushBuffer(size);

        // update ssthresh
        // rate halving, https://tools.ietf.org/html/rfc6937
        if (change > 0)
        {
            uint inflight = _snd_nxt - _snd_una;
            _ssthresh = inflight / 2;
            if (_ssthresh < THRESH_MIN)
            {
                _ssthresh = THRESH_MIN;
            }

            _cwnd = _ssthresh + resent;
            _incr = _cwnd * _mss;
        }

        // congestion control, https://tools.ietf.org/html/rfc5681
        if (lost)
        {
            // original C uses 'cwnd', not kcp->cwnd!
            _ssthresh = cwnd_ / 2;
            if (_ssthresh < THRESH_MIN)
            {
                _ssthresh = THRESH_MIN;
            }

            _cwnd = 1;
            _incr = _mss;
        }

        if (_cwnd < 1)
        {
            _cwnd = 1;
            _incr = _mss;
        }
    }

    // ikcp_update
    // update state (call it repeatedly, every 10ms-100ms), or you can ask
    // Check() when to call it again (without Input/Send calling).
    //
    // 'current' - current timestamp in millisec. pass it to Kcp so that
    // Kcp doesn't have to do any stopwatch/deltaTime/etc. code
    //
    // time as uint, likely to minimize bandwidth.
    // uint.max = 4294967295 ms = 1193 hours = 49 days
    public void Update(uint currentTimeMilliSeconds)
    {
        _current = currentTimeMilliSeconds;

        // not updated yet? then set updated and last flush time.
        if (!_updated)
        {
            _updated = true;
            _ts_flush = _current;
            _ts_pool_trim = _current;
        }

        TrimPool();

        // slap is time since last flush in milliseconds
        int slap = Utils.TimeDiff(_current, _ts_flush);

        // hard limit: if 10s elapsed, always flush no matter what
        if (slap >= 10000 || slap < -10000)
        {
            _ts_flush = _current;
            slap = 0;
        }

        // last flush is increased by 'interval' each time.
        // so slap >= is a strange way to check if interval has elapsed yet.
        if (slap >= 0)
        {
            // increase last flush time by one interval
            _ts_flush += _interval;

            // if last flush is still behind, increase it to current + interval
            // if (Utils.TimeDiff(current, ts_flush) >= 0) // original kcp.c
            if (_current >= _ts_flush) // less confusing
            {
                _ts_flush = _current + _interval;
            }

            Flush();
        }
    }

    // ikcp_check
    // Determine when should you invoke update
    // Returns when you should invoke update in millisec, if there is no
    // input/send calling. you can call update in that time, instead of
    // call update repeatly.
    //
    // Important to reduce unnecessary update invoking. use it to schedule
    // update (e.g. implementing an epoll-like mechanism, or optimize update
    // when handling massive kcp connections).
    public uint Check(uint current_)
    {
        uint ts_flush_ = _ts_flush;
        // int tm_flush = 0x7fffffff; original kcp: useless assignment
        int tm_packet = 0x7fffffff;

        if (!_updated)
        {
            return current_;
        }

        if (Utils.TimeDiff(current_, ts_flush_) >= 10000 ||
            Utils.TimeDiff(current_, ts_flush_) < -10000)
        {
            ts_flush_ = current_;
        }

        if (Utils.TimeDiff(current_, ts_flush_) >= 0)
        {
            return current_;
        }

        int tm_flush = Utils.TimeDiff(ts_flush_, current_);

        foreach (Segment seg in _snd_buf)
        {
            int diff = Utils.TimeDiff(seg._resendts, current_);
            if (diff <= 0)
            {
                return current_;
            }

            if (diff < tm_packet)
            {
                tm_packet = diff;
            }
        }

        uint minimal = (uint)(tm_packet < tm_flush ? tm_packet : tm_flush);
        if (minimal >= _interval)
        {
            minimal = _interval;
        }

        return current_ + minimal;
    }

    // ikcp_setmtu
    // Change MTU (Maximum Transmission Unit) size.
    public void SetMtu(uint mtu)
    {
        if (mtu < 50 || mtu < OVERHEAD)
        {
            throw new ArgumentException("MTU must be higher than 50 and higher than OVERHEAD");
        }

        _buffer = new byte[(mtu + OVERHEAD) * 3];
        this._mtu = mtu;
        _mss = mtu - OVERHEAD;
    }

    // ikcp_interval
    public void SetInterval(uint interval)
    {
        // clamp interval between 10 and 5000
        if (interval > 5000)
        {
            interval = 5000;
        }
        else if (interval < 10)
        {
            interval = 10;
        }

        this._interval = interval;
    }

    // not part of the original C code. caps how far the retransmit timeout backs off,
    // so a link that comes back after an outage is retried within this many milliseconds.
    public void SetMaxRetransmitTimeout(int milliseconds) => _rx_maxrto = Math.Clamp(milliseconds, RTO_NDL, RTO_MAX);

    // ikcp_nodelay
    // configuration: https://github.com/skywind3000/kcp/blob/master/README.en.md#protocol-configuration
    //   nodelay : Whether nodelay mode is enabled, 0 is not enabled; 1 enabled.
    //   interval ：Protocol internal work interval, in milliseconds, such as 10 ms or 20 ms.
    //   resend ：Fast retransmission mode, 0 represents off by default, 2 can be set (2 ACK spans will result in direct retransmission)
    //   nc ：Whether to turn off flow control, 0 represents “Do not turn off” by default, 1 represents “Turn off”.
    // Normal Mode: ikcp_nodelay(kcp, 0, 40, 0, 0);
    // Turbo Mode： ikcp_nodelay(kcp, 1, 10, 2, 1);
    public void SetNoDelay(uint nodelay, uint interval = INTERVAL, int resend = 0, bool nocwnd = false)
    {
        this._nodelay = nodelay;
        if (nodelay != 0)
        {
            _rx_minrto = RTO_NDL;
        }
        else
        {
            _rx_minrto = RTO_MIN;
        }

        if (interval >= 0)
        {
            // clamp interval between 10 and 5000
            if (interval > 5000)
            {
                interval = 5000;
            }
            else if (interval < 10)
            {
                interval = 10;
            }

            this._interval = interval;
        }

        if (resend >= 0)
        {
            _fastresend = resend;
        }

        this._nocwnd = nocwnd;
    }

    // ikcp_wndsize
    public void SetWindowSize(uint sendWindow, uint receiveWindow)
    {
        if (sendWindow > 0)
        {
            _snd_wnd = sendWindow;
        }

        if (receiveWindow > 0)
        {
            // must >= max fragment size
            _rcv_wnd = Math.Max(receiveWindow, WND_RCV);
        }
    }
}
