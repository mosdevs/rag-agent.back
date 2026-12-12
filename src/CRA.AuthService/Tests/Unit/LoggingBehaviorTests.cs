using CRA.Shared.Kernel.Behaviors;
using FluentResults;
using MediatR;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CRA.AuthService.Tests.Unit;

public sealed class LoggingBehaviorTests
{
    private const string SensitivePhone = "+989123456789";
    private const string SensitiveCode = "987654";
    private const string SensitiveToken = "private-refresh-credential";
    private const string SensitiveProfile = "Private profile name";

    [Fact]
    public async Task SuccessfulRequestLogsOnlyOperationAndElapsedTime()
    {
        var logger = new RecordingLogger<LoggingBehavior<SensitiveCommand, Result>>();
        var behavior = new LoggingBehavior<SensitiveCommand, Result>(logger);
        var expected = Result.Ok();

        var actual = await behavior.Handle(NewCommand(), () => Task.FromResult(expected), CancellationToken.None).ConfigureAwait(true);

        Assert.Same(expected, actual);
        Assert.Equal([1, 2], logger.Entries.Select(entry => entry.EventId.Id));
        Assert.Equal([LogLevel.Information, LogLevel.Information], logger.Entries.Select(entry => entry.Level));
        AssertPrivateMetadataOnly(logger.Entries);
    }

    [Fact]
    public async Task FailedGenericResultLogsFailureWithoutErrorMessageOrMetadata()
    {
        var logger = new RecordingLogger<LoggingBehavior<SensitiveQuery, Result<string>>>();
        var behavior = new LoggingBehavior<SensitiveQuery, Result<string>>(logger);
        var expected = Result.Fail<string>(new Error($"Provider rejected {SensitivePhone}: {SensitiveToken}")
            .WithMetadata("Code", SensitiveCode));

        var actual = await behavior.Handle(new SensitiveQuery(SensitivePhone), () => Task.FromResult(expected), CancellationToken.None).ConfigureAwait(true);

        Assert.Same(expected, actual);
        Assert.Equal([1, 3], logger.Entries.Select(entry => entry.EventId.Id));
        Assert.Equal(LogLevel.Warning, logger.Entries[1].Level);
        AssertPrivateMetadataOnly(logger.Entries);
    }

    [Fact]
    public async Task ExceptionIsRethrownWithoutLoggingSensitiveExceptionDetail()
    {
        var logger = new RecordingLogger<LoggingBehavior<SensitiveCommand, Result>>();
        var behavior = new LoggingBehavior<SensitiveCommand, Result>(logger);
        var expected = new InvalidOperationException($"Authentication failed for {SensitivePhone}, {SensitiveCode}, {SensitiveToken}");

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            behavior.Handle(NewCommand(), () => Task.FromException<Result>(expected), CancellationToken.None)).ConfigureAwait(true);

        Assert.Same(expected, actual);
        Assert.Equal([1, 4], logger.Entries.Select(entry => entry.EventId.Id));
        Assert.Equal(LogLevel.Error, logger.Entries[1].Level);
        AssertPrivateMetadataOnly(logger.Entries);
    }

    private static SensitiveCommand NewCommand() => new(SensitivePhone, SensitiveCode, SensitiveToken, SensitiveProfile);

    private static void AssertPrivateMetadataOnly(IReadOnlyList<LogEntry> entries)
    {
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.Equal(["RequestName", "{OriginalFormat}"], entry.State.Keys.Where(key => key != "ElapsedMs"));
            Assert.IsType<string>(entry.State["RequestName"]);
            foreach (var secret in (string[])[SensitivePhone, SensitiveCode, SensitiveToken, SensitiveProfile])
            {
                Assert.DoesNotContain(secret, entry.Formatted);
                Assert.DoesNotContain(entry.State.Values, value => value?.ToString()?.Contains(secret, StringComparison.Ordinal) == true);
            }
        });
        Assert.IsType<long>(entries[1].State["ElapsedMs"]);
    }

    private sealed record SensitiveCommand(string PhoneNumber, string Code, string RefreshToken, string FullName) : IRequest<Result>;
    private sealed record SensitiveQuery(string PhoneNumber) : IRequest<Result<string>>;
    private sealed record LogEntry(LogLevel Level, EventId EventId, Dictionary<string, object?> State, Exception? Exception, string Formatted);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            var structured = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state);
            Entries.Add(new LogEntry(logLevel, eventId, structured.ToDictionary(item => item.Key, item => item.Value),
                exception, formatter(state, exception)));
        }
    }
}
