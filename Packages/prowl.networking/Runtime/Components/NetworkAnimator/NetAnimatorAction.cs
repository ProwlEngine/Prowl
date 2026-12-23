using Prowl.Networking.Packing;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public enum NetAnimatorAction : byte
    {
        SetBool,
        SetFloat,
        SetInteger,
        SetVector,
        SetTrigger,
        ResetTrigger,
        Play,
        CrossFade,
        SetSpeed,
        SetApplyRootMotion,
        Rebind
    }

    /// <summary>One recorded call on an <see cref="Animator"/>, replayed on the observers.</summary>
    public struct NetAnimatorRPC : IPackedSimple
    {
        public NetAnimatorAction type;

        /// <summary>The parameter or clip the action targets.</summary>
        public string name;

        public bool boolValue;
        public float floatValue;
        public int intValue;
        public Float3 vectorValue;

        /// <summary>Normalized start time for Play and CrossFade.</summary>
        public float time;

        public NetAnimatorRPC(NetAnimatorAction type, string name = null)
        {
            this.type = type;
            this.name = name;
            boolValue = default;
            floatValue = default;
            intValue = default;
            vectorValue = default;
            time = default;
        }

        public void Serialize(BitPacker packer)
        {
            Packer<NetAnimatorAction>.Serialize(packer, ref type);

            switch (type)
            {
                case NetAnimatorAction.SetBool:
                    Packer<string>.Serialize(packer, ref name);
                    Packer<bool>.Serialize(packer, ref boolValue);
                    break;
                case NetAnimatorAction.SetFloat:
                    Packer<string>.Serialize(packer, ref name);
                    Packer<float>.Serialize(packer, ref floatValue);
                    break;
                case NetAnimatorAction.SetInteger:
                    Packer<string>.Serialize(packer, ref name);
                    Packer<int>.Serialize(packer, ref intValue);
                    break;
                case NetAnimatorAction.SetVector:
                    Packer<string>.Serialize(packer, ref name);
                    Packer<Float3>.Serialize(packer, ref vectorValue);
                    break;
                case NetAnimatorAction.SetTrigger:
                case NetAnimatorAction.ResetTrigger:
                    Packer<string>.Serialize(packer, ref name);
                    break;
                case NetAnimatorAction.Play:
                    Packer<string>.Serialize(packer, ref name);
                    Packer<float>.Serialize(packer, ref time);
                    break;
                case NetAnimatorAction.CrossFade:
                    Packer<string>.Serialize(packer, ref name);
                    Packer<float>.Serialize(packer, ref time);
                    Packer<float>.Serialize(packer, ref floatValue);
                    break;
                case NetAnimatorAction.SetSpeed:
                    Packer<float>.Serialize(packer, ref floatValue);
                    break;
                case NetAnimatorAction.SetApplyRootMotion:
                    Packer<bool>.Serialize(packer, ref boolValue);
                    break;
                case NetAnimatorAction.Rebind:
                    break;
            }
        }

        public void Apply(Animator animator)
        {
            switch (type)
            {
                case NetAnimatorAction.SetBool:
                    animator.SetBool(name, boolValue);
                    break;
                case NetAnimatorAction.SetFloat:
                    animator.SetFloat(name, floatValue);
                    break;
                case NetAnimatorAction.SetInteger:
                    animator.SetInt(name, intValue);
                    break;
                case NetAnimatorAction.SetVector:
                    animator.SetVector(name, vectorValue);
                    break;
                case NetAnimatorAction.SetTrigger:
                    animator.SetTrigger(name);
                    break;
                case NetAnimatorAction.ResetTrigger:
                    animator.ResetTrigger(name);
                    break;
                case NetAnimatorAction.Play:
                    animator.Play(name, time);
                    break;
                case NetAnimatorAction.CrossFade:
                {
                    var clip = NetworkAnimator.FindClip(animator, name);
                    if (clip.IsValid())
                        animator.CrossFade(clip, time, floatValue);
                    break;
                }
                case NetAnimatorAction.SetSpeed:
                    animator.Speed = floatValue;
                    break;
                case NetAnimatorAction.SetApplyRootMotion:
                    animator.ApplyRootMotion = boolValue;
                    break;
                case NetAnimatorAction.Rebind:
                    animator.Rebind();
                    break;
            }
        }

        public override string ToString() => $"{type} {name}";
    }
}
