using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion;

/// <summary>
/// Smooths over a pose discontinuity: the gap between the old and new pose, and the gap in their velocities, decay
/// to zero over the blend time. Feed it every frame through <see cref="Apply"/>, and call <see cref="Begin"/> on the
/// frame the pose jumps.
/// </summary>
/// <remarks>
/// The new pose's velocity is only known once it has been seen twice, so on the frame of a jump the output carries
/// on with the old motion, and the gap starts decaying from the frame after. Each axis of a bone's position, scale
/// and rotation (as a rotation vector) decays on its own, so motion in any direction carries through the jump.
/// </remarks>
public sealed class Inertializer
{
    /// <summary>One decaying offset: the quintic that takes it from its starting value and rate to zero.</summary>
    private struct Channel
    {
        private float _x0, _v0, _a0, _a, _b, _c, _t1, _t;

        public readonly bool Active => _t1 > 0f && _t < _t1;

        public void Clear() => _t1 = 0f;

        /// <summary>Sets up the decay from an offset and its rate of change.</summary>
        public void Begin(float x0, float v0, float duration)
        {
            _t = 0f;
            if (!float.IsFinite(x0)) x0 = 0f;
            if (!float.IsFinite(v0)) v0 = 0f;
            if (!(duration > 0f) || (MathF.Abs(x0) < 1e-7f && MathF.Abs(v0) < 1e-6f))
            {
                _t1 = 0f;
                return;
            }

            float t1 = duration;
            float t1_2 = t1 * t1;
            float a0 = (-8f * v0 * t1 - 20f * x0) / t1_2;
            _a = -(a0 * t1_2 + 6f * v0 * t1 + 12f * x0) / (2f * t1_2 * t1_2 * t1);
            _b = (3f * a0 * t1_2 + 16f * v0 * t1 + 30f * x0) / (2f * t1_2 * t1_2);
            _c = -(3f * a0 * t1_2 + 12f * v0 * t1 + 20f * x0) / (2f * t1_2 * t1);
            _a0 = a0;
            _x0 = x0;
            _v0 = v0;
            _t1 = t1;
        }

        /// <summary>Advances by a time step and returns the remaining offset.</summary>
        public float Advance(float deltaTime)
        {
            if (_t1 <= 0f)
                return 0f;

            _t += deltaTime;
            if (_t >= _t1)
            {
                _t1 = 0f;
                return 0f;
            }

            float t = _t;
            float t2 = t * t;
            float t3 = t2 * t;
            return _a * t3 * t2 + _b * t2 * t2 + _c * t3 + 0.5f * _a0 * t2 + _v0 * t + _x0;
        }
    }

    /// <summary>Three channels, one per axis of a vector offset.</summary>
    private struct VectorChannel
    {
        private Channel _x, _y, _z;

        public readonly bool Active => _x.Active || _y.Active || _z.Active;

        public void Clear()
        {
            _x.Clear();
            _y.Clear();
            _z.Clear();
        }

        public void Begin(Float3 x0, Float3 v0, float duration)
        {
            _x.Begin(x0.X, v0.X, duration);
            _y.Begin(x0.Y, v0.Y, duration);
            _z.Begin(x0.Z, v0.Z, duration);
        }

        public Float3 Advance(float deltaTime) => new(_x.Advance(deltaTime), _y.Advance(deltaTime), _z.Advance(deltaTime));
    }

    private struct BoneState
    {
        public VectorChannel Position;
        public VectorChannel Rotation;
        public VectorChannel Scale;

        // The output's velocity going into the jump, held while the new pose's velocity is measured.
        public Float3 SourceVelocity;
        public Float3 SourceAngularVelocity;
        public Float3 SourceScaleVelocity;
    }

    // Where a jump is between Begin and its gap starting to decay.
    private enum Stage : byte
    {
        None,

        // Begin was called; the next frame is the jump.
        Requested,

        // The jump frame was shown; the next frame measures the new velocity and starts the decay.
        Measuring,
    }

    private readonly BoneState[] _bones;
    private readonly Channel[] _floats;
    private readonly float[] _sourceFloatVelocities;

    // The poses shown, after any offset.
    private readonly Transform3D[] _previous;
    private readonly Transform3D[] _beforePrevious;
    private readonly float[] _previousFloats;
    private readonly float[] _beforePreviousFloats;

    // The poses asked for, before any offset. A jump is judged on these: judged on the output, the
    // offset still decaying from the last jump looks like a new one every frame.
    private readonly Transform3D[] _previousTarget;
    private readonly Transform3D[] _beforePreviousTarget;
    private readonly float[] _previousTargetFloats;

