using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Soup = BasisFarLodGenerator.SnapshotSoup;

public class BasisFarLodGenerationTests
{
    // Each right-angle pair shares two vertices until the chart unwrapper splits the seam.
    private static Soup CreateFoldedPairs(int count, out List<byte> hidden)
    {
        Soup soup = new Soup();
        hidden = new List<byte>();
        for (int i = 0; i < count; i++)
        {
            Vector3 origin = new Vector3(i % 60, i / 60, 0) * 2;
            int start = soup.Positions.Count;
            soup.Positions.Add(origin);
            soup.Positions.Add(origin + Vector3.right);
            soup.Positions.Add(origin + Vector3.up);
            soup.Positions.Add(origin + Vector3.forward);
            soup.Indices.AddRange(new[] { start, start + 1, start + 2, start + 1, start, start + 3 });
            for (int j = start; j < start + 4; j++)
            {
                soup.BoneA.Add((byte)(j % 13));
                soup.BoneB.Add((byte)(j % 7));
                soup.WeightA.Add((byte)(j % 255));
                hidden.Add((byte)(j % 2));
            }
        }
        return soup;
    }

    [TestCase(100, 200, 1)]     // Fits on the first attempt.
    [TestCase(2800, 5400, 2)]   // Skip a budget that would produce the same mesh.
    [TestCase(2900, 5400, 3)]   // First collapse is needed only after the initial unwrap.
    [TestCase(3000, 5400, 3)]   // Resume an existing collapse through multiple retries.
    public void Unwrap_StopsAtFirstFittingBudgetAndPreservesAttributes(int pairs, int expectedTriangles, int attempts)
    {
        Soup soup = CreateFoldedPairs(pairs, out List<byte> hidden);
        Assert.Less(soup.Positions.Count, BasisFarLodPayload.MaxVertices);
        Mesh mesh = new Mesh();
        var previousReport = BasisFarLodGenerator.ActiveReport;
        try
        {
            var report = new BasisFarLodGenerator.GenerationReport();
            BasisFarLodGenerator.ActiveReport = report;
            MethodInfo fit = typeof(BasisFarLodGenerator).GetMethod("TryBuildFittingMesh", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsTrue((bool)fit.Invoke(null, new object[] { mesh, soup, hidden, 5800 }));
            Assert.AreEqual(attempts * 2, report.Entries.Count, "Each attempt should simplify and unwrap once.");
            Assert.AreEqual(expectedTriangles, mesh.GetIndexCount(0) / 3);
            Assert.AreEqual(expectedTriangles * 3, mesh.vertexCount);
            Assert.LessOrEqual(mesh.vertexCount, BasisFarLodPayload.MaxVertices);

            Soup direct = CreateFoldedPairs(pairs, out List<byte> directHidden);
            BasisFarLodMeshSimplifier.Simplify(direct.Positions, direct.BoneA, direct.BoneB, direct.WeightA,
                directHidden, direct.Indices, expectedTriangles);
            CollectionAssert.AreEqual(direct.Positions, soup.Positions);
            CollectionAssert.AreEqual(direct.Indices, soup.Indices);
            CollectionAssert.AreEqual(direct.BoneA, soup.BoneA);
            CollectionAssert.AreEqual(direct.BoneB, soup.BoneB);
            CollectionAssert.AreEqual(direct.WeightA, soup.WeightA);
            CollectionAssert.AreEqual(directHidden, hidden);
        }
        finally
        {
            BasisFarLodGenerator.ActiveReport = previousReport;
            Object.DestroyImmediate(mesh);
        }
    }
}
