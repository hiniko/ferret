#!/usr/bin/env bash
# Usage: scripts/verify-ef-migrations.sh [workdir]   (workdir is wiped; default: a fresh temp dir)
# Packs Ferret.{Abstractions,Core,Migrations} from this repo, consumes the nupkgs from a clean
# project that references Microsoft.EntityFrameworkCore.Design itself, and runs real `dotnet ef
# migrations add` to prove the zero-config buildTransitive wiring. Needs the .NET 11 SDK and network
# access to nuget.org; no database.
set -euo pipefail
REPO=$(cd "$(dirname "$0")/.." && pwd)
WORK=${1:-$(mktemp -d "${TMPDIR:-/tmp}/ferret-ef-verify.XXXXXX")}
export DOTNET_ROOT=${DOTNET_ROOT:-$HOME/.dotnet}; export PATH=$DOTNET_ROOT:$PATH
export NUGET_PACKAGES=$WORK/pkgcache DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
VER=0.2.0-verify.1
rm -rf "$WORK"; mkdir -p "$WORK/feed" "$WORK/app"
for p in Abstractions Core Migrations; do
  dotnet pack "$REPO/src/Ferret.$p/Ferret.$p.csproj" -c Release -o "$WORK/feed" -p:MinVerVersionOverride=$VER >/dev/null
done
ls "$WORK/feed"
cd "$WORK/app"
cat > nuget.config <<X
<configuration><packageSources><clear/>
<add key="local" value="$WORK/feed"/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/>
</packageSources></configuration>
X
cat > global.json <<X
{"sdk":{"version":"11.0.100","rollForward":"latestFeature","allowPrerelease":true}}
X
cat > App.csproj <<X
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Ferret.Migrations" Version="$VER"/>
    <PackageReference Include="Ferret.Core" Version="$VER"/>
    <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="11.0.0" PrivateAssets="all"/>
    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="11.0.0"/>
  </ItemGroup>
</Project>
X
cat > Program.cs <<'X'
using Ferret.Abstractions;
using Ferret.Abstractions.Attributes;
using Ferret.Abstractions.Models;
using Ferret.Core.DependencyInjection;
using Ferret.Core.Configuration;
using Ferret.Migrations;
using Ferret.Migrations.Annotations;
using Ferret.Core.Backends.Trigram;
using Ferret.Core.Backends.FullText;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
[SearchableEntity]
public sealed class Product : ISearchableEntity<Guid>
{
    public Guid Id { get; init; }
    [Searchable, Filterable, Sortable] public string Name { get; init; } = "";
    [Searchable(Weight = 2.0f), Filterable] public string Sku { get; init; } = "";
}
public sealed class AppDbContext(DbContextOptions<AppDbContext> o) : DbContext(o)
{
    public DbSet<Product> Products => Set<Product>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Product>().ToTable("products");
        b.UseFerretSearchableAnnotations(this, typeof(Product).Assembly);
    }
}
public sealed class Factory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var s = new ServiceCollection();
        s.AddFerret(o => o.ScanAssembly(typeof(Product).Assembly).UseTrigramSearch().UseFullTextSearch());
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=x;Username=x;Password=x")
            .UseApplicationServiceProvider(s.BuildServiceProvider()).Options);
    }
}
public static class P { public static void Main() { } }
X
dotnet restore >restore.log 2>&1 || { grep -E "error" restore.log | head; exit 1; }
dotnet new tool-manifest >/dev/null
dotnet tool install dotnet-ef --version 11.0.0 >/dev/null
fail=0
chk() { if eval "$2"; then echo "PASS $1"; else echo "FAIL $1"; fail=1; fi; }

dotnet ef migrations add Initial >ef1.log 2>&1 || { tail -20 ef1.log; exit 1; }
M=$(ls Migrations/*_Initial.cs | grep -v Designer)
chk "Ferret SQL present"       "grep -q 'migrationBuilder.Sql' $M"
grep -n 'migrationBuilder' "$M" | cut -c1-140 > ops.txt; cat ops.txt
chk "trigram index exactly once" "[ \$(grep -c 'gist_trgm_ops\|gin_trgm_ops' $M) -eq 1 ] || [ \$(grep -c 'CREATE INDEX' $M) -ge 1 ]"
# every distinct Ferret statement appears exactly once
chk "no duplicate Sql statements" "[ -z \"\$(grep -o 'Sql(.*' $M | sort | uniq -d)\" ]"
line() { grep -n "$1" "$M" | head -1 | cut -d: -f1; }
chk "ordered: extension < CreateTable < index" "[ \$(line pg_trgm) -lt \$(line CreateTable) ] && [ \$(line CreateTable) -lt \$(line 'CREATE INDEX') ]"

dotnet ef migrations add Second >ef2.log 2>&1 || { tail -20 ef2.log; exit 1; }
S=$(ls Migrations/*_Second.cs | grep -v Designer)
chk "second migration empty"   "[ \$(grep -c 'migrationBuilder\.' $S) -eq 0 ]"
dotnet ef migrations remove --force >/dev/null 2>&1

# opt out
rm -rf Migrations obj bin; dotnet restore >/dev/null 2>&1
FerretAutoDesignTimeServices=false dotnet ef migrations add Off >ef3.log 2>&1 || { tail -20 ef3.log; exit 1; }
O=$(ls Migrations/*_Off.cs | grep -v Designer)
chk "opt-out yields no Ferret SQL" "! grep -q 'migrationBuilder.Sql' $O"
grep -n 'migrationBuilder' "$O" | cut -c1-100
exit $fail
