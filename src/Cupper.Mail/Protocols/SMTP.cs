using System;

namespace Cupper.Mail.Protocols
{
    public class SMTP
    {
        public const int DEFAULT_PORT = 25;
        public const int DEFAULT_SSL_PORT = 465;
        public const int DEFAULT_SUBMISSION_PORT = 587; // メール投稿（RFC 6409）。StartTLS 前提
    }
}