    private float _lastDeltaTime;
    private int _history;
    private Stage _stage;
    private float _blendSeconds;

    // Root motion: the offsets are in distance and turn, starting from the gap in speed and turn rate, and decay as
    // the pose offsets do. The distance the old speed covers is taken back, so the root ends up where the new motion
    // puts it and a planted foot, whose pose offset carries the opposite speed gap, stays still.
    private VectorChannel _rootPosition;
    private VectorChannel _rootRotation;
    private Float3 _rootPositionOffset;
    private Float3 _rootRotationOffset;
    private Float3 _rootVelocity;
    private Float3 _rootAngularVelocity;
    private bool _rootHasHistory;
    private Stage _rootStage;

    /// <summary>Creates an inertializer for poses of a skeleton.</summary>
    /// <param name="skeleton">The skeleton of the poses it will be given.</param>
    public Inertializer(Skeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        _bones = new BoneState[skeleton.BoneCount];
        _floats = new Channel[skeleton.FloatChannelCount];
        _sourceFloatVelocities = new float[skeleton.FloatChannelCount];
        _previous = new Transform3D[skeleton.BoneCount];
        _beforePrevious = new Transform3D[skeleton.BoneCount];
        _previousTarget = new Transform3D[skeleton.BoneCount];
        _beforePreviousTarget = new Transform3D[skeleton.BoneCount];
        _previousFloats = new float[skeleton.FloatChannelCount];
        _beforePreviousFloats = new float[skeleton.FloatChannelCount];
        _previousTargetFloats = new float[skeleton.FloatChannelCount];
    }

    /// <summary>True from <see cref="Begin"/> until the gap it started has decayed.</summary>
    public bool IsBlending
    {
        get
        {
            if (_stage != Stage.None || _rootStage != Stage.None || _rootPosition.Active || _rootRotation.Active)
                return true;
            foreach (BoneState bone in _bones)
                if (bone.Rotation.Active || bone.Position.Active || bone.Scale.Active)
                    return true;
            foreach (Channel channel in _floats)
                if (channel.Active)
                    return true;
            return false;
        }
    }

    /// <summary>Drops the history and any running blend.</summary>
    public void Reset()
    {
        for (int b = 0; b < _bones.Length; b++)
            _bones[b] = default;
        for (int c = 0; c < _floats.Length; c++)
            _floats[c].Clear();
        _history = 0;
        _lastDeltaTime = 0f;
        _stage = Stage.None;
        _rootPosition.Clear();
        _rootRotation.Clear();
        _rootPositionOffset = Float3.Zero;
        _rootRotationOffset = Float3.Zero;
        _rootHasHistory = false;
        _rootStage = Stage.None;
    }

