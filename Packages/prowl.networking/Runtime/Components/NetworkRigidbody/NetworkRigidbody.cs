using System;
using Prowl.Networking.Packing;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;

namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Network Rigidbody3D")]
    public class NetworkRigidbody : NetworkRigidbodyBase
    {
        [Header("Settings Override")]
        [Tooltip("Optional. When assigned, this asset's Create() builds a per-instance correction object that controls all correction decisions. The correction fields above are passed as defaults via the correction context.")]
        [SerializeField] private NetworkRigidbodySettings _settingsOverride;

        /// <summary>
        /// Fired after this rigidbody applies a hard position correction teleport.
        /// </summary>
        public event Action<RigidbodyCorrectionContext> onTeleportCorrection;

        private Rigidbody3D _cachedRigidbody;
        private Rigidbody3D _rigidbody => _cachedRigidbody.IsValid() ? _cachedRigidbody : (_cachedRigidbody = GetComponent<Rigidbody3D>());

        private Transform _parentPoseTransform;
        private Rigidbody3D _parentPoseRigidbody;

        public override void OnAddedToScene()
        {
            _cachedRigidbody = GetComponent<Rigidbody3D>();
        }

        public NetworkRigidbodySettings settingsOverride
        {
            get => _settingsOverride;
            set
            {
                if (_settingsOverride == value)
                    return;
                _settingsOverride = value;
                DisposeSettingsInstance();
                EnsureSettingsInstance();
            }
        }

        public NetworkRigidbodySettingsInstance settingsInstance => settingsInstanceInternal as NetworkRigidbodySettingsInstance;

        protected override EngineObject settingsOverrideAsset => _settingsOverride;

        internal override IRigidbodyCorrectionInstance CreateSettingsInstance() => _settingsOverride.Create(this);

        internal override void RaiseTeleportCorrection(in RigidbodyCorrectionData data)
        {
            onTeleportCorrection?.Invoke(NetworkRigidbodySettingsInstance.ToContext(in data));
        }

        protected override Component bodyComponent => _rigidbody;

        protected override Float3 bodyPosition
        {
            get => _rigidbody.Position;
            set => _rigidbody.MovePosition(value);
        }

        protected override Quaternion bodyRotation
        {
            get => _rigidbody.Rotation;
            set => _rigidbody.MoveRotation(value);
        }

        protected override Float3 bodyLinearVelocity
        {
            get => NetworkRigidbodyPhysics.GetLinearVelocity(_rigidbody);
            set => NetworkRigidbodyPhysics.SetLinearVelocity(_rigidbody, value);
        }

        protected override Float3 bodyAngularVelocity
        {
            get => _rigidbody.AngularVelocity;
            set => NetworkRigidbodyPhysics.SetAngularVelocity(_rigidbody, value);
        }

        protected override float bodyMass
        {
            get => _rigidbody.Mass;
            set => _rigidbody.Mass = value;
        }

        protected override float bodyDrag
        {
            get => _rigidbody.LinearDamping;
            set => _rigidbody.LinearDamping = value;
        }

        protected override float bodyAngularDrag
        {
            get => _rigidbody.AngularDamping;
            set => _rigidbody.AngularDamping = value;
        }

        protected override bool bodyIsKinematic
        {
            get => _rigidbody.IsKinematic;
            set => _rigidbody.IsKinematic = value;
        }

        protected override bool bodyIsSleeping => _rigidbody.IsSleeping();

        protected override bool bodyHasFrozenRotation => (_rigidbody.Constraints & RigidbodyConstraints.FreezeRotation) != 0;

        protected override bool canApplyDynamicMotion => NetworkRigidbodyPhysics.CanApplyDynamicMotion(_rigidbody);

        protected override void MoveBodyPosition(Float3 position) => _rigidbody.MovePosition(position);

        protected override void MoveBodyRotation(Quaternion rotation) => _rigidbody.MoveRotation(rotation);

        protected override void AddBodyForce(Float3 force, NetworkForceMode mode)
        {
            NetworkRigidbodyPhysics.AddForce(_rigidbody, force, (ForceMode)mode);
        }

        protected override void AddBodyForceAtPosition(Float3 force, Float3 position, NetworkForceMode mode)
        {
            NetworkRigidbodyPhysics.AddForceAtPosition(_rigidbody, force, position, (ForceMode)mode);
        }

        protected override void AddBodyTorque(Float3 torque, NetworkForceMode mode)
        {
            NetworkRigidbodyPhysics.AddTorque(_rigidbody, torque, (ForceMode)mode);
        }

        protected override void ApplyBodyPositionSpring(Float3 targetPosition, Float3 targetLinearVelocity, float positionError, float positionStrength, float correctionRange)
        {
            NetworkRigidbodyPhysics.ApplyPositionSpring(
                _rigidbody,
                targetPosition,
                targetLinearVelocity,
                positionError,
                positionStrength,
                correctionRange,
                bodyDrag);
        }

        protected override void ApplyBodyRotationSpring(Quaternion targetRotation, Float3 targetAngularVelocity, float rotationStrength, bool kinematic)
        {
            NetworkRigidbodyPhysics.ApplyRotationSpring(_rigidbody, targetRotation, targetAngularVelocity, rotationStrength, kinematic);
        }

        protected override RigidbodySettingsData GetCurrentSettings()
        {
            if (_rigidbody.IsNotValid())
                return default;

            return new RigidbodySettingsData
            {
                mass = (Half)_rigidbody.Mass,
                drag = (Half)bodyDrag,
                angularDrag = (Half)bodyAngularDrag,
                useGravity = _rigidbody.UseGravity,
                isKinematic = _rigidbody.IsKinematic
            };
        }

        protected override void ApplySettings(in RigidbodySettingsData settings)
        {
            _rigidbody.Mass = (float)settings.mass;
            bodyDrag = (float)settings.drag;
            bodyAngularDrag = (float)settings.angularDrag;
            _rigidbody.UseGravity = settings.useGravity;
            _rigidbody.IsKinematic = settings.isKinematic;
        }

        private Rigidbody3D ResolveParentRigidbody(Transform parent)
        {
            if (_parentPoseTransform != parent)
            {
                _parentPoseTransform = parent;
                _parentPoseRigidbody = parent.IsValid() ? parent.GameObject.GetComponentInParent<Rigidbody3D>() : null;
                if (_parentPoseRigidbody == _rigidbody)
                    _parentPoseRigidbody = null;
            }

            return _parentPoseRigidbody;
        }

        protected override bool TryGetParentBody(Transform parent, out Transform bodyTransform, out Float3 position, out Quaternion rotation)
        {
            var rb = ResolveParentRigidbody(parent);
            if (rb.IsNotValid())
            {
                bodyTransform = null;
                position = default;
                rotation = default;
                return false;
            }

            bodyTransform = rb.Transform;
            position = rb.Position;
            rotation = rb.Rotation;
            return true;
        }

        protected override bool TryGetParentBodyMotion(Transform parent, out Float3 linearVelocity, out Float3 angularVelocity, out Float3 worldCenterOfMass)
        {
            var rb = ResolveParentRigidbody(parent);
            if (rb.IsNotValid())
            {
                linearVelocity = default;
                angularVelocity = default;
                worldCenterOfMass = default;
                return false;
            }

            linearVelocity = NetworkRigidbodyPhysics.GetLinearVelocity(rb);
            angularVelocity = rb.AngularVelocity;
            worldCenterOfMass = rb.WorldCenterOfMass;
            return true;
        }

        protected override void ClearParentBodyCache()
        {
            _parentPoseTransform = null;
            _parentPoseRigidbody = null;
        }

        public Float3 linearVelocity
        {
            get => _rigidbody.IsValid() ? bodyLinearVelocity : Float3.Zero;
            set { if (_rigidbody.IsValid()) bodyLinearVelocity = value; }
        }

        public Float3 angularVelocity
        {
            get => _rigidbody.IsValid() ? _rigidbody.AngularVelocity : Float3.Zero;
            set { if (_rigidbody.IsValid()) bodyAngularVelocity = value; }
        }

        public Float3 position
        {
            get => _rigidbody.IsValid() ? _rigidbody.Position : Transform.Position;
            set { if (_rigidbody.IsValid()) _rigidbody.MovePosition(value); }
        }

        public Quaternion rotation
        {
            get => _rigidbody.IsValid() ? _rigidbody.Rotation : Transform.Rotation;
            set { if (_rigidbody.IsValid()) _rigidbody.MoveRotation(value); }
        }

        public bool useGravity
        {
            get => _rigidbody.IsValid() && _rigidbody.UseGravity;
            set
            {
                if (_rigidbody.IsNotValid())
                    return;
                _rigidbody.UseGravity = value;
                SyncSettingsIfChanged();
            }
        }

        public void AddForce(Float3 force, ForceMode mode = ForceMode.Force)
        {
            AddForceInternal(force, (NetworkForceMode)mode);
        }

        public void AddForceAtPosition(Float3 force, Float3 position, ForceMode mode = ForceMode.Force)
        {
            AddForceAtPositionInternal(force, position, (NetworkForceMode)mode);
        }

        public void AddTorque(Float3 torque, ForceMode mode = ForceMode.Force)
        {
            AddTorqueInternal(torque, (NetworkForceMode)mode);
        }

        public void MovePosition(Float3 position)
        {
            if (_rigidbody.IsNotValid())
                return;
            _rigidbody.MovePosition(position);
        }

        public void MoveRotation(Quaternion rotation)
        {
            if (_rigidbody.IsNotValid())
                return;
            _rigidbody.MoveRotation(rotation);
        }
    }
}
