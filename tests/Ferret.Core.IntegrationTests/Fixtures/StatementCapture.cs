using System.Diagnostics;
using Ferret.Core.Diagnostics;

namespace Ferret.Core.IntegrationTests.Fixtures;

/// <summary>
/// Collects the <c>db.statement</c> tag of every stopped Ferret activity. The engine under test
/// needs <c>WithStatementLogging()</c> or the tag is never set.
/// </summary>
public sealed class StatementCapture : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly List<string> _statements = [];

    public StatementCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == FerretDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.GetTagItem(FerretDiagnostics.Tags.DbStatement) is string sql)
                    lock (_statements) _statements.Add(sql);
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<string> Statements
    {
        get { lock (_statements) return [.. _statements]; }
    }

    public void Dispose() => _listener.Dispose();
}
