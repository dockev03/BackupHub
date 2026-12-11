using System.Net.Sockets;
using BackupHub.Application.Alerts;
using BackupHub.Domain.Alerts;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using IMailTransport = BackupHub.Application.Alerts.IMailTransport;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>MailKit behind <see cref="IMailTransport"/>: one connection per message, closed at once.</summary>
internal sealed class MailKitTransport(IOptions<AlertsOptions> options) : IMailTransport
{
    public async Task SendAsync(SmtpConnection connection, OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(mail);
        var timeout = options.Value.SmtpTimeout;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout * 3);
        try
        {
            var message = Build(connection, mail);
            using var client = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds };
            var socket = connection.Security switch
            {
                SmtpSecurity.None => SecureSocketOptions.None,
                SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
                _ => SecureSocketOptions.StartTls,
            };
            await client.ConnectAsync(connection.Host, connection.Port, socket, timeoutSource.Token);
            if (!string.IsNullOrEmpty(connection.Username))
            {
                await client.AuthenticateAsync(connection.Username, connection.Password ?? string.Empty, timeoutSource.Token);
            }

            await client.SendAsync(message, timeoutSource.Token);
            await client.DisconnectAsync(true, timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MailSendException("The SMTP server did not answer in time.", permanent: false);
        }
        catch (AuthenticationException exception)
        {
            throw new MailSendException("The SMTP server refused the sign-in.", permanent: true, exception);
        }
        catch (SmtpCommandException exception)
        {
            // 5xx: refused for good (address, policy); 4xx: the server asks to try again later.
            throw new MailSendException($"{(int)exception.StatusCode} {Bounded(exception.Message)}", (int)exception.StatusCode >= 500, exception);
        }
        catch (Exception exception) when (exception is SmtpProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException
            or SslHandshakeException or SocketException or IOException or TimeoutException)
        {
            throw new MailSendException(Bounded(exception.Message), permanent: false, exception);
        }
    }

    private static MimeMessage Build(SmtpConnection connection, OutgoingMail mail)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(connection.FromName ?? string.Empty, connection.FromAddress));
        foreach (var recipient in mail.To)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        message.Subject = mail.Subject.ReplaceLineEndings(" ");
        message.Body = new BodyBuilder { HtmlBody = mail.Html, TextBody = mail.Text }.ToMessageBody();
        return message;
    }

    private static string Bounded(string value) => value.Length <= 200 ? value : value[..200];
}
