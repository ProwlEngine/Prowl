using System;
using System.Collections.Generic;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Runtime;

namespace Prowl.Networking
{
    internal struct NetAnimatorActionBatch : IPackedAuto, IDisposable
    {
        public DisposableList<NetAnimatorRPC> actions;

        public void Dispose()
        {
            actions.Dispose();
        }

        /// <summary>The animator's whole state: parameters, the playing clip, speed and root motion.</summary>
        public static NetAnimatorActionBatch CreateReconcile(HashSet<string> ignore, Animator animator)
        {
            var actions = DisposableList<NetAnimatorRPC>.Create();

            SyncParameters(ignore, animator, actions);

            if (!animator.IsGraph && animator.CurrentClip.IsValid())
            {
                actions.Add(new NetAnimatorRPC(NetAnimatorAction.Play, animator.CurrentClip.Name)
                {
                    time = animator.NormalizedTime
                });
            }

            actions.Add(new NetAnimatorRPC(NetAnimatorAction.SetSpeed) { floatValue = animator.Speed });
            actions.Add(new NetAnimatorRPC(NetAnimatorAction.SetApplyRootMotion) { boolValue = animator.ApplyRootMotion });

            return new NetAnimatorActionBatch
            {
                actions = actions
            };
        }

        private static void SyncParameters(HashSet<string> ignore, Animator animator, DisposableList<NetAnimatorRPC> actions)
        {
            var graph = animator.Graph;
            if (graph.IsNotValid())
                return;

            foreach (var param in graph.Parameters)
            {
                if (ignore.Contains(param.Name) || param.Trigger)
                    continue;

                if (NetworkAnimator.TryCapture(animator, param, out var action))
                    actions.Add(action);
            }
        }
    }
}