    /// <summary>
    /// True if a bone steps further than the threshold and several times further than the frame before,
    /// which reads as a discontinuity rather than motion.
    /// </summary>
    /// <param name="target">The pose about to be passed to <see cref="Apply"/>.</param>
    /// <param name="radians">The smallest turn in one step that counts as a jump.</param>
    /// <param name="distance">The smallest move in one step that counts as a jump, or 0 to ignore moves.</param>
    /// <returns><c>true</c> if <paramref name="target"/> jumps from the poses before it.</returns>
    public bool DetectJump(Pose target, float radians, float distance)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_history < 2)
            return false;

        for (int b = 0; b < _bones.Length; b++)
        {
            Transform3D transform = target.GetTransform(b);

            float step = AngleBetween(_previousTarget[b].Rotation, transform.Rotation);
            float lastStep = AngleBetween(_beforePreviousTarget[b].Rotation, _previousTarget[b].Rotation);
            if (step > radians && step > lastStep * JumpRatio + 1e-4f)
                return true;

            if (distance > 0f)
            {
                step = Float3.Length(_previousTarget[b].Position - transform.Position);
                lastStep = Float3.Length(_beforePreviousTarget[b].Position - _previousTarget[b].Position);
                if (step > distance && step > lastStep * JumpRatio + 1e-5f)
                    return true;
            }
        }
        return false;
    }

    /// <summary>How many times bigger than the previous step a step has to be to count as a jump.</summary>
    private const float JumpRatio = 3f;

    private static float AngleBetween(Quaternion a, Quaternion b)
        => 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0f, 1f));

    /// <summary>
    /// Starts a blend: the next pose passed to <see cref="Apply"/> is a jump, and the gap between the motion shown so
    /// far and the new motion decays to zero over <paramref name="blendSeconds"/>. A blend still running is carried
    /// into the new one. With no history yet, the next pose is shown as it is.
    /// </summary>
    /// <param name="blendSeconds">How long the gap takes to close, in seconds.</param>
    public void Begin(float blendSeconds)
    {
        if (!(blendSeconds > 0f))
            return;

        _blendSeconds = blendSeconds;
        if (_history > 0)
            _stage = Stage.Requested;
        if (_rootHasHistory)
            _rootStage = Stage.Requested;
    }

    /// <summary>
    /// Writes <paramref name="target"/> into <paramref name="result"/> with any running offset added,
    /// and records the frame as history. The two poses may be the same object.
    /// </summary>
    /// <param name="target">This frame's pose, before inertialization.</param>
    /// <param name="result">Receives the inertialized pose.</param>
    /// <param name="deltaTime">The time since the last call, in seconds.</param>
    public void Apply(Pose target, Pose result, float deltaTime)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(result);
        if (target.BoneCount != _bones.Length || result.BoneCount != _bones.Length)
            throw new ArgumentException("Inertialization poses must match the skeleton bone count.");

        float step = float.IsFinite(deltaTime) && deltaTime > 0f ? deltaTime : 0f;

        // The frame after a jump measures the new pose's velocity, so it needs time to have passed.
        Stage stage = _stage == Stage.Measuring && step <= 0f ? Stage.Requested : _stage;
        if (stage == Stage.Requested && _stage == Stage.Requested)
            CaptureSourceVelocities();

        for (int b = 0; b < _bones.Length; b++)
        {
            ref BoneState state = ref _bones[b];
            Transform3D transform = target.GetTransform(b);
            Transform3D previousTarget = _previousTarget[b];
            _beforePreviousTarget[b] = previousTarget;
            _previousTarget[b] = transform;

            if (stage == Stage.Requested)
            {
                // The jump frame: carry the old motion on.
                Transform3D last = _previous[b];
                transform = new Transform3D(
                    last.Position + state.SourceVelocity * step,
                    Quaternion.Normalize(Quaternion.FromRotationVector(state.SourceAngularVelocity * step) * last.Rotation),
                    last.Scale + state.SourceScaleVelocity * step);
            }
            else
            {
                if (stage == Stage.Measuring)
                {
                    // The gap as of the jump frame, between what was shown and the new pose, and between their
                    // velocities. Advancing by this step then brings it to now.
                    Transform3D shown = _previous[b];
                    Float3 velocity = (transform.Position - previousTarget.Position) / step;
                    Float3 angularVelocity = Quaternion.ToRotationVector(transform.Rotation * Quaternion.Inverse(previousTarget.Rotation)) / step;
                    Float3 scaleVelocity = (transform.Scale - previousTarget.Scale) / step;

                    state.Position.Begin(shown.Position - previousTarget.Position, state.SourceVelocity - velocity, _blendSeconds);
                    state.Rotation.Begin(
                        Quaternion.ToRotationVector(shown.Rotation * Quaternion.Inverse(previousTarget.Rotation)),
                        state.SourceAngularVelocity - angularVelocity, _blendSeconds);
                    state.Scale.Begin(shown.Scale - previousTarget.Scale, state.SourceScaleVelocity - scaleVelocity, _blendSeconds);
                }

                Float3 rotation = state.Rotation.Advance(step);
                Float3 position = state.Position.Advance(step);
                Float3 scale = state.Scale.Advance(step);
                if (rotation != Float3.Zero || position != Float3.Zero || scale != Float3.Zero)
                    transform = new Transform3D(
                        transform.Position + position,
                        Quaternion.Normalize(Quaternion.FromRotationVector(rotation) * transform.Rotation),
                        transform.Scale + scale);
            }

            _beforePrevious[b] = _previous[b];
            _previous[b] = transform;
            result.WriteLocal(b, transform);
        }

        for (int c = 0; c < _floats.Length && c < target.FloatChannelCount; c++)
        {
            float value = target.GetFloat(c);
            float previousTarget = _previousTargetFloats[c];
            _previousTargetFloats[c] = value;

            if (stage == Stage.Requested)
            {
                value = _previousFloats[c] + _sourceFloatVelocities[c] * step;
            }
            else
            {
                if (stage == Stage.Measuring)
                    _floats[c].Begin(_previousFloats[c] - previousTarget,
                        _sourceFloatVelocities[c] - (value - previousTarget) / step, _blendSeconds);
                value += _floats[c].Advance(step);
            }

            _beforePreviousFloats[c] = _previousFloats[c];
            _previousFloats[c] = value;
            result.WriteFloat(c, value);
        }

        result.FinishWrite(target.State == PoseState.Unset ? PoseState.Pose : target.State);
        _stage = stage switch
        {
            Stage.Requested => Stage.Measuring,
            _ => Stage.None,
        };
        _lastDeltaTime = step;
        _history = _history < 2 ? _history + 1 : 2;
    }

    /// <summary>
    /// Returns a frame's root motion with any running offset added. Call it once a frame, alongside
    /// <see cref="Apply"/>; <see cref="Begin"/> starts its blend too. The speed and turn rate carry on from the old
    /// ones, and the extra distance and turn this causes decay back to nothing over the blend time, as the pose
    /// offsets do. So the root ends up where the new motion alone puts it, and a foot planted in both the old and the
    /// new motion doesn't slide.
    /// </summary>
    /// <param name="delta">This frame's root motion, before inertialization.</param>
    /// <param name="deltaTime">The time since the last call, in seconds.</param>
    /// <returns>The inertialized root motion.</returns>
    public Transform3D ApplyRootMotion(in Transform3D delta, float deltaTime)
    {
        if (!(deltaTime > 0f) || !float.IsFinite(deltaTime))
            return delta;

        Float3 move = delta.Position;
        Float3 turn = Quaternion.ToRotationVector(delta.Rotation);
        if (_rootStage == Stage.None && !_rootPosition.Active && !_rootRotation.Active)
        {
            // Nothing to blend: pass the delta through as it is, and only record its speed and turn rate.
            _rootVelocity = move / deltaTime;
            _rootAngularVelocity = turn / deltaTime;
            _rootPositionOffset = Float3.Zero;
            _rootRotationOffset = Float3.Zero;
            _rootHasHistory = true;
            return delta;
        }

        if (_rootStage == Stage.Requested)
        {
            // The jump frame: carry the old speed and turn rate on. How far that takes the root from where the new
            // motion would have it is added to the offset.
            Float3 carriedMove = _rootVelocity * deltaTime;
            Float3 carriedTurn = _rootAngularVelocity * deltaTime;
            _rootPositionOffset += carriedMove - move;
            _rootRotationOffset += carriedTurn - turn;
            move = carriedMove;
            turn = carriedTurn;
            _rootStage = Stage.Measuring;
        }
        else
        {
            if (_rootStage == Stage.Measuring)
            {
                // The offset as of the jump frame is whatever is left of the last blend, and it changes at the gap
                // between the old speed and the new. Advancing by this step then brings it to now.
                _rootPosition.Begin(_rootPositionOffset, _rootVelocity - move / deltaTime, _blendSeconds);
                _rootRotation.Begin(_rootRotationOffset, _rootAngularVelocity - turn / deltaTime, _blendSeconds);
                _rootStage = Stage.None;
            }

            // Move by how much the offset changed this step.
            Float3 positionOffset = _rootPosition.Advance(deltaTime);
            Float3 rotationOffset = _rootRotation.Advance(deltaTime);
            move += positionOffset - _rootPositionOffset;
            turn += rotationOffset - _rootRotationOffset;
            _rootPositionOffset = positionOffset;
            _rootRotationOffset = rotationOffset;
        }

        _rootVelocity = move / deltaTime;
        _rootAngularVelocity = turn / deltaTime;
        _rootHasHistory = true;
        return new Transform3D(move, Quaternion.FromRotationVector(turn), delta.Scale);
    }

    /// <summary>Records the output's velocities going into a jump, from the last two poses shown.</summary>
    private void CaptureSourceVelocities()
    {
        bool haveVelocity = _history > 1 && _lastDeltaTime > 1e-6f;
        float inverse = haveVelocity ? 1f / _lastDeltaTime : 0f;
        for (int b = 0; b < _bones.Length; b++)
        {
            ref BoneState state = ref _bones[b];
            if (!haveVelocity)
            {
                state.SourceVelocity = state.SourceAngularVelocity = state.SourceScaleVelocity = Float3.Zero;
                continue;
            }

            state.SourceVelocity = (_previous[b].Position - _beforePrevious[b].Position) * inverse;
            state.SourceAngularVelocity = Quaternion.ToRotationVector(_previous[b].Rotation * Quaternion.Inverse(_beforePrevious[b].Rotation)) * inverse;
            state.SourceScaleVelocity = (_previous[b].Scale - _beforePrevious[b].Scale) * inverse;
        }

        for (int c = 0; c < _floats.Length; c++)
            _sourceFloatVelocities[c] = haveVelocity ? (_previousFloats[c] - _beforePreviousFloats[c]) * inverse : 0f;
    }
}
