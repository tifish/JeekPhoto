using System.Numerics.Tensors;
using JeekPhoto.Core.People;

namespace JeekPhoto.Tests;

public class FaceClusteringTests
{
    private const int Dimensions = 64;

    [Fact]
    public void Groups_faces_of_the_same_person_and_leaves_strangers_alone()
    {
        var random = new Random(7);
        var people = Enumerable.Range(0, 3).Select(_ => RandomUnit(random)).ToArray();
        var faces = new List<float[]>();
        var truth = new List<int>();
        for (var p = 0; p < people.Length; p++)
        {
            for (var k = 0; k < 6; k++)
            {
                faces.Add(Near(people[p], random, 0.3f));
                truth.Add(p);
            }
        }

        // Two strangers seen once each.
        faces.Add(RandomUnit(random));
        truth.Add(-1);
        faces.Add(RandomUnit(random));
        truth.Add(-1);

        var labels = FaceClustering.Cluster(faces.SelectMany(f => f).ToArray(), faces.Count, Dimensions, 2, CancellationToken.None);

        for (var i = 0; i < faces.Count; i++)
        {
            if (truth[i] < 0)
                Assert.Equal(-1, labels[i]);
            else
                Assert.Equal(truth.IndexOf(truth[i]), labels[i]);
        }
    }

    [Fact]
    public void Needs_three_similar_faces_to_start_a_group()
    {
        var random = new Random(3);
        var person = RandomUnit(random);
        var faces = new[] { Near(person, random, 0.2f), Near(person, random, 0.2f) };
        var labels = FaceClustering.Cluster(faces.SelectMany(f => f).ToArray(), 2, Dimensions, 1, CancellationToken.None);
        Assert.All(labels, label => Assert.Equal(-1, label));
    }

    [Theory]
    [InlineData(0.1f, 0.1f, 0.2f, 0.2f, 1f)]
    [InlineData(0.2f, 0.1f, 0.2f, 0.2f, 1f / 3)]
    [InlineData(0.5f, 0.5f, 0.1f, 0.1f, 0f)]
    public void Measures_box_overlap(float x, float y, float w, float h, float expected) =>
        Assert.Equal(expected, new FaceRef("a.jpg", 0.1f, 0.1f, 0.2f, 0.2f).Iou(x, y, w, h), 3);

    private static float[] RandomUnit(Random random)
    {
        var v = Enumerable.Range(0, Dimensions).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        TensorPrimitives.Divide(v, TensorPrimitives.Norm(v), v);
        return v;
    }

    private static float[] Near(float[] center, Random random, float noise)
    {
        var offset = RandomUnit(random);
        var v = center.Zip(offset, (c, o) => c + o * noise).ToArray();
        TensorPrimitives.Divide(v, TensorPrimitives.Norm(v), v);
        return v;
    }
}
