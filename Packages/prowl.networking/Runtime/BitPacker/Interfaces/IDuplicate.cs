using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public interface IDuplicate<out T>
    {
        T Duplicate();
    }
}
