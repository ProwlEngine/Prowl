using Prowl.Runtime;
using Prowl.Vector;

using Prowl.Echo;
namespace Prowl.Networking
{
    public abstract partial class NetworkRigidbodyBase
    {
        [Header("Debug")]
        [SerializeField] private bool _debugGizmos;

        private Double3 _prePredictionTarget;

        public override void DrawGizmos()
        {
            if (!_debugGizmos || !hasBody)
                return;

            bool amIController = isSpawned && IsController(_ownerAuth);

            Debug.DrawWireSphere(bodyPosition, 0.2f, amIController ? Color.Green : Color.Cyan);

            if (!amIController && isSpawned)
            {
                if (!TryToWorldPosition(_targetPosition, _targetParent, _targetPositionFrame, out var worldTargetPos))
                    return;
                Quaternion worldTargetRot = ToWorldRotation(_targetRotation, _targetParent);

                if (TryToWorldPosition(_latestRawSnapshotPos, _latestRawSnapshotParent, _latestRawSnapshotFrame, out var rawPosition))
                    Debug.DrawWireSphere(rawPosition, 0.1f, new Color(1f, 1f, 1f, 0.3f));

                Debug.DrawLine(bodyPosition, worldTargetPos, Color.Red);
                Debug.DrawWireCube(worldTargetPos, Float3.One * 0.15f, NormalizeQuaternion(worldTargetRot), new Color(1f, 0.5f, 0f));
            }

            Debug.DrawArrow(bodyPosition, GetLinearVelocity() * 0.5f, Color.Blue);
        }

        public override void DrawGizmosSelected()
        {
            if (!hasBody || !isSpawned || IsController(_ownerAuth))
                return;

            if (!TryToWorldPosition(_prePredictionTarget, _targetParent, _targetPositionFrame, out var worldPrePred) ||
                !TryToWorldPosition(_targetPosition, _targetParent, _targetPositionFrame, out var worldTargetPos))
                return;

            Debug.DrawWireSphere(worldPrePred, 0.15f, Color.Yellow);
            Debug.DrawWireSphere(worldTargetPos, 0.15f, Color.Magenta);

            if (_predictionFactor > 0f)
                Debug.DrawLine(worldPrePred, worldTargetPos, Color.Magenta);
        }
    }
}
