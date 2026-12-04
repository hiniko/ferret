using System.Runtime.CompilerServices;
using System.Xml.Linq;
using FluentAssertions;

namespace Ferret.Migrations.Tests.DependencyInjection;

public class BuildTransitiveTargetsTests
{
    // The targets file names FerretDesignTimeServices by string; a rename or move would silently turn
    // zero-config wiring off. Resolve the string the way EF does.
    [Fact]
    public void DesignTimeServicesReference_resolves_to_FerretDesignTimeServices()
    {
        var targets = XDocument.Load(TargetsPath());
        var typeName = targets.Descendants("AssemblyAttribute")
            .Single(e => (string?)e.Attribute("Include") == "Microsoft.EntityFrameworkCore.Design.DesignTimeServicesReferenceAttribute")
            .Element("_Parameter1")!.Value;

        Type.GetType(typeName, throwOnError: true).Should().Be(typeof(FerretDesignTimeServices));
    }

    private static string TargetsPath([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!,
            "../../../src/Ferret.Migrations/buildTransitive/Ferret.Migrations.targets"));
}
