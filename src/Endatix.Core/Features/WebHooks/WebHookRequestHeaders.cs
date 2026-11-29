namespace Endatix.Core.Features.WebHooks;

/// <summary>
/// This class contains the headers sent when a WebHook is fired.
/// </summary>
public static class WebHookRequestHeaders
{

    /// <summary>
    /// The event header. E.g. "form_created"
    /// </summary>
    public static string Event => $"{Constants.COMMON_HEADER_PREFIX}-Event";
    /// <summary>
    /// The entity header, e.g. "submission"
    /// </summary>
    public static string Entity => $"{Constants.COMMON_HEADER_PREFIX}-Entity";
    /// <summary>
    /// The action header, e.g. "created".
    /// </summary>
    public static string Action => $"{Constants.COMMON_HEADER_PREFIX}-Action";

    /// <summary>
    /// The hook id header. Unique Id associated with each Web Hook, so it can be traced and validated. Additionally, it can be used for ensuring indempotency of Web Hook requests.
    /// </summary>
    public static string HookId => $"{Constants.COMMON_HEADER_PREFIX}-Hook-Id";

    /// <summary>
    /// Compatibility spelling of <see cref="Signature"/>.
    /// </summary>
    public static string Siganture => Signature;

    /// <summary>One v1 HMAC-SHA256 value per active key.</summary>
    public static string Signature => $"{Constants.COMMON_HEADER_PREFIX}-Signature";

    /// <summary>Authenticated Unix timestamp in seconds.</summary>
    public static string Timestamp => $"{Constants.COMMON_HEADER_PREFIX}-Timestamp";


    /// <summary>
    /// The constants used in the headers.
    /// </summary>
    public static class Constants
    {
        /// <summary>
        /// The common header prefix.
        /// </summary>
        public const string COMMON_HEADER_PREFIX = "X-Endatix";

        /// <summary>
        /// The value of the User Agent header that should be sent with each Web Hook request
        /// </summary>
        public const string ENDATIX_USER_AGENT = "Endatix-HookGun";
    }
}
