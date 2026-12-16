using System;

namespace Cupper.Core.Object
{
    public class CpObject : IEquatable<CpObject>
    {
        private Guid _guid;

        /**
         * ユニークID(GUID)
         */
        public virtual Guid GUID
        {
            get { return _guid; }
            set {  }
        }

        /**
         * コンストラクタ
         */
        public CpObject()
        {
            _guid = Guid.NewGuid();
        }
        public CpObject(Guid guid)
        {
            _guid = guid;
        }

        /**
         * ハッシュコード
         */
        public override int GetHashCode()
        {
            return _guid.GetHashCode();
        }

        /**
         * 比較
         */
        public override bool Equals(object? obj)
        {
            return Equals(obj as CpObject);
        }

        public bool Equals(CpObject? other)
        {
            if (other == null) return false;
            return _guid.Equals(other._guid);
        }
    }
}
