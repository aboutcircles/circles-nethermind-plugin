using Circles.Pathfinder.Host;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Circles.Pathfinder.Tests;

[TestFixture]
public class PathfinderLoggingTests
{
    private ILoggerFactory _factory = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = LoggerFactory.Create(builder =>
        {
            PathfinderLogging.ApplyFilters(builder);
            builder.AddProvider(new AlwaysEnabledProvider());
        });
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    [Test]
    public void RequestBodyMiddleware_DoesNotLogAtDebug()
    {
        var logger = _factory.CreateLogger<RequestBodyLoggingMiddleware>();

        Assert.That(logger.IsEnabled(LogLevel.Debug), Is.False);
        Assert.That(logger.IsEnabled(LogLevel.Information), Is.True);
    }

    [Test]
    public void OtherHostCategories_KeepDebug()
    {
        var logger = _factory.CreateLogger("Circles.Pathfinder.Host.FindPathHandler");

        Assert.That(logger.IsEnabled(LogLevel.Debug), Is.True);
    }

    [Test]
    public void CategoriesOutsideTheHost_StartAtInformation()
    {
        var logger = _factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");

        Assert.That(logger.IsEnabled(LogLevel.Debug), Is.False);
        Assert.That(logger.IsEnabled(LogLevel.Information), Is.True);
    }

    // The filters decide; a provider whose loggers accept every level makes
    // IsEnabled report the filter result alone.
    private sealed class AlwaysEnabledProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new AlwaysEnabledLogger();
        public void Dispose() { }
    }

    private sealed class AlwaysEnabledLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        { }
    }
}
