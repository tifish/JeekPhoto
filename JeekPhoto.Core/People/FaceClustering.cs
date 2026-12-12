using System.Collections.Concurrent;
using System.Numerics.Tensors;

namespace JeekPhoto.Core.People;

/// <summary>
/// DBSCAN over normalized face vectors. Two faces are neighbors at cosine similarity ≥
/// <see cref="Threshold"/>; a face with at least <see cref="MinPoints"/> neighbors (itself
/// included) is a core; connected cores form a group, and every other face joins the group of
/// its most similar core neighbor, if it has one. 0.5 chains different people into one huge group
/// on this library; 0.6 keeps people apart (see the design document).
/// </summary>
public static class FaceClustering
{
    public const float Threshold = 0.6f;
    public const int MinPoints = 3;
    private const int TileSize = 64;

    /// <summary>
    /// The group of each face as the index of the group's first face, or -1 for faces in no group.
    /// <paramref name="matrix"/> holds <paramref name="count"/> rows of <paramref name="dimensions"/> floats.
    /// Two cache-blocked passes over pairs keep active tiles resident in L2/L3 cache.
    /// </summary>
    public static int[] Cluster(float[] matrix, int count, int dimensions, int parallelism, CancellationToken cancellationToken, Action? checkpoint = null)
    {
        if (count == 0)
            return [];

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = cancellationToken };
        var core = new bool[count];
        var tileCount = (count + TileSize - 1) / TileSize;

        // Pass 1: find core points using row/column cache blocking so each j-row serves up to TileSize i-rows.
        Parallel.For(0, tileCount, options, tile =>
        {
            var iStart = tile * TileSize;
            var iEnd = Math.Min(count, iStart + TileSize);
            var len = iEnd - iStart;
            Span<int> neighbors = stackalloc int[len];
            var remaining = len;

            for (var jBlock = 0; jBlock < count && remaining > 0; jBlock += TileSize)
            {
                checkpoint?.Invoke();
                var jEnd = Math.Min(count, jBlock + TileSize);
                for (var j = jBlock; j < jEnd && remaining > 0; j++)
                {
                    var col = matrix.AsSpan(j * dimensions, dimensions);
                    for (var k = 0; k < len; k++)
                    {
                        if (neighbors[k] >= MinPoints)
                            continue;
                        if (TensorPrimitives.Dot(matrix.AsSpan((iStart + k) * dimensions, dimensions), col) >= Threshold)
                        {
                            if (++neighbors[k] >= MinPoints)
                                remaining--;
                        }
                    }
                }
            }

            for (var k = 0; k < len; k++)
                core[iStart + k] = neighbors[k] >= MinPoints;
        });

        // Pack core rows contiguously so Pass 2 only touches core vectors with sequential memory access.
        var coreCount = 0;
        for (var i = 0; i < count; i++)
        {
            if (core[i])
                coreCount++;
        }

        if (coreCount == 0)
        {
            var empty = new int[count];
            Array.Fill(empty, -1);
            return empty;
        }

        var coreIndices = new int[coreCount];
        var coreMatrix = new float[coreCount * dimensions];
        var packed = 0;
        for (var i = 0; i < count; i++)
        {
            if (!core[i])
                continue;
            coreIndices[packed] = i;
            matrix.AsSpan(i * dimensions, dimensions).CopyTo(coreMatrix.AsSpan(packed * dimensions, dimensions));
            packed++;
        }

        var bestCore = new int[count];
        Array.Fill(bestCore, -1);
        var links = new ConcurrentBag<(int, int)[]>();

        // Pass 2: connect core points and assign border points to their most similar core neighbor.
        Parallel.For(0, tileCount, options, tile =>
        {
            var iStart = tile * TileSize;
            var iEnd = Math.Min(count, iStart + TileSize);
            var len = iEnd - iStart;
            Span<float> best = stackalloc float[len];
            best.Fill(Threshold);
            var local = new List<(int, int)>();

            for (var cBlock = 0; cBlock < coreCount; cBlock += TileSize)
            {
                checkpoint?.Invoke();
                var cEnd = Math.Min(coreCount, cBlock + TileSize);
                for (var c = cBlock; c < cEnd; c++)
                {
                    var j = coreIndices[c];
                    var col = coreMatrix.AsSpan(c * dimensions, dimensions);
                    for (var k = 0; k < len; k++)
                    {
                        var i = iStart + k;
                        if (j == i || (core[i] && j < i))
                            continue;
                        var similarity = TensorPrimitives.Dot(matrix.AsSpan(i * dimensions, dimensions), col);
                        if (similarity < Threshold)
                            continue;
                        if (core[i])
                            local.Add((i, j));
                        else if (similarity >= best[k])
                        {
                            best[k] = similarity;
                            bestCore[i] = j;
                        }
                    }
                }
            }

            if (local.Count > 0)
                links.Add(local.ToArray());
        });

        var parent = Enumerable.Range(0, count).ToArray();
        foreach (var chunk in links)
        {
            foreach (var (a, b) in chunk)
                parent[Find(parent, a)] = Find(parent, b);
        }

        // Name every group after its first face, so a group keeps its name while it keeps that face.
        var first = new Dictionary<int, int>();
        var labels = new int[count];
        for (var i = 0; i < count; i++)
        {
            if (!core[i])
                continue;
            var root = Find(parent, i);
            if (!first.TryGetValue(root, out var label))
                first[root] = label = i;
            labels[i] = label;
        }

        for (var i = 0; i < count; i++)
        {
            if (!core[i])
                labels[i] = bestCore[i] >= 0 ? labels[bestCore[i]] : -1;
        }

        return labels;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x)
            x = parent[x] = parent[parent[x]];
        return x;
    }
}
