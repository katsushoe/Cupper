using System;

namespace Cupper.Data
{
	public interface Transactional
	{
		void Begin();
		void Commit();
		void Rollback();
	}
}
