using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Cupper.Http;

/// <summary>
/// リクエストハンドラへ公開する、HTTPトランスポート非依存のレスポンスアダプター。
/// </summary>
public sealed class HttpServerResponse
{
	private readonly HttpResponse _response;
	private readonly Stream _outputStream;

	/// <summary>ASP.NET Coreレスポンスをラップする。</summary>
	public HttpServerResponse(HttpResponse response)
	{
		ArgumentNullException.ThrowIfNull(response);
		_response = response;
		_outputStream = new NonClosingStream(response.Body);
	}

	/// <summary>HTTPステータスコード。</summary>
	public int StatusCode { get => _response.StatusCode; set => _response.StatusCode = value; }

	/// <summary>HTTP reason phrase。</summary>
	public string StatusDescription
	{
		get => _response.HttpContext.Features.Get<IHttpResponseFeature>()?.ReasonPhrase ?? string.Empty;
		set
		{
			IHttpResponseFeature? feature = _response.HttpContext.Features.Get<IHttpResponseFeature>();
			if (feature != null) feature.ReasonPhrase = value;
		}
	}

	/// <summary>Content-Type。</summary>
	public string? ContentType { get => _response.ContentType; set => _response.ContentType = value; }

	/// <summary>Content-Length。</summary>
	public long ContentLength64 { get => _response.ContentLength ?? 0; set => _response.ContentLength = value; }

	/// <summary>レスポンスヘッダー。</summary>
	public IHeaderDictionary Headers => _response.Headers;

	/// <summary>レスポンス本文。DisposeしてもKestrelの基底ストリームは閉じない。</summary>
	public Stream OutputStream => _outputStream;

	/// <summary>ヘッダーを設定する。</summary>
	public void AddHeader(string name, string value) => _response.Headers[name] = value;

	/// <summary>互換性用。レスポンス完了はKestrelが管理する。</summary>
	public void Close()
	{
	}

	/// <summary>接続を中断する。</summary>
	public void Abort() => _response.HttpContext.Abort();

	private sealed class NonClosingStream : Stream
	{
		private readonly Stream _inner;

		public NonClosingStream(Stream inner) => _inner = inner;
		public override bool CanRead => _inner.CanRead;
		public override bool CanSeek => _inner.CanSeek;
		public override bool CanWrite => _inner.CanWrite;
		public override long Length => _inner.Length;
		public override long Position { get => _inner.Position; set => _inner.Position = value; }
		public override void Flush() => _inner.Flush();
		public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
		public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
		public override void SetLength(long value) => _inner.SetLength(value);
		public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
		protected override void Dispose(bool disposing) { }
	}
}
