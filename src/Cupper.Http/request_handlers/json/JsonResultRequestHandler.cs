using Cupper.Http.RequestHandlers.Js;

namespace Cupper.Http.RequestHandlers.Json
{
	/// <summary>
	/// レスポンスとして JSON ファイルの内容を返す RequestHandler。
	/// 本文の書き出しは <see cref="JavaScriptResultRequestHandler"/> と同じで、Content-Type のみ差し替える。
	/// </summary>
	public class JsonResultRequestHandler : JavaScriptResultRequestHandler
	{
		protected override string ContentType
		{
			get { return "application/json; charset=utf-8"; }
		}
	}
}
