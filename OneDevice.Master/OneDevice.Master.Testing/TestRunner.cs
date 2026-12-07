using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneDevice.Master.Testing;

/// <summary>Progress of a run: one message per finished check and one per finished test case.</summary>
/// <param name="TestId">The test case the message belongs to.</param>
/// <param name="Check">A check that just finished, or null when the test case finished.</param>
/// <param name="Result">The finished test case, or null when a check finished.</param>
public sealed record TestProgress(string TestId, TestCheck? Check = null, TestCaseResult? Result = null);

/// <summary>
///     Runs test cases against one device, in the given order, and reports progress as it goes, in order: a case's
///     checks while it runs, then its result, on the thread that runs it. A test case that throws
///     is reported as failed with its message; cancellation stops the run after the running case has finished its
///     restore (write tests restore in a finally block, so a cancelled run still leaves the device as it was).
/// </summary>
public static class TestRunner
{
    public static async Task<TestRunResult> RunAsync(IEnumerable<IDeviceTest> tests, TestContext context,
        IProgress<TestProgress>? progress = null, CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var results = new List<TestCaseResult>();
        var cancelled = false;
        foreach (var test in tests)
        {
            var testStarted = DateTimeOffset.UtcNow;
            TestCaseResult result;
            try
            {
                var checks = progress == null ? null : new CheckProgress(progress, test.Id);
                result = await test.RunAsync(context, checks, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                result = new TestCaseResult(test.Id, test.Name, testStarted, DateTimeOffset.UtcNow, [],
                    "Cancelled. Parameters the test had written were restored.");
            }
            catch (Exception ex)
            {
                result = new TestCaseResult(test.Id, test.Name, testStarted, DateTimeOffset.UtcNow, [], ex.Message);
            }

            results.Add(result);
            progress?.Report(new TestProgress(test.Id, Result: result));
            if (cancelled) break;
        }

        return new TestRunResult(started, DateTimeOffset.UtcNow, context.Device.Protocol, context.Port,
            context.Device.VendorId, context.Device.DeviceId, results, cancelled);
    }

    /// <summary>
    ///     Passes a test case's checks on while the case reports them, not through <see cref="Progress{T}" />: that one
    ///     posts to the thread pool, so a check could arrive after its case's result, or after the run has ended.
    /// </summary>
    private sealed class CheckProgress(IProgress<TestProgress> progress, string testId) : IProgress<TestCheck>
    {
        public void Report(TestCheck value) => progress.Report(new TestProgress(testId, value));
    }

    /// <summary>JSON options for the run result: camelCase, enums as names.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ToJson(this TestRunResult result) => JsonSerializer.Serialize(result, Json);
}
