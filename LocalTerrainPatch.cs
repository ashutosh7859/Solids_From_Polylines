using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using Surface = Autodesk.Civil.DatabaseServices.TinSurface;

namespace SolidsFromPolylines
{
    internal static partial class MarkingSolidEngine
    {
        // One adjacency walk per marking. Vertices are kept in marking-local XY for ACIS;
        // a second, rotated XY frame bounds the walk tightly on long diagonal stripes.
        private sealed class LocalTerrainPatch
        {
            private readonly Point3d origin;
            private readonly double ux, uy, minU, maxU, binWidth;
            private readonly double[] minV, maxV;
            private readonly List<P3> vertices = new();
            private readonly List<P3> rotated = new();
            private readonly List<(int A, int B, int C)> faces = new();
            private bool coversWindow = true;

            private LocalTerrainPatch(P3[] outline, Point3d origin, double oneMm)
            {
                this.origin = origin;
                P3 far = outline.MaxBy(p => Dist2(outline[0], p));
                double length = Dist(outline[0], far);
                ux = (far.X - outline[0].X) / length;
                uy = (far.Y - outline[0].Y) / length;
                var ring = outline.Select(p => Rotate(p.X - origin.X, p.Y - origin.Y, 0)).ToArray();
                // Cover the outline with short rectangles oriented along the marking. One large
                // bounding box can contain most of a junction for a single curved stripe.
                double pad = 2 * oneMm;
                minU = ring.Min(p => p.X) - pad;
                maxU = ring.Max(p => p.X) + pad;
                int count = (int)Math.Clamp(Math.Ceiling((maxU - minU) / (GradeStepMm * oneMm)), 1, 256);
                binWidth = (maxU - minU) / count;
                minV = new double[count];
                maxV = new double[count];
                Array.Fill(minV, double.PositiveInfinity);
                Array.Fill(maxV, double.NegativeInfinity);
                P3 a = ring[^1];
                foreach (P3 b in ring)
                {
                    int last = Bin(Math.Max(a.X, b.X) + pad);
                    for (int i = Bin(Math.Min(a.X, b.X) - pad); i <= last; i++)
                    {
                        double low = Math.Min(a.Y, b.Y), high = Math.Max(a.Y, b.Y);
                        if (a.X != b.X)
                        {
                            double At(double u) => a.Y + (b.Y - a.Y) * Math.Clamp((u - a.X) / (b.X - a.X), 0, 1);
                            double v0 = At(Start(i) - pad), v1 = At(Start(i + 1) + pad);
                            low = Math.Min(v0, v1); high = Math.Max(v0, v1);
                        }
                        minV[i] = Math.Min(minV[i], low - pad);
                        maxV[i] = Math.Max(maxV[i], high + pad);
                    }
                    a = b;
                }
            }

            private int Bin(double u) => (int)Math.Clamp((u - minU) / binWidth, 0, minV.Length - 1);
            private double Start(int bin) => bin == minV.Length ? maxU : minU + bin * binWidth;

            private P3 Rotate(double x, double y, double z) =>
                new P3(ux * x + uy * y, ux * y - uy * x, z);

