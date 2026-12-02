using Microsoft.Extensions.Logging;

namespace Endatix.Core.Tests.Handlers;

/// <summary>
/// Renders the structured values a substitute logger received, one property level deep, the way a destructuring sink
/// such as Serilog's <c>{@Value}</c> would write an object.
/// </summary>
internal static class LoggedValues
{
    public static string Render(ILogger logger) =>
        string.Join(
            Environment.NewLine,
            logger.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
                .SelectMany(call => call.GetArguments()[2] as IEnumerable<KeyValuePair<string, object?>> ?? [])
                .Select(pair => RenderValue(pair.Value)));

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
