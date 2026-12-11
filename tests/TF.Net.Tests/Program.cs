using TF.Net.Tests;

// TF.Net's checks. Usage: TF.Net.Tests <protocol dir> [repo root]
var protocol = args.Length > 0 ? args[0] : "protocol";
var repoRoot = args.Length > 1 ? args[1] : Path.GetFullPath(Path.Combine(protocol, ".."));

var check = new Check();
DependencyTests.Run(check, repoRoot);
ExampleTests.Run(check, protocol);

foreach (var failure in check.Failures) Console.WriteLine("FAIL " + failure);
Console.WriteLine($"{check.Passed} checks passed, {check.Failures.Count} failures");
return check.Failures.Count == 0 ? 0 : 1;
