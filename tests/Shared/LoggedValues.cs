using Microsoft.Extensions.Logging;

namespace Endatix.Tests.Shared;

/// <summary>
/// Reads what a substitute <see cref="ILogger"/> received. Linked into each unit test project that asserts on logs.
/// </summary>
internal static class LoggedValues
{
    /// <summary>The formatted message of every <see cref="ILogger.Log"/> call, in order.</summary>
    public static List<string> Lines(ILogger logger) =>
        [.. LogCalls(logger).Select(arguments => arguments[2]?.ToString() ?? string.Empty)];

    /// <summary>The structured values of every <see cref="ILogger.Log"/> call, by placeholder name.</summary>
    public static List<KeyValuePair<string, object?>> Pairs(ILogger logger) =>
        [.. LogCalls(logger).SelectMany(arguments => arguments[2] as IEnumerable<KeyValuePair<string, object?>> ?? [])];

    /// <summary>
    /// Renders the structured values one property level deep, the way a destructuring sink such as Serilog's
    /// <c>{@Value}</c> would write an object.
    /// </summary>
    public static string Render(ILogger logger) =>
        string.Join(Environment.NewLine, Pairs(logger).Select(pair => RenderValue(pair.Value)));

    private static IEnumerable<object?[]> LogCalls(ILogger logger) =>
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments());

    private static string RenderValue(object? value)
    {
        if (value is null || value is string || value.GetType().IsPrimitive)
        {
            return value?.ToString() ?? string.Empty;
        }

        return string.Join(
            " ",
            value.GetType().GetProperties()
                .Where(property => property.GetIndexParameters().Length == 0)
                .Select(property => property.GetValue(value)?.ToString()));
    }
}
