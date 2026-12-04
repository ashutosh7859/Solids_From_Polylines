using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace SolidsFromPolylines
{
    internal static class AdaptiveSurfaceSolidBuilder
    {
        private const int DefaultMaximumDepth = 10;
        private const int DefaultMaximumVertices = 256;

        public static Solid3d Create(
            Polyline outer,
            IReadOnlyList<Polyline> holes,
            TinSurface surface,
            double height,
            double elevationTolerance,
            Vector3d coordinateOffset,
            int maximumVertices = DefaultMaximumVertices,
            int maximumDepth = DefaultMaximumDepth)
        {
            var outerRing = SampleRing(
                outer, surface, elevationTolerance, coordinateOffset,
                maximumVertices, maximumDepth);
            var holeRings = new List<List<SurfaceSample>>();
            foreach (Polyline hole in holes)
            {
                holeRings.Add(SampleRing(
                    hole, surface, elevationTolerance, coordinateOffset,
                    maximumVertices, maximumDepth));
            }

            var polygon = MergeHoles(outerRing, holeRings, elevationTolerance);
            List<Triangle> triangles = Triangulate(polygon, elevationTolerance);
            if (triangles.Count == 0)
            {
                throw new InvalidOperationException(
                    "The sampled marking boundary produced no triangles.");
            }

            var vertices = new Point3dCollection();
            int topOffset = polygon.Count;
            foreach (IndexedSample sample in polygon)
            {
                vertices.Add(new Point3d(
                    sample.Sample.X - coordinateOffset.X,
                    sample.Sample.Y - coordinateOffset.Y,
                    sample.Sample.Elevation - coordinateOffset.Z));
            }

            foreach (IndexedSample sample in polygon)
            {
                vertices.Add(new Point3d(
                    sample.Sample.X - coordinateOffset.X,
                    sample.Sample.Y - coordinateOffset.Y,
                    sample.Sample.Elevation + height - coordinateOffset.Z));
            }

            var faces = new Int32Collection();
            foreach (Triangle triangle in triangles)
            {
                AddFace(faces, triangle.Second, triangle.First, triangle.Third);
                AddFace(
                    faces,
                    topOffset + triangle.First,
                    topOffset + triangle.Second,
                    topOffset + triangle.Third);
            }

            AddBoundaryFaces(
                faces, polygon, outerRing, topOffset);
            for (int holeIndex = 0; holeIndex < holeRings.Count; holeIndex++)
            {
                AddBoundaryFaces(
                    faces, polygon, holeRings[holeIndex], topOffset);
            }

            using (var mesh = new SubDMesh())
            {
                mesh.SetSubDMesh(vertices, faces, 0);
                Solid3d solid = mesh.ConvertToSolid(
                    convertAsSmooth: false, optimize: true);
                if (solid == null)
                {
                    throw new InvalidOperationException(
                        "The sampled surface mesh could not be converted to a solid.");
                }

                solid.TransformBy(Matrix3d.Displacement(coordinateOffset));
                return solid;
            }
        }

        private static List<SurfaceSample> SampleRing(
            Polyline polyline,
            TinSurface surface,
            double tolerance,
            Vector3d coordinateOffset,
            int maximumVertices,
            int maximumDepth)
        {
            int segmentCount = polyline.Closed
                ? polyline.NumberOfVertices
                : polyline.NumberOfVertices - 1;
            if (segmentCount < 3)
            {
                throw new InvalidOperationException(
                    "A sampled marking boundary needs at least three segments.");
            }

            var result = new List<SurfaceSample>();
            Point3d firstPoint = polyline.GetPointAtParameter(0);
            result.Add(CreateSample(
                firstPoint, surface, coordinateOffset));
            for (int segment = 0; segment < segmentCount; segment++)
            {
                double startParameter = segment;
                double endParameter = segment + 1.0;
                Point3d start = polyline.GetPointAtParameter(startParameter);
                Point3d end = polyline.GetPointAtParameter(endParameter);
                SurfaceSample startSample = result[result.Count - 1];
                SurfaceSample endSample = CreateSample(
                    end, surface, coordinateOffset);
                AppendSegment(
                    polyline,
                    surface,
                    coordinateOffset,
                    startParameter,
                    endParameter,
                    start,
                    end,
                    startSample,
                    endSample,
                    tolerance,
                    maximumDepth,
                    maximumVertices,
                    result);
            }

            if (result.Count > 1 &&
                DistanceSquared(result[0], result[result.Count - 1]) <=
                    tolerance * tolerance)
            {
                result.RemoveAt(result.Count - 1);
            }

            if (result.Count < 3)
            {
                throw new InvalidOperationException(
                    "The sampled marking boundary is degenerate.");
            }

            return result;
        }

        private static void AppendSegment(
            Polyline polyline,
            TinSurface surface,
            Vector3d coordinateOffset,
            double startParameter,
            double endParameter,
            Point3d startPoint,
            Point3d endPoint,
            SurfaceSample startSample,
            SurfaceSample endSample,
            double tolerance,
            int depth,
            int maximumVertices,
            List<SurfaceSample> result)
        {
            double middleParameter = (startParameter + endParameter) / 2.0;
            Point3d middlePoint = polyline.GetPointAtParameter(middleParameter);
            SurfaceSample middleSample = CreateSample(
                middlePoint, surface, coordinateOffset);
            double interpolatedElevation =
                (startSample.Elevation + endSample.Elevation) / 2.0;
            Point2d chordMiddle = new Point2d(
                (startPoint.X + endPoint.X) / 2.0,
                (startPoint.Y + endPoint.Y) / 2.0);
            double surfaceError = Math.Abs(
                middleSample.Elevation - interpolatedElevation);
            double shapeError = middlePoint.DistanceTo(
                new Point3d(chordMiddle.X, chordMiddle.Y, middlePoint.Z));

            if (depth > 0 &&
                (surfaceError > tolerance || shapeError > tolerance))
            {
                AppendSegment(
                    polyline, surface, coordinateOffset,
                    startParameter, middleParameter,
                    startPoint, middlePoint,
                    startSample, middleSample,
                    tolerance, depth - 1, maximumVertices, result);
                AppendSegment(
                    polyline, surface, coordinateOffset,
                    middleParameter, endParameter,
                    middlePoint, endPoint,
                    middleSample, endSample,
                    tolerance, depth - 1, maximumVertices, result);
                return;
            }

            if (result.Count >= maximumVertices)
            {
                throw new InvalidOperationException(
                    $"The marking boundary needs more than {maximumVertices} " +
                    "surface samples to meet the elevation tolerance.");
            }

            result.Add(endSample);
        }

        private static SurfaceSample CreateSample(
            Point3d point,
            TinSurface surface,
            Vector3d coordinateOffset)
        {
            double elevation = surface.FindElevationAtXY(point.X, point.Y);
            if (!IsFinite(elevation))
            {
                throw new InvalidOperationException(
                    "The TIN returned a non-finite elevation.");
            }

            return new SurfaceSample(
                point.X - coordinateOffset.X,
                point.Y - coordinateOffset.Y,
                elevation);
        }

        private static List<IndexedSample> MergeHoles(
            List<SurfaceSample> outer,
            List<List<SurfaceSample>> holes,
            double tolerance)
        {
            var polygon = ToIndexedSamples(outer, 0);
            EnsureCounterClockwise(polygon);
            for (int holeIndex = 0; holeIndex < holes.Count; holeIndex++)
            {
                var hole = ToIndexedSamples(holes[holeIndex], holeIndex + 1);
                EnsureClockwise(hole);
                polygon = BridgeHole(polygon, hole, tolerance);
            }

            return polygon;
        }

        private static List<IndexedSample> BridgeHole(
            List<IndexedSample> polygon,
            List<IndexedSample> hole,
            double tolerance)
        {
            int holeIndex = 0;
            for (int index = 1; index < hole.Count; index++)
            {
                if (hole[index].Sample.X > hole[holeIndex].Sample.X ||
                    hole[index].Sample.X == hole[holeIndex].Sample.X &&
                    hole[index].Sample.Y < hole[holeIndex].Sample.Y)
                {
                    holeIndex = index;
                }
            }

            int polygonIndex = -1;
            double bestDistance = double.MaxValue;
            for (int index = 0; index < polygon.Count; index++)
            {
                double distance = DistanceSquared(
                    polygon[index].Sample, hole[holeIndex].Sample);
                if (distance < bestDistance && IsBridgeVisible(
                        polygon, hole, index, holeIndex, tolerance))
                {
                    polygonIndex = index;
                    bestDistance = distance;
                }
            }

            if (polygonIndex < 0)
            {
                throw new InvalidOperationException(
                    "Could not connect a nested boundary into the sampled mesh.");
            }

            var result = new List<IndexedSample>();
            for (int index = 0; index <= polygonIndex; index++)
            {
                result.Add(polygon[index]);
            }

            for (int offset = 0; offset <= hole.Count; offset++)
            {
                result.Add(hole[(holeIndex + offset) % hole.Count]);
            }

            for (int index = polygonIndex; index < polygon.Count; index++)
            {
                result.Add(polygon[index]);
            }

            EnsureCounterClockwise(result);
            return result;
        }

        private static bool IsBridgeVisible(
            List<IndexedSample> polygon,
            List<IndexedSample> hole,
            int polygonIndex,
            int holeIndex,
            double tolerance)
        {
            SurfaceSample start = polygon[polygonIndex].Sample;
            SurfaceSample end = hole[holeIndex].Sample;
            foreach (List<IndexedSample> ring in new[] { polygon, hole })
            {
                for (int index = 0; index < ring.Count; index++)
                {
                    SurfaceSample first = ring[index].Sample;
                    SurfaceSample second = ring[(index + 1) % ring.Count].Sample;
                    if (SharesEndpoint(start, end, first, second, tolerance))
                    {
                        continue;
                    }

                    if (SegmentsIntersect(start, end, first, second, tolerance))
                    {
                        return false;
                    }
                }
            }

            SurfaceSample middle = new SurfaceSample(
                (start.X + end.X) / 2.0,
                (start.Y + end.Y) / 2.0,
                0);
            return PointInPolygon(middle, polygon) &&
                   !PointInPolygon(middle, hole);
        }

        private static List<Triangle> Triangulate(
            List<IndexedSample> polygon,
            double tolerance)
        {
            var remaining = new List<int>();
            for (int index = 0; index < polygon.Count; index++)
            {
                remaining.Add(index);
            }

            var triangles = new List<Triangle>();
            int guard = polygon.Count * polygon.Count;
            while (remaining.Count > 3 && guard-- > 0)
            {
                bool clipped = false;
                for (int current = 0; current < remaining.Count; current++)
                {
                    int previous = remaining[
                        (current + remaining.Count - 1) % remaining.Count];
                    int next = remaining[(current + 1) % remaining.Count];
                    if (Cross(polygon[previous].Sample,
                              polygon[remaining[current]].Sample,
                              polygon[next].Sample) <= tolerance * tolerance ||
                        ContainsOtherPoint(
                            polygon, remaining, previous, remaining[current], next,
                            tolerance))
                    {
                        continue;
                    }

                    triangles.Add(new Triangle(previous, remaining[current], next));
                    remaining.RemoveAt(current);
                    clipped = true;
                    break;
                }

                if (!clipped)
                {
                    throw new InvalidOperationException(
                        "Could not triangulate the sampled marking boundary.");
                }
            }

            if (remaining.Count == 3)
            {
                triangles.Add(new Triangle(
                    remaining[0], remaining[1], remaining[2]));
            }

            return triangles;
        }

        private static bool ContainsOtherPoint(
            List<IndexedSample> polygon,
            List<int> remaining,
            int first,
            int middle,
            int last,
            double tolerance)
        {
            SurfaceSample a = polygon[first].Sample;
            SurfaceSample b = polygon[middle].Sample;
            SurfaceSample c = polygon[last].Sample;
            foreach (int index in remaining)
            {
                if (index == first || index == middle || index == last)
                {
                    continue;
                }

                if (PointInTriangle(
                        polygon[index].Sample, a, b, c, tolerance))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AddBoundaryFaces(
            Int32Collection faces,
            List<IndexedSample> polygon,
            List<SurfaceSample> ring,
            int topOffset)
        {
            for (int index = 0; index < ring.Count; index++)
            {
                int first = FindSampleIndex(polygon, ring[index]);
                int second = FindSampleIndex(
                    polygon, ring[(index + 1) % ring.Count]);
                AddFace(faces, first, second, topOffset + second, topOffset + first);
            }
        }

        private static int FindSampleIndex(
            List<IndexedSample> polygon,
            SurfaceSample sample)
        {
            for (int index = 0; index < polygon.Count; index++)
            {
                if (ReferenceEquals(polygon[index].Sample, sample))
                {
                    return index;
                }
            }

            throw new InvalidOperationException(
                "The sampled boundary topology is inconsistent.");
        }

        private static void AddFace(Int32Collection faces, params int[] indices)
        {
            faces.Add(indices.Length);
            foreach (int index in indices)
            {
                faces.Add(index);
            }
        }

        private static List<IndexedSample> ToIndexedSamples(
            List<SurfaceSample> samples,
            int ringIndex)
        {
            var result = new List<IndexedSample>(samples.Count);
            for (int index = 0; index < samples.Count; index++)
            {
                result.Add(new IndexedSample(samples[index], ringIndex, index));
            }

            return result;
        }

        private static void EnsureCounterClockwise(List<IndexedSample> polygon)
        {
            if (SignedArea(polygon) < 0)
            {
                polygon.Reverse();
            }
        }

        private static void EnsureClockwise(List<IndexedSample> polygon)
        {
            if (SignedArea(polygon) > 0)
            {
                polygon.Reverse();
            }
        }

        private static double SignedArea(List<IndexedSample> polygon)
        {
            double area = 0;
            for (int index = 0; index < polygon.Count; index++)
            {
                SurfaceSample first = polygon[index].Sample;
                SurfaceSample second = polygon[(index + 1) % polygon.Count].Sample;
                area += first.X * second.Y - second.X * first.Y;
            }

            return area / 2.0;
        }

        private static double Cross(
            SurfaceSample first,
            SurfaceSample second,
            SurfaceSample third)
        {
            return (second.X - first.X) * (third.Y - first.Y) -
                   (second.Y - first.Y) * (third.X - first.X);
        }

        private static bool PointInTriangle(
            SurfaceSample point,
            SurfaceSample first,
            SurfaceSample second,
            SurfaceSample third,
            double tolerance)
        {
            double firstCross = Cross(first, second, point);
            double secondCross = Cross(second, third, point);
            double thirdCross = Cross(third, first, point);
            return firstCross >= -tolerance &&
                   secondCross >= -tolerance &&
                   thirdCross >= -tolerance;
        }

        private static bool PointInPolygon(
            SurfaceSample point,
            List<IndexedSample> polygon)
        {
            bool inside = false;
            for (int index = 0, previous = polygon.Count - 1;
                 index < polygon.Count;
                 previous = index++)
            {
                SurfaceSample first = polygon[index].Sample;
                SurfaceSample second = polygon[previous].Sample;
                if ((first.Y > point.Y) != (second.Y > point.Y) &&
                    point.X < (second.X - first.X) *
                        (point.Y - first.Y) / (second.Y - first.Y) + first.X)
                {
                    inside = !inside;
                }
            }

            return inside;
        }

        private static bool SegmentsIntersect(
            SurfaceSample first,
            SurfaceSample second,
            SurfaceSample third,
            SurfaceSample fourth,
            double tolerance)
        {
            double a = Cross(first, second, third);
            double b = Cross(first, second, fourth);
            double c = Cross(third, fourth, first);
            double d = Cross(third, fourth, second);
            return ((a > tolerance && b < -tolerance) ||
                    (a < -tolerance && b > tolerance)) &&
                   ((c > tolerance && d < -tolerance) ||
                    (c < -tolerance && d > tolerance));
        }

        private static bool SharesEndpoint(
            SurfaceSample first,
            SurfaceSample second,
            SurfaceSample third,
            SurfaceSample fourth,
            double tolerance)
        {
            return (DistanceSquared(first, third) <= tolerance * tolerance ||
                    DistanceSquared(first, fourth) <= tolerance * tolerance ||
                    DistanceSquared(second, third) <= tolerance * tolerance ||
                    DistanceSquared(second, fourth) <= tolerance * tolerance);
        }

        private static double DistanceSquared(
            SurfaceSample first,
            SurfaceSample second)
        {
            double dx = first.X - second.X;
            double dy = first.Y - second.Y;
            return dx * dx + dy * dy;
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private sealed class IndexedSample
        {
            public IndexedSample(SurfaceSample sample, int ring, int index)
            {
                Sample = sample;
                Ring = ring;
                Index = index;
            }

            public SurfaceSample Sample { get; }
            public int Ring { get; }
            public int Index { get; }
        }

        private sealed class SurfaceSample
        {
            public SurfaceSample(double x, double y, double elevation)
            {
                X = x;
                Y = y;
                Elevation = elevation;
            }

            public double X { get; }
            public double Y { get; }
            public double Elevation { get; }
        }

        private sealed class Triangle
        {
            public Triangle(int first, int second, int third)
            {
                First = first;
                Second = second;
                Third = third;
            }

            public int First { get; }
            public int Second { get; }
            public int Third { get; }
        }
    }
}
