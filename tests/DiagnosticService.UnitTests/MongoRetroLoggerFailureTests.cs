using System.Reflection;
using AwesomeAssertions;
using Diagnostic.Service.Common;
using DiagnosticExplorer;
using Xunit;

namespace DiagnosticService.UnitTests;

/// <summary>
///     Construction against a MongoDB that is not there (E7). The constructor starts the index
///     build on a detached task, so asserting that construction does not throw would pass even
///     with the try/catch deleted; the build is therefore awaited directly. It needs no database,
///     only a port nothing listens on.
/// </summary>
public sealed class MongoRetroLoggerFailureTests
{
    private const string UnreachableConnectionString = "mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500";

    [Fact]
    public async Task TheIndexBuild_AgainstAnUnreachableServer_IsSwallowedRatherThanFaulted()
    {
        MongoRetroLogger logger = new(UnreachableConnectionString, "unreachable-db");
        MethodInfo ensureIndexes = typeof(MongoRetroLogger).GetMethod(
            "EnsureIndexesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;

        Func<Task> build = () =>
            ((Task)ensureIndexes.Invoke(logger, [])!).WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );

        await build.Should().NotThrowAsync("index maintenance must never break logging or queries");
    }

    [Fact]
    public async Task WritingToAnUnreachableServer_SurfacesTheFailureToTheCaller()
    {
        MongoRetroLogger logger = new(UnreachableConnectionString, "unreachable-db");

        Func<Task> write = () =>
            logger.WriteMessages([new DiagnosticMsg { Message = "x" }], TestContext.Current.CancellationToken);

        await write.Should().ThrowAsync<Exception>("RetroManager's retry loop depends on the failure propagating");
    }
}
