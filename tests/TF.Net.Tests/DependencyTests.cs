using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

namespace TF.Net.Tests;

/// <summary>
/// README.md, Rules: TF.Net references only the BCL (System.*, netstandard, mscorlib); its project has
/// no PackageReference, no ProjectReference and no Reference.
/// </summary>
public static class DependencyTests
{
    public static readonly string[] Assemblies = ["TF.Net"];

    public static bool IsAllowed(string reference) =>
        reference.StartsWith("System", StringComparison.Ordinal) || reference is "netstandard" or "mscorlib";

    public static List<string> ForbiddenReferences(string path)
    {
        using var pe = new PEReader(File.OpenRead(path));
        var metadata = pe.GetMetadataReader();
        return metadata.AssemblyReferences
            .Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name))
            .Where(name => !IsAllowed(name))
            .ToList();
    }

    public static void Run(Check check, string repoRoot)
    {
        foreach (var name in Assemblies)
        {
            var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
            check.Run($"{name}.dll references", () =>
            {
                var bad = ForbiddenReferences(path);
                check.That(bad.Count == 0, $"{name}.dll references {string.Join(", ", bad)}");
            });

            var project = Path.Combine(repoRoot, "src", name, name + ".csproj");
            check.Run($"{name}.csproj", () =>
            {
                var xml = XDocument.Load(project);
                var packages = xml.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include")).ToList();
                check.That(packages.Count == 0, $"{name}.csproj has package references: {string.Join(", ", packages)}");
                var projects = xml.Descendants("ProjectReference").Select(e => Path.GetFileName(((string?)e.Attribute("Include") ?? "").Replace('\\', '/'))).ToList();
                check.That(projects.Count == 0, $"{name}.csproj references {string.Join(", ", projects)}");
                check.That(!xml.Descendants("Reference").Any(), $"{name}.csproj has <Reference> items");
            });
        }

        // The rule itself must catch any non-BCL assembly: a game or mod assembly, a serializer, a JSON library.
        foreach (var bad in new[] { "Some.Game", "TowerFall", "FNA", "FortRise", "0Harmony", "MonoMod.Utils", "Newtonsoft.Json", "MessagePack" })
        {
            check.That(!IsAllowed(bad), $"dependency rule allows {bad}");
        }

        // And it does run on real metadata: this test assembly references TF.Net, which is not allowed for TF.Net itself.
        var self = typeof(DependencyTests).Assembly.Location;
        check.That(ForbiddenReferences(self).Contains("TF.Net"), "dependency check does not see TF.Net.Tests -> TF.Net");
    }
}
