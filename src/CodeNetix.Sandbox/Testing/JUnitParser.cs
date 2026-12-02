using System.Globalization;
using System.Xml.Linq;
using CodeNetix.Contracts;

namespace CodeNetix.Sandbox.Testing;

/// <summary>
/// Lector de informes JUnit XML, el formato estándar del sector (historia 9.2): raíz <c>testsuites</c> o
/// <c>testsuite</c>, con suites anidadas o casos directamente bajo la raíz (variantes de Maven Surefire, Gradle,
/// pytest, Vitest y el reportero JUnit de <c>node --test</c>). Un <c>testcase</c> con <c>failure</c> o <c>error</c>
/// falla; con <c>skipped</c>, se omite. El nombre canónico es <c>classname.name</c> (o <c>name</c> si no hay clase).
/// </summary>
internal static class JUnitParser
{
    public static ParsedTestRun Parse(string xml)
    {
        var document = SafeXml.Load(xml, "JUnit");
        var root = document.Root ?? throw new FormatException("El informe JUnit no tiene elemento raíz.");
        if (root.Name.LocalName is not ("testsuites" or "testsuite"))
        {
            throw new FormatException($"El informe no es JUnit XML: la raíz es <{root.Name.LocalName}> (se esperaba <testsuites> o <testsuite>).");
        }

        var results = new List<TestCaseResult>();
        var duration = TimeSpan.Zero;
        foreach (var testCase in root.DescendantsAndSelf().Where(e => e.Name.LocalName == "testcase"))
        {
            var name = testCase.Attribute("name")?.Value.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var className = (testCase.Attribute("classname") ?? testCase.Attribute("class"))?.Value.Trim();
            var fullName = string.IsNullOrEmpty(className) ? name : $"{className}.{name}";

            if (double.TryParse(testCase.Attribute("time")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && seconds is > 0 and < 86_400)
            {
                duration += TimeSpan.FromSeconds(seconds);
            }

            var failure = testCase.Elements().FirstOrDefault(e => e.Name.LocalName is "failure" or "error");
            if (failure is not null)
            {
                var text = failure.Value.Trim();
                var message = failure.Attribute("message")?.Value.Trim();
                if (string.IsNullOrEmpty(message))
                {
                    message = FirstLine(text);
                }

                results.Add(new TestCaseResult(
                    fullName,
                    TestOutcomes.FailedOutcome,
                    string.IsNullOrEmpty(message) ? failure.Name.LocalName : message,
                    string.IsNullOrEmpty(text) ? null : text));
                continue;
            }

            var outcome = testCase.Elements().Any(e => e.Name.LocalName == "skipped")
                ? TestOutcomes.SkippedOutcome
                : TestOutcomes.PassedOutcome;
            results.Add(new TestCaseResult(fullName, outcome));
        }

        return TestOutcomes.FromResults(results, duration);
    }

    private static string FirstLine(string text)
    {
        var newline = text.IndexOfAny(['\r', '\n']);
        return newline < 0 ? text : text[..newline].Trim();
    }
}
