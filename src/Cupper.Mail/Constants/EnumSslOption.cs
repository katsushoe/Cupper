namespace Cupper.Mail.Constants
{
    public enum EnumSslOption
    {
        None = 0,
        Auto,                   // 自動判別で接続する
        SslOnConnect,           // SSLで接続する
        StartTls,               // StartTLSで接続する
        StartTlsWhenAvailable,  // 可能ならStartTLSで接続する
    }
}
