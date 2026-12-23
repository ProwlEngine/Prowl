using Prowl.Networking;
using Prowl.Networking.Modules;
using Prowl.Networking.Utils;

using Prowl.Runtime;
using Prowl.Runtime.Resources;

[assembly: EngineModule(typeof(NetworkingModule))]

namespace Prowl.Networking
{
    public sealed class NetworkingModule : EngineModule
    {
        public override void Initialize() => ResetSession();

        /// <summary>Clears the static state a play session leaves behind, so the next one starts clean.</summary>
        internal static void ResetSession()
        {
            InstanceHandler.ClearAll();
            NetworkManager.ResetStatics();
            AsyncDestroyer.Reset();
            NetworkPoolManager.ClearPools();
            NetworkLoop.Reset();
        }

        public override SceneModule CreateSceneModule(Scene scene) => new NetworkSceneModule();
    }

    /// <summary>Runs the networking update hooks from the main scene's loop.</summary>
    internal sealed class NetworkSceneModule : SceneModule
    {
        bool _drove;

        bool isDriver => Scene.IsPlaying && ReferenceEquals(Scene, Scene.Main);

        public override void BeforeUpdate()
        {
            if (!isDriver)
                return;
            _drove = true;
            NetworkLoop.beforeUpdate.Invoke();
        }

        public override void BetweenUpdates()
        {
            if (!isDriver)
                return;
            NetworkLoop.afterUpdate.Invoke();
            NetworkLoop.beforeLateUpdate.Invoke();
        }

        public override void AfterLateUpdate()
        {
            if (!isDriver)
                return;
            NetworkLoop.afterLateUpdate.Invoke();
            NetworkLoop.postLateUpdate.Invoke();
        }

        public override void AfterFixedUpdate()
        {
            if (isDriver)
                NetworkLoop.afterFixedUpdate.Invoke();
        }

        public override void Dispose()
        {
            if (_drove)
                NetworkingModule.ResetSession();
        }
    }
}
