using Prowl.Recast.Core.Collections;
using Prowl.Recast.Core.Numerics;

namespace Prowl.Recast.Detour.Crowd;

public struct DtSegment
{
    /** Segment start/end */
    public RcFixedArray2<RcVec3f> s;

    /** Distance for pruning. */
    public float d;
}
