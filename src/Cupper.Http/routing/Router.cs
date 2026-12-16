using Cupper.Http.Exceptions;
using Cupper.Http.Http;
using Cupper.Http.RequestHandlers.Css;
using Cupper.Http.RequestHandlers.Error;
using Cupper.Http.RequestHandlers.Html;
using Cupper.Http.RequestHandlers.Image;
using Cupper.Http.RequestHandlers.Js;
using Cupper.Http.RequestHandlers.Rest;
using System;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Cupper.Http.Routing
{
    /**
     * Routerの基本クラス
     */
    public class Router
    {
        private const string REGEX_URI_PARAM_PATTERN = @"\{(?<param>[a-zA-Z_]+):(?<type>[a-z]+)\}";

        private RoutingMap _static_routes;
        private RoutingMap _dynamic_routes;
        private readonly string _wwwroot;

        private bool _setup_done = false;

        /**
         * スタティックルータ
         */
        protected RoutingMap StaticRoutes
        {
            get { return _static_routes; }
        }

        /**
         * ダイナミックルータ
         */
        protected RoutingMap DynamicRoutes
        {
            get { return _dynamic_routes; }
        }

        /**
         * コンストラクタ
         */
        public Router(string wwwroot)
        {
            _wwwroot = wwwroot;

			// スタティックルータ
			_static_routes = new RoutingMap();

            // ダイナミックルータ
            _dynamic_routes = new RoutingMap();
        }

        /**
         * ルーティングルールを構築する
         */
        protected void SetupRoutigns()
        {
            if (_setup_done) return;

            // スタティックルータ
            _static_routes.Merge(SetupStaticRoutings());

            // ダイナミックルータ
            _dynamic_routes.Merge(SetupDynamicRoutings());

            _setup_done = true;
        }

        /**
         * スタティックルーティングを構築
         */
        public virtual RoutingMap SetupStaticRoutings()
        {
            return new RoutingMap()
            {
                { "/", new EmptyResultRequestHandler() },
            };
        }

        /**
         * ダイナミックルーティングを構築
         */
        public virtual RoutingMap SetupDynamicRoutings()
        {
            return new RoutingMap()
            {
            };
        }

        /**
         * ルーティング
         */
        public void Route(HttpRequestInfo info, HttpServerResponse response)
        {
            if (!_setup_done) throw new RoutingMapNotInitializedException("Call SetupRoutigns() before route!");

            PathRequestHandler h = LookUpHandler(info.RawUrl, info.GetData);

            CpLog.Debug("Handler: " + h.GetType());

            // リクエストをハンドラで処理
            h.HandleRequest(info, response);
        }

        private static string ParsePath(string raw_url)
        {
            string path = raw_url.Split('?')[0];

            // 先頭の '/' を削除し、'/' を '\' に置換する
            path = path.TrimStart('/').Replace('/', '\\');

            return path;
        }   

        /**
         * 静的ファイルの解決先が wwwroot 配下に収まっているか検証する。
         * ".." やジャンクション経由で wwwroot の外のファイルが配信されるのを防ぐ
         * （HttpListener の正規化に依存せず、サーバ実装を差し替えても安全なようにコード側でも防御する）。
         */
        private bool IsUnderWwwroot(string candidate)
        {
            try
            {
                string root = Path.GetFullPath(_wwwroot)
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return Path.GetFullPath(candidate).StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                // 不正な文字を含む等でパスを解決できない場合は配信しない
                return false;
            }
        }

        /**
         * URL からリクエストハンドラを解決する。
         * 静的ファイル（wwwroot 配下）→ スタティックルート → ダイナミックルート → 404 の順で探す。
         *
         * internal なのは、応答（HttpListenerResponse）を組み立てずに解決結果だけを
         * テストから検証するため（Route 経由だと実リスナが必要になる）。
         */
        internal PathRequestHandler LookUpHandler(string raw_url, GetData get_params)
        {
            // クエリ文字列はルート照合に含めない（GETパラメータは GetData として別途解析済み）
            string path = raw_url.Split('?')[0];

            // ファイルが存在して拡張子がHTMLの場合はHTMLリクエストハンドラを返す
            var path2 = ParsePath(path);
            var path_in_www = Path.Combine(_wwwroot, path2);
            var ext = Path.GetExtension(path_in_www).ToLower();
            if (IsUnderWwwroot(path_in_www) && File.Exists(path_in_www))
            {
                if (ext == ".html")
                {
                    return new HtmlResultRequestHandler()
                    {
                        Content = File.ReadAllText(path_in_www),
                    };
                }
                else if (ext == ".css")
                {
                    return new TextCssResultRequestHandler()
                    {
                        Content = File.ReadAllText(path_in_www),
                    };
                }
                else if (ext == ".js")
                {
                    return new JavaScriptResultRequestHandler()
                    {
                        Content = File.ReadAllText(path_in_www),
                    };
                }
                else if (ext == ".json")
                {
                    return new Cupper.Http.RequestHandlers.Json.JsonResultRequestHandler()
                    {
                        Content = File.ReadAllText(path_in_www),
                    };
                }
                else if (ext == ".png")
                {
                    return new ImagePngResultRequestHandler().SetSuccessResponse(path_in_www);
                }
                else if (ext == ".svg")
                {
                    return new SvgResultRequestHandler()
                    {
                        Content = File.ReadAllText(path_in_www),
                    };
                }
                else if (ext == ".ico")
                {
                    return new ImageIconResultRequestHandler().SetSuccessResponse(path_in_www);
                }
            }

            // スタティックルータからリクエストハンドラを取得
            CpLog.Debug($"path={path}");
            PathRequestHandler? h = _static_routes.ContainsKey(path) ? _static_routes[path] : null;

            if (h != null)
            {
                return h;
            }

            // ダイナミックルータを検索してハンドラを探す
            // セグメント数の一致を必須にする（例: /api/mail が /api/mail/{id:int} に id なしで一致しないように）
            string[] path_parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach(var key in _dynamic_routes.Keys)
            {
                string[] key_parts = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (path_parts.Length != key_parts.Length) continue;

                // パラメータはマッチ確定まで確定させない（不一致だったルートの値で GetData を汚染しないため）
                var pending_params = new Dictionary<string, string>();

                bool all_part_match = true;
                for(int i=0; i<path_parts.Length; i++)
                {
                    string part = path_parts[i];
                    string kpart = key_parts[i];

                    Match m = Regex.Match(kpart, REGEX_URI_PARAM_PATTERN);
                    if (m.Success)
                    {
                        string p = m.Groups["param"].Value;
                        string t = m.Groups["type"].Value;

                        if (t == "int")
                        {
                            int result;
                            if (Int32.TryParse(part, out result))
                            {
                                pending_params[p] = result.ToString();
                            }
                            else
                            {
                                all_part_match = false;
                                break;
                            }
                        }
                        else if (t == "str" || t == "string")
                        {
                            pending_params[p] = part;
                        }
                        else
                        {
                            all_part_match = false;
                            break;
                        }
                    }
                    else if (kpart != part)
                    {
                        all_part_match = false;
                        break;
                    }
                }

                if (all_part_match)
                {
                    foreach (var kv in pending_params)
                    {
                        get_params[kv.Key] = kv.Value;
                    }
                    return _dynamic_routes[key];
                }
            }

            // 404 Not Found
            return new NotFoundRequestHandler();
        }
    }
}
