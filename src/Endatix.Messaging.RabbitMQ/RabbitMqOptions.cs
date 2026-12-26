using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Where the broker is. Both values are required; the host does not start without them.</summary>
[Experimental("ENDATIX0015")]
public sealed class RabbitMqOptions
{
    /// <summary>The configuration section these options are read from.</summary>
    public const string SECTION_NAME = "Endatix:Messaging:RabbitMq";

    /// <summary>
    /// The AMQP address with the user, the password and the virtual host: <c>amqps://user:password@host/vhost</c>.
    /// Escape special characters as in any URI. It is a secret.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// The address of the management API of the same broker, such as <c>https://host:15671/api/</c>, without a user. It
    /// is read with the user of <see cref="ConnectionString"/>, which needs the <c>management</c> tag for that.
    /// </summary>
    public string ManagementUri { get; set; } = "";
}
