using Cupper.Data;
using System;

namespace Cupper.Data
{
	public class DbServiceBase : Service
	{
		private readonly ConnectionProvider _provider;

		public DbServiceBase(ConnectionProvider provider)
		{
			_provider = provider;
		}
		
		protected Transaction BeginTransaction()
		{
			var connection = _provider.GetConnection();
			return new Transaction(connection);
		}
	}
}