            internal static LocalTerrainPatch TryRead(Surface surface, P3[] outline, Point3d origin, double oneMm)
            {
                var patch = new LocalTerrainPatch(outline, origin, oneMm);
                var ids = new Dictionary<(double, double, double), int>();
                var seen = new HashSet<(int, int, int)>();
                var exploredEdges = new HashSet<(int, int)>();
                var pending = new Stack<TinSurfaceTriangle>();

                int Index(TinSurfaceVertex vertex)
                {
                    using (vertex)
                    {
                        Point3d point = vertex.Location;
                        var key = (point.X, point.Y, point.Z);
                        if (ids.TryGetValue(key, out int id)) return id;
                        id = ids.Count;
                        ids.Add(key, id);
                        var local = new P3(point.X - origin.X, point.Y - origin.Y, point.Z);
                        patch.vertices.Add(local);
                        patch.rotated.Add(patch.Rotate(local.X, local.Y, local.Z));
                        return id;
                    }
                }

                void Queue(TinSurfaceTriangle tri)
                {
                    if (tri != null && tri.IsVisible)
                        pending.Push(tri);
                    else
                    {
                        tri?.Dispose();
                        patch.coversWindow = false;
                    }
                }

                void VisitEdge(int a, int b, TinSurfaceTriangle triangle, int edgeNumber)
                {
                    var key = a < b ? (a, b) : (b, a);
                    if (!exploredEdges.Add(key) || !patch.CrossesWindow(patch.rotated[a], patch.rotated[b]))
                        return;
                    using var edge = edgeNumber switch { 1 => triangle.Edge1, 2 => triangle.Edge2, _ => triangle.Edge3 };
                    // Visit both sides; identity comes from exact vertex keys, not managed-wrapper equality.
                    Queue(edge.Triangle1);
                    Queue(edge.Triangle2);
                }

                try
                {
                    Queue(surface.FindTriangleAtXY(origin.X, origin.Y));
                    while (pending.Count > 0)
                    {
                        using var tri = pending.Pop();
                        int a = Index(tri.Vertex1), b = Index(tri.Vertex2), c = Index(tri.Vertex3);
                        int i = a, j = b, k = c;
                        if (i > j) (i, j) = (j, i);
                        if (j > k) (j, k) = (k, j);
                        if (i > j) (i, j) = (j, i);
                        if (!seen.Add((i, j, k))) continue;
                        bool ccw = Cross2(patch.vertices[a], patch.vertices[b], patch.vertices[c]) > 0;
                        patch.faces.Add(ccw ? (a, b, c) : (a, c, b));
                        VisitEdge(a, b, tri, 1);
                        VisitEdge(b, c, tri, 2);
                        VisitEdge(c, a, tri, 3);
                    }
                }
                catch (Exception e) when (IsTerrainRangeError(e) ||
                    e is Autodesk.AutoCAD.Runtime.Exception || e is ArgumentException)
                {
                    return null; // A native terrain extraction can still succeed at a boundary vertex.
                }
                finally
                {
                    while (pending.Count > 0) pending.Pop().Dispose();
                }
                return patch;
            }

            private bool CrossesWindow(P3 a, P3 b)
            {
                static bool Clip(double start, double end, double min, double max, ref double enter, ref double leave)
                {
                    if (start == end) return start >= min && start <= max;
                    double t0 = (min - start) / (end - start), t1 = (max - start) / (end - start);
                    enter = Math.Max(enter, Math.Min(t0, t1));
                    leave = Math.Min(leave, Math.Max(t0, t1));
                    return enter <= leave;
                }
                int last = Bin(Math.Max(a.X, b.X));
                for (int i = Bin(Math.Min(a.X, b.X)); i <= last; i++)
                {
                    double enter = 0, leave = 1;
                    if (Clip(a.X, b.X, Start(i), Start(i + 1), ref enter, ref leave) &&
                        Clip(a.Y, b.Y, minV[i], maxV[i], ref enter, ref leave))
                        return true;
                }
                return false;
            }

            internal bool TryLift(ref double z, double dx, double dy, double oneMm)
            {
                if (!coversWindow || faces.Count == 0)
                    return false;

                // Clip only for the clearance calculation. A linear residual on a clipped triangle
                // reaches its maximum at a clipped vertex, including previously unsampled ridges.
                Span<P3> first = stackalloc P3[8];
                Span<P3> second = stackalloc P3[8];
                double rise = 0;
                double du = dx * ux + dy * uy, dv = dy * ux - dx * uy;
                foreach (var face in faces)
                {
                    P3 a = rotated[face.A], b = rotated[face.B], c = rotated[face.C];
                    int last = Bin(Math.Max(a.X, Math.Max(b.X, c.X)));
                    for (int i = Bin(Math.Min(a.X, Math.Min(b.X, c.X))); i <= last; i++)
                    {
                        first[0] = a; first[1] = b; first[2] = c;
                        int n = ClipAxis(first[..3], second, true, Start(i), true);
                        n = ClipAxis(second[..n], first, true, Start(i + 1), false);
                        n = ClipAxis(first[..n], second, false, minV[i], true);
                        n = ClipAxis(second[..n], first, false, maxV[i], false);
                        foreach (P3 p in first[..n])
                        {
                            double residual = (p.Z - z) - du * p.X - dv * p.Y;
                            if (!IsFinite(residual) || Math.Abs(residual) > GradeToleranceMm * oneMm)
                                return false;
                            rise = Math.Max(rise, residual);
                        }
                    }
                }
                z += rise + oneMm;
                return true;
            }

