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

    /// <summary>
    /// The group of each face as the index of the group's first face, or -1 for faces in no group.
    /// <paramref name="matrix"/> holds <paramref name="count"/> rows of <paramref name="dimensions"/> floats.
    /// Two passes over all pairs: about 100 seconds for 72,000 faces on 24 threads.
    /// </summary>
    public static int[] Cluster(float[] matrix, int count, int dimensions, int parallelism, CancellationToken cancellationToken, Action? checkpoint = null)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = cancellationToken };
        var core = new bool[count];
        Parallel.For(0, count, options, i =>
        {
            checkpoint?.Invoke();
            var row = matrix.AsSpan(i * dimensions, dimensions);
            var neighbors = 0;
            for (var j = 0; j < count && neighbors < MinPoints; j++)
            {
                if (TensorPrimitives.Dot(row, matrix.AsSpan(j * dimensions, dimensions)) >= Threshold)
                    neighbors++;
            }

            core[i] = neighbors >= MinPoints;
        });

        var bestCore = new int[count];
        Array.Fill(bestCore, -1);
        var links = new ConcurrentBag<(int, int)[]>();
        Parallel.For(0, count, options, i =>
        {
            checkpoint?.Invoke();
            var row = matrix.AsSpan(i * dimensions, dimensions);
            var local = new List<(int, int)>();
            var best = Threshold;
            for (var j = 0; j < count; j++)
            {
                if (j == i || !core[j] || (core[i] && j < i))
                    continue;
                var similarity = TensorPrimitives.Dot(row, matrix.AsSpan(j * dimensions, dimensions));
                if (similarity < Threshold)
                    continue;
                if (core[i])
                    local.Add((i, j));
                else if (similarity >= best)
                {
                    best = similarity;
                    bestCore[i] = j;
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
