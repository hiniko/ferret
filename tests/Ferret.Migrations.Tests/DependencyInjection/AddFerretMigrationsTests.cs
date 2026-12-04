using Ferret.Migrations.Tests.Handlers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Ferret.Migrations.Tests.DependencyInjection;

public class AddFerretMigrationsTests
{
    [Fact]
    public void Throws_when_no_differ_registered()
    {
        var act = () => new ServiceCollection().AddFerretMigrations();

        act.Should().Throw<InvalidOperationException>().WithMessage("*IDesignTimeServices*");
    }

    [Fact]
    public void Wraps_registered_differ()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMigrationsModelDiffer>(new NoopDiffer());

        services.AddFerretMigrations();

        services.BuildServiceProvider().GetRequiredService<IMigrationsModelDiffer>()
            .Should().BeOfType<FerretMigrationsModelDiffer>();
    }

    // EF runs [DesignTimeServicesReference] services before the provider's. On the provider-only
    // path (dotnet ef dbcontext scaffold) no differ exists yet, and throwing there would break the command.
    [Fact]
    public void FerretDesignTimeServices_skips_when_no_differ_registered()
    {
        var services = new ServiceCollection();

        new FerretDesignTimeServices().ConfigureDesignTimeServices(services);

        services.Should().BeEmpty();
    }

    // AddFerretMigrations only wraps non-keyed differs, so the design-time guard must ignore keyed ones too.
    [Fact]
    public void FerretDesignTimeServices_skips_when_only_a_keyed_differ_registered()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IMigrationsModelDiffer>("k", new NoopDiffer());

        new FerretDesignTimeServices().ConfigureDesignTimeServices(services);

        services.Should().ContainSingle();
    }
}