            internal bool TrySeedGrade(double oneMm, out double z, out double dx, out double dy)
            {
                z = dx = dy = 0;
                if (!coversWindow || faces.Count == 0) return false;
                var seed = faces[0];
                P3 a = vertices[seed.A], b = vertices[seed.B], c = vertices[seed.C];
                double det = Cross2(a, b, c);
                if (det == 0) return false;
                dx = ((b.Z - a.Z) * (c.Y - a.Y) - (c.Z - a.Z) * (b.Y - a.Y)) / det;
                dy = ((b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z)) / det;
                z = a.Z - dx * a.X - dy * a.Y;
                // On steady grades the first facet already supplies a suitable plane. Accept
                // only after checking the entire covered band; no boundary elevation queries.
                return TryLift(ref z, dx, dy, oneMm);
            }

            private static int ClipAxis(ReadOnlySpan<P3> input, Span<P3> output, bool xAxis,
                double limit, bool keepAbove)
            {
                if (input.IsEmpty) return 0;
                P3 a = input[^1];
                double da = (xAxis ? a.X : a.Y) - limit;
                int count = 0;
                foreach (P3 b in input)
                {
                    double db = (xAxis ? b.X : b.Y) - limit;
                    if ((da < 0 && db > 0) || (da > 0 && db < 0))
                    {
                        double t = da / (da - db);
                        output[count++] = new P3(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y),
                            a.Z + t * (b.Z - a.Z));
                    }
                    if (keepAbove ? db >= 0 : db <= 0) output[count++] = b;
                    a = b;
                    da = db;
                }
                return count;
            }

            internal Solid3d Clip(Region profile, double thickness, double oneMm)
            {
                if (faces.Count == 0) throw new InvalidOperationException("No visible terrain at the footprint.");
                double minZ = vertices.Min(v => v.Z), maxZ = vertices.Max(v => v.Z);
                // Work near local Z=0, intersect once with the original profile (including its holes
                // and arcs), then position the result. Only exterior edges need vertical side faces.
                P3[] points = vertices.Select(v => new P3(v.X, v.Y, v.Z - minZ)).ToArray();
                int n = points.Length;
                var shell = new List<int[]>(2 * faces.Count);
                var boundary = new HashSet<(int Start, int End)>();
                void Edge(int a, int b)
                {
                    if (!boundary.Remove((b, a))) boundary.Add((a, b));
                }
                double area = 0;
                foreach (var (a, b, c) in faces)
                {
                    area += Cross2(points[a], points[b], points[c]) / 2;
                    shell.Add(new[] { a + n, b + n, c + n });
                    shell.Add(new[] { c, b, a });
                    Edge(a, b); Edge(b, c); Edge(c, a);
                }
                foreach (var (a, b) in boundary)
                    shell.Add(new[] { a, b, b + n, a + n });

                using Solid3d terrain = ConvertClosedMesh(points, shell, area, thickness, new Vector3d());
                double bottom = Math.Min(0, thickness) - oneMm;
                var solid = ExtrudeProfile(profile, bottom, maxZ - minZ + Math.Abs(thickness) + 2 * oneMm);
                try
                {
                    solid.BooleanOperation(BooleanOperationType.BoolIntersect, terrain);
                    CheckVolume(solid, profile.Area * Math.Abs(thickness));
                    solid.TransformBy(Matrix3d.Displacement(new Vector3d(origin.X, origin.Y,
                        minZ + (thickness > 0 ? oneMm : 0))));
                    return solid;
                }
                catch
                {
                    solid.Dispose();
                    throw;
                }
            }
        }
    }
}
