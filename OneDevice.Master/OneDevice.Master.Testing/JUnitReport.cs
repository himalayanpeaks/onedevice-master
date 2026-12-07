using System.Globalization;
using System.Xml.Linq;

namespace OneDevice.Master.Testing;

/// <summary>
///     Writes a <see cref="TestRunResult" /> as JUnit XML, so a CI runner (GitHub Actions, Azure Pipelines, Jenkins)
///     shows the device tests like unit tests: one testsuite per run, one testcase per test case of the specification,
///     with each check in the output. A skipped test case becomes &lt;skipped&gt;, a failed one &lt;failure&gt;.
/// </summary>
public static class JUnitReport
{
    public static string ToJUnitXml(this TestRunResult result, string? suiteName = null)
    {
        var name = suiteName ?? $"{result.Protocol} port {result.Port + 1} " +
            $"(vendor {result.VendorId}, device {result.DeviceId})";
        var suite = new XElement("testsuite",
            new XAttribute("name", name),
            new XAttribute("tests", result.Tests.Count),
            new XAttribute("failures", result.Failed),
            new XAttribute("skipped", result.Skipped),
            new XAttribute("errors", 0),
            new XAttribute("timestamp", result.StartedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
            new XAttribute("time", Seconds(result.FinishedAt - result.StartedAt)),
            result.Tests.Select(ToTestCase));
        if (result.Cancelled)
            suite.Add(new XElement("properties",
                new XElement("property", new XAttribute("name", "cancelled"), new XAttribute("value", "true"))));

        return new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("testsuites", suite)).ToString();
    }

    private static XElement ToTestCase(TestCaseResult test)
    {
        var element = new XElement("testcase",
            new XAttribute("name", $"{test.Id} {test.Name}"),
            new XAttribute("classname", test.Id),
            new XAttribute("time", Seconds(test.FinishedAt - test.StartedAt)));

        if (test.Verdict == TestVerdict.Failed)
        {
            var failed = test.Checks.Where(c => c.Verdict == TestVerdict.Failed).ToList();
            var message = test.Error ?? (failed.Count == 1
                ? $"{failed[0].Check}: {failed[0].Detail ?? "failed"}"
                : $"{failed.Count} checks failed");
            element.Add(new XElement("failure", new XAttribute("message", message),
                new XAttribute("type", test.Error != null ? "error" : "assertion"),
                new XCData(string.Join("\n", failed.Select(Describe)))));
        }
        else if (test.Verdict == TestVerdict.Skipped)
        {
            element.Add(new XElement("skipped",
                new XAttribute("message", test.Checks.FirstOrDefault()?.Detail ?? "Not applicable to this device")));
        }

        var output = string.Join("\n", test.Checks.Select(Describe));
        if (output.Length > 0) element.Add(new XElement("system-out", new XCData(output)));
        return element;
    }

    private static string Describe(TestCheck c) =>
        $"[{c.Verdict}] {c.Check}\n  sent:     {c.SentToSensor}\n  received: {c.ReceivedFromSensor}\n" +
        $"  expected: {c.Expected}" + (c.Detail != null ? $"\n  detail:   {c.Detail}" : "");

    private static string Seconds(TimeSpan span) =>
        span.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
}
