using Microsoft.Extensions.Options;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Its messages never quote a value: the connection string holds the password.</summary>
internal sealed class RabbitMqOptionsValidator : IValidateOptions<RabbitMqOptions>
{
    // The longest wait a .NET timer supports is a little more.
    private static readonly TimeSpan _longestTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    public ValidateOptionsResult Validate(string? name, RabbitMqOptions options)
    {
        List<string> failures = [];
        if (!IsBrokerAddress(options.ConnectionString))
        {
            failures.Add($"{RabbitMqOptions.SECTION_NAME}:{nameof(options.ConnectionString)} must look like "
                + "amqps://user:password@host/vhost, with special characters escaped.");
        }
        if (!IsManagementAddress(options.ManagementUri))
        {
            failures.Add($"{RabbitMqOptions.SECTION_NAME}:{nameof(options.ManagementUri)} must be the http(s) address of the "
                + "RabbitMQ management API, such as https://host:15671/api/, without a user.");
        }
        if (options.ConfirmTimeout <= TimeSpan.Zero || options.ConfirmTimeout > _longestTimeout)
        {
            failures.Add($"{RabbitMqOptions.SECTION_NAME}:{nameof(options.ConfirmTimeout)} must be positive and at most {_longestTimeout}.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // The client falls back to the guest user when the address names none, so a missing user or password is refused here.
    private static bool IsBrokerAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "amqp" or "amqps"
        && uri.Host.Length > 0
        && uri.UserInfo.Split(':') is [{ Length: > 0 }, { Length: > 0 }]
        && uri.Segments.Length <= 2;

    private static bool IsManagementAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0;
}
