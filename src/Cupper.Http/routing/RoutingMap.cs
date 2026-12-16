using System;
using System.Collections.Generic;

namespace Cupper.Http.Routing
{
    /**
     * ルーティングマップ
     * 
     * パス文字列 => RequestHandlerのマップ
     */
    public class RoutingMap : Dictionary<string, PathRequestHandler>
    {
        /**
         * ルーティングマップをマージ（上書き）する
         */
        public void Merge(RoutingMap map)
        {
            foreach(var key in map.Keys)
            {
                this[key] = map[key];
            }
        }
    }
}
