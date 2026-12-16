using Microsoft.Extensions.Logging;

namespace Circles.Pathfinder.Host;

/// <summary>Log level filters of the pathfinder host.</summary>
public static class PathfinderLogging
{
    public static void ApplyFilters(ILoggingBuilder logging)
    {
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Circles.Pathfinder.Host", LogLevel.Debug);

        // RequestBodyLoggingMiddleware logs the body of every findPath request
        // at Debug. Bodies with simulated balances and trusts run to hundreds of
        // KB, and in production they were most of this service's log volume.
        // Set this filter to Debug to log the bodies again.
        logging.AddFilter(typeof(RequestBodyLoggingMiddleware).FullName, LogLevel.Information);
    }
}
