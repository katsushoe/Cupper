using System;
using System.Collections.Concurrent;

namespace Cupper.Core.DI
{
    public class DIContainer<T>
	{
        private readonly ConcurrentDictionary<Type, T> _services = new();

        /// <summary>
        /// サービス登録（シングルトン）
        /// </summary>
        public void RegisterService<S>(S instance) where S : T
		{
            _services[typeof(S)] = instance;
        }

		/// <summary>
		/// サービス取得
		/// </summary>
		public S GetService<S>() where S : T
		{
			if (_services.TryGetValue(typeof(S), out var service))
			{
				if (service is S typed)
				{
					return typed;
				}

				if (service == null) return default!;

				throw new InvalidOperationException(
					$"Service type mismatch. Requested: {typeof(S).FullName}, Actual: {service.GetType().FullName}");
			}

			throw new InvalidOperationException(
				$"Service not registered: {typeof(S).FullName}");
		}
	}
}
