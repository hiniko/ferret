using System.Security.Cryptography;
using System.Text;

using Ferret.Core.Sql;

namespace Ferret.Core.Engine.Cursor;

public static class CursorFingerprint
{
    public static string Compute(
        string tableName,
        IReadOnlyList<SortClause> sort,
        IReadOnlyList<FilterClause> filter,
        IReadOnlyList<string> keyColumns,
        string? searchTerm = null)
    {
        var sb = new StringBuilder();
        sb.Append(tableName).Append('|');
        foreach (var s in sort)
        {
            sb.Append(s.Field).Append(':').Append((int)s.Direction).Append(',');
        }
        sb.Append('|');
        foreach (var f in filter)
        {
            sb.Append(f.Field).Append(':').Append((int)f.Operator).Append(':').Append(f.Value?.Length ?? -1).Append(':').Append(f.Value).Append(',');
        }
        sb.Append('|');
        foreach (var k in keyColumns)
        {
            sb.Append(k).Append(',');
        }
        if (!string.IsNullOrEmpty(searchTerm))
        {
            sb.Append('|').Append(searchTerm);
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// The engine's fingerprint: <see cref="Compute"/> over the entity's table and key, plus the declared
    /// <c>Nulls</c> of each nullable sort field (so a placement change invalidates cursors that would anchor into a
    /// different order). Sorts without nullable fields hash exactly as in 0.4.0.
    /// </summary>
    internal static string For(
        EntityMetadata meta, IReadOnlyList<SortClause> sort, IReadOnlyList<FilterClause> filter, string? searchTerm)
    {
        var nulls = string.Concat(sort
            .Where(s => meta.NullableSortable.ContainsKey(s.Field))
            .Select(s => $"|nulls:{s.Field}={(int)meta.NullableSortable[s.Field]}"));
        return Compute(meta.TableName + nulls, sort, filter, [.. meta.Key.Select(k => k.ColumnName)], searchTerm);
    }
}
