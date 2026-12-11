using FluentAssertions;
using Npgsql;
using Xunit;

namespace Ferret.Core.Tests.Engine;

public sealed class MissingExtensionErrorTests
{
    private static PostgresException Pg(string sqlState, string message) =>
        new(message, "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("42883", "function similarity(text, unknown) does not exist")]
    [InlineData("42883", "operator does not exist: text % unknown")]
    [InlineData("42883", "operator does not exist: vector <=> vector")]
    [InlineData("42704", "type \"vector\" does not exist")]
    [InlineData("42704", "operator class \"gist_trgm_ops\" does not exist for access method \"gist\"")]
    public void Real_missing_extension_errors_are_mapped(string state, string message) =>
        FerretEngine.IsMissingExtensionError(Pg(state, message)).Should().BeTrue();

    [Theory]
    [InlineData("42883", "operator does not exist: public.channel = integer")]
    [InlineData("42883", "operator does not exist: timestamp without time zone = text")]
    [InlineData("42704", "type \"public.channel\" does not exist")]
    [InlineData("23505", "similarity trgm vector")]
    public void Other_errors_are_not_mapped(string state, string message) =>
        FerretEngine.IsMissingExtensionError(Pg(state, message)).Should().BeFalse();
}
