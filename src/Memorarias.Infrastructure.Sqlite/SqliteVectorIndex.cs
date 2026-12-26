using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Memorarias.Application.Abstractions;
using Memorarias.Domain.Pages;
using Memorarias.Domain.Scopes;

namespace Memorarias.Infrastructure.Sqlite;

/// <summary>
/// Vetores no próprio SQLite, comparados por força bruta em memória: para centenas de páginas (alguns milhares de trechos de 384 floats)
/// o custo é de milissegundos, e não há extensão nativa para instalar nem para empacotar em cada sistema.
/// </summary>
public sealed class SqliteVectorIndex(SqliteDatabase database) : IVectorIndex
{
    public Task<IReadOnlyList<PageToEmbed>> MissingAsync(string model, int limit, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.content_hash, p.title, p.body FROM pages p
            WHERE NOT EXISTS (SELECT 1 FROM page_vectors v WHERE v.content_hash = p.content_hash AND v.model = $model)
            GROUP BY p.content_hash
            ORDER BY MIN(p.id)
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$limit", limit);

        var pages = new List<PageToEmbed>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) pages.Add(new PageToEmbed(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return Task.FromResult<IReadOnlyList<PageToEmbed>>(pages);
    }

    public Task StoreAsync(string model, string contentHash, IReadOnlyList<float[]> chunks, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM page_vectors WHERE content_hash = $hash AND model = $model";
                clear.Parameters.AddWithValue("$hash", contentHash);
                clear.Parameters.AddWithValue("$model", model);
                clear.ExecuteNonQuery();
            }

            for (var i = 0; i < chunks.Count; i++)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO page_vectors (content_hash, model, chunk, dims, vector) VALUES ($hash, $model, $chunk, $dims, $vector)";
                insert.Parameters.AddWithValue("$hash", contentHash);
                insert.Parameters.AddWithValue("$model", model);
                insert.Parameters.AddWithValue("$chunk", i);
                insert.Parameters.AddWithValue("$dims", chunks[i].Length);
                insert.Parameters.AddWithValue("$vector", MemoryMarshal.AsBytes(chunks[i].AsSpan()).ToArray());
                insert.ExecuteNonQuery();
            }
            return 0;
        }, ct);

    public Task<VectorRanking> NearestAsync(Scope scope, string model, float[] query, int limit, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.path, p.title, v.dims, v.vector
            FROM pages p JOIN page_vectors v ON v.content_hash = p.content_hash AND v.model = $model
            WHERE p.workspace = $w AND p.category = $c AND p.project = $p
            """;
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$w", scope.Workspace);
        command.Parameters.AddWithValue("$c", scope.Category.DirectoryName());
        command.Parameters.AddWithValue("$p", scope.Project);

        var best = new Dictionary<string, (string Title, double Score)>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.GetInt32(2) != query.Length)
                throw new InvalidOperationException($"os vetores guardados têm {reader.GetInt32(2)} dimensões e a consulta tem {query.Length}; rode a sincronização de novo.");

            var score = Dot(query, MemoryMarshal.Cast<byte, float>((byte[])reader.GetValue(3)));
            var path = reader.GetString(0);
            if (!best.TryGetValue(path, out var current) || score > current.Score) best[path] = (reader.GetString(1), score);
        }

        if (best.Count == 0) return Task.FromResult(VectorRanking.Empty);

        var scores = best.Values.Select(item => item.Score).ToArray();
        var mean = scores.Average();
        var deviation = Math.Sqrt(scores.Sum(score => (score - mean) * (score - mean)) / scores.Length);
        var hits = best
            .OrderByDescending(item => item.Value.Score)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(item => new VectorHit(PagePath.Parse(item.Key), item.Value.Title, item.Value.Score))
            .ToList();
        return Task.FromResult(new VectorRanking(hits, scores.Length, mean, deviation));
    }

    public Task<int> PruneAsync(string model, CancellationToken ct) =>
        database.WriteAsync((connection, transaction) =>
        {
            using (var count = connection.CreateCommand())
            {
                count.Transaction = transaction;
                count.CommandText = "SELECT COUNT(*) FROM pages";
                if (Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return 0; // índice vazio: provavelmente no meio de um reindex
            }

            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM page_vectors WHERE model <> $model OR content_hash NOT IN (SELECT content_hash FROM pages)";
            delete.Parameters.AddWithValue("$model", model);
            return delete.ExecuteNonQuery();
        }, ct);

    public Task<VectorStats> StatsAsync(string model, CancellationToken ct)
    {
        using var connection = database.OpenReader();
        return Task.FromResult(new VectorStats(
            Scalar(connection, "SELECT COUNT(*) FROM pages", model),
            Scalar(connection, "SELECT COUNT(*) FROM pages p WHERE EXISTS (SELECT 1 FROM page_vectors v WHERE v.content_hash = p.content_hash AND v.model = $model)", model),
            Scalar(connection, "SELECT COUNT(*) FROM page_vectors WHERE model = $model", model)));
    }

    private static int Scalar(Microsoft.Data.Sqlite.SqliteConnection connection, string sql, string model)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$model", model);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Produto escalar com SIMD. Com vetores de norma 1 é o cosseno.</summary>
    internal static double Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var length = Math.Min(a.Length, b.Length);
        var sum = Vector<float>.Zero;
        var i = 0;
        for (; i <= length - Vector<float>.Count; i += Vector<float>.Count)
            sum += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
        var total = Vector.Sum(sum);
        for (; i < length; i++) total += a[i] * b[i];
        return total;
    }
}
