using Microsoft.Extensions.Logging;

namespace GearQueue.IntegrationTests.Infrastructure;

/// <summary>
/// Routes library logs to the output of the currently running xunit test, which makes failures
/// in background worker loops visible in the test report.
/// </summary>
public static class TestLogging
{
    public static ILoggerFactory Factory { get; } = LoggerFactory.Create(b =>
    {
        b.SetMinimumLevel(LogLevel.Debug);
        b.AddProvider(new XunitLoggerProvider());
    });

    private sealed class XunitLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new XunitLogger(categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class XunitLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var output = TestContext.Current.TestOutputHelper;

            if (output is null)
            {
                return;
            }

            var shortCategory = category[(category.LastIndexOf('.') + 1)..];
            var line = $"[{DateTime.UtcNow:HH:mm:ss.fff} {logLevel} {shortCategory}] {formatter(state, exception)}";

            if (exception is not null)
            {
                line += Environment.NewLine + exception;
            }

            try
            {
                output.WriteLine(line);
            }
            catch (InvalidOperationException)
            {
                // The test finished while a background loop was still logging
            }
        }
    }
}
