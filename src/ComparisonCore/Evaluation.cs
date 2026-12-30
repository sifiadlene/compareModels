using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace ComparisonCore;

public enum Correctness { Unavailable, Passed, Failed }
public enum EvaluationStatus { Completed, InfrastructureFailure }
public enum CommandOutcome { Passed, Failed, NotRun, InvalidReport }
public enum TestOutcome { Passed, Failed, Skipped }

public sealed record CommandReport(string CheckId, int? ExitCode, string? JUnitXml = null, string? Diagnostic = null);
public sealed record TestResult(string Name, string? ClassName, TestOutcome Outcome, string? Diagnostic = null);

public sealed record CommandResult(
    string CheckId, bool Withheld, int? ExitCode, CommandOutcome Outcome,
    ImmutableArray<TestResult> Tests, string? Diagnostic);

public sealed record EvaluationResult(ImmutableArray<CommandResult> Commands, string? Diagnostic)
{
    [JsonIgnore]
    public EvaluationStatus Status => Diagnostic is not null
        || Commands.Any(command => command.Outcome is CommandOutcome.NotRun or CommandOutcome.InvalidReport)
        ? EvaluationStatus.InfrastructureFailure : EvaluationStatus.Completed;

    [JsonIgnore]
    public Correctness Correctness =>
        Commands.Any(command => command.Outcome == CommandOutcome.Failed ||
            command.Tests.Any(test => test.Outcome == TestOutcome.Failed))
            ? Correctness.Failed
            : Status == EvaluationStatus.Completed && !Commands.IsEmpty &&
              Commands.All(command => command.Tests.All(test => test.Outcome == TestOutcome.Passed))
                ? Correctness.Passed : Correctness.Unavailable;

    public string DescribeChecks()
    {
        var text = new StringBuilder()
            .Append($"Evaluation: {(Status == EvaluationStatus.Completed ? "Completed" : "Infrastructure failure")}")
            .Append($"\nCorrectness: {Correctness}")
            .Append("\nPassing checks are evidence, not proof of defect-free code.");
        if (Diagnostic is not null)
        {
            text.Append($"\n{Diagnostic}");
        }
        foreach (var check in Commands)
        {
            string outcome = check.Outcome switch
            {
                CommandOutcome.NotRun => "Could not execute",
                CommandOutcome.InvalidReport => "Invalid report",
                _ => check.Outcome.ToString()
            };
            text.Append($"\n{check.CheckId}{(check.Withheld ? " (withheld)" : "")}: {outcome}");
            if (check.Diagnostic is not null)
            {
                text.Append($" - {check.Diagnostic}");
            }
            foreach (var test in check.Tests)
            {
                string name = test.ClassName is null ? test.Name : $"{test.ClassName}.{test.Name}";
                text.Append($"\n  {name}: {test.Outcome}");
                if (test.Diagnostic is not null)
                {
                    text.Append($" - {test.Diagnostic}");
                }
            }
        }
        return text.ToString();
    }

    internal static EvaluationResult FromReports(ImmutableArray<AcceptanceCheck> checks, IReadOnlyList<CommandReport> reports)
    {
        var byId = reports.ToLookup(report => report.CheckId, StringComparer.Ordinal);
        var declared = checks.Select(check => check.Id).ToHashSet(StringComparer.Ordinal);
        string? diagnostic = reports.Any(report => !declared.Contains(report.CheckId))
            ? "The evaluator returned a result for an undeclared check." : null;
        return new([.. checks.Select(check => Interpret(check, byId[check.Id]))], diagnostic);
    }

    private static CommandResult Interpret(AcceptanceCheck check, IEnumerable<CommandReport> matching)
    {
        var reports = matching.ToArray();
        if (reports.Length != 1)
        {
            return new(check.Id, check.Withheld, null,
                reports.Length == 0 ? CommandOutcome.NotRun : CommandOutcome.InvalidReport, [],
                reports.Length == 0 ? "No command result." : "Duplicate command results.");
        }

        var report = reports[0];
        if (report.ExitCode is not int exitCode)
        {
            return new(check.Id, check.Withheld, null, CommandOutcome.NotRun, [],
                report.Diagnostic ?? "The acceptance command could not execute.");
        }

        var outcome = exitCode == 0 ? CommandOutcome.Passed : CommandOutcome.Failed;
        if (report.JUnitXml is null)
        {
            return new(check.Id, check.Withheld, exitCode, outcome, [], report.Diagnostic);
        }

        try
        {
            using var source = new StringReader(report.JUnitXml);
            using var reader = XmlReader.Create(source, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = 4 * 1024 * 1024
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name != "testsuite" && root?.Name != "testsuites")
            {
                throw new InvalidDataException("Expected a JUnit testsuite or testsuites element.");
            }

            var tests = ImmutableArray.CreateBuilder<TestResult>();
            foreach (var element in root!.Descendants())
            {
                if (element.Name == "testsuites" || (element.Name == "testsuite"
                    && element.Parent != root && element.Parent?.Name != "testsuite"))
                {
                    throw new InvalidDataException("The JUnit report contains a misnested test suite.");
                }
                if (element.Name == "testcase")
                {
                    tests.Add(ParseTest(element));
                }
            }
            if (tests.Count == 0)
            {
                throw new InvalidDataException("The JUnit report has no test cases.");
            }
            if (!tests.Any(test => test.Outcome == TestOutcome.Failed)
                && (outcome == CommandOutcome.Failed || root!.DescendantsAndSelf().Any(suite =>
                    (suite.Name == "testsuite" || suite.Name == "testsuites")
                    && ((long.TryParse((string?)suite.Attribute("failures"), out long failures) && failures > 0)
                        || (long.TryParse((string?)suite.Attribute("errors"), out long errors) && errors > 0)))))
            {
                return new(check.Id, check.Withheld, exitCode, CommandOutcome.InvalidReport, tests.ToImmutable(),
                    "The command or JUnit summary reported failure without a corresponding failed JUnit case.");
            }
            return new(check.Id, check.Withheld, exitCode, outcome, tests.ToImmutable(), report.Diagnostic);
        }
        catch (XmlException)
        {
            return new(check.Id, check.Withheld, exitCode, CommandOutcome.InvalidReport, [], "Malformed or oversized JUnit XML.");
        }
        catch (InvalidDataException exception)
        {
            return new(check.Id, check.Withheld, exitCode, CommandOutcome.InvalidReport, [], exception.Message);
        }
    }

    private static TestResult ParseTest(XElement element)
    {
        string? name = (string?)element.Attribute("name");
        var outcomes = element.Elements().Where(child =>
            child.Name == "failure" || child.Name == "error" || child.Name == "skipped").ToArray();
        if (string.IsNullOrWhiteSpace(name) || element.Parent?.Name != "testsuite" || outcomes.Length > 1)
        {
            throw new InvalidDataException("The JUnit report contains an invalid test case.");
        }
        var outcome = outcomes.Length == 0 ? null : outcomes[0];
        string? diagnostic = (string?)outcome?.Attribute("message") ?? outcome?.Value.Trim();
        return new(name, (string?)element.Attribute("classname"), outcome is null ? TestOutcome.Passed
            : outcome.Name == "skipped" ? TestOutcome.Skipped : TestOutcome.Failed,
            string.IsNullOrWhiteSpace(diagnostic) ? null : diagnostic);
    }
}
