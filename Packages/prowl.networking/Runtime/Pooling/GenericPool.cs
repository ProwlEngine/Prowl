using System;
using System.Collections.Generic;
using Prowl.Runtime;
namespace Prowl.Networking.Pooling
{
    public class GenericPool<T>
    {
        private readonly Stack<T> _pool = new Stack<T>();
        private readonly Func<T> _factory;
        private readonly Action<T> _reset;

        public virtual int count => _pool.Count;

        public GenericPool(Func<T> factory, Action<T> reset)
        {
            _factory = factory;
            _reset = reset;
        }

        public virtual T Allocate()
        {
            return _pool.Count > 0 ? _pool.Pop() : _factory();
        }

        public virtual void Delete(T obj)
        {
            _reset(obj);
            _pool.Push(obj);
        }
    }
}