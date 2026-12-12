using System.Diagnostics;

namespace Ferret.Core.IntegrationTests.Fixtures;

/// <summary>
/// Collects the string tags (the command text among them) of every Npgsql command traced while
/// the capture is alive, limited to this capture's own trace: it starts a root activity, so
/// commands sent by tests running in parallel, which belong to other traces, are ignored.
/// </summary>
public sealed class NpgsqlCommandCapture : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly Activity _root;
    private readonly List<string> _texts = [];

    public NpgsqlCommandCapture()
    {
        _root = new Activity(nameof(NpgsqlCommandCapture)).SetIdFormat(ActivityIdFormat.W3C).Start();
        var traceId = _root.TraceId;
        _listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.TraceId != traceId) return;
                lock (_texts) _texts.AddRange(a.TagObjects.Select(t => t.Value).OfType<string>());
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<string> Texts
    {
        get { lock (_texts) return [.. _texts]; }
    }

    public void Dispose()
    {
        _listener.Dispose();
        _root.Stop();
    }
}
