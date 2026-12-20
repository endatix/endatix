using System.Net.Sockets;
using Endatix.Infrastructure.Email;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Endatix.Infrastructure.Features.Account.Emails;

/// <summary>Why an account email was not sent, in words that are safe to log at Warning.</summary>
/// <remarks>
/// A provider's message can quote the recipient's address, as an SMTP 5.1.1 reply or an API response body does, so a
/// reason is built only from status codes, error kinds and template names, never from an exception's message.
/// </remarks>
internal static class AccountEmailFailureReason
{
    public static string Of(Exception exception) =>
        OfMailServer(exception)
        ?? OfConnection(exception)
        ?? OfProvider(exception)
        ?? $"the send failed with {exception.GetType().Name}";

    private static string? OfMailServer(Exception exception) => exception switch
    {
        SmtpCommandException smtp => $"the mail server refused the email with {(int)smtp.StatusCode} ({smtp.ErrorCode})",
        AuthenticationException { InnerException: SmtpCommandException smtp } =>
            $"the mail server refused the login with {(int)smtp.StatusCode}",
        AuthenticationException => "the mail server refused the login",
        SslHandshakeException => "the TLS handshake with the mail server failed",
        SmtpProtocolException protocol => $"the SMTP exchange with the mail server failed ({protocol.ErrorType})",
        _ => null,
    };

    private static string? OfConnection(Exception exception) => exception switch
    {
        SocketException socket => ConnectionFailed(socket),
        IOException { InnerException: SocketException socket } => ConnectionFailed(socket),
        HttpRequestException http => $"the request to the mail provider failed ({http.HttpRequestError})",
        _ => null,
    };

    private static string? OfProvider(Exception exception) => exception switch
    {
        EmailProviderException provider => $"{provider.Provider} rejected the email with status {(int)provider.StatusCode}",
        EmailTemplateNotFoundException template => $"the email template '{template.TemplateId}' was not found",
        _ => null,
    };

    private static string ConnectionFailed(SocketException socket) =>
        $"the connection to the mail server failed ({socket.SocketErrorCode})";
}
