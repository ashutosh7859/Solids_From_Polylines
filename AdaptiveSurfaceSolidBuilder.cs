using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace SolidsFromPolylines
{
    internal static class AdaptiveSurfaceSolidBuilder
    {
        private const int MaximumSubdivisionDepth = 16;
        private const int ExtraSamplesPerRing = 4096;
        private const double TopologyTolerance = 1e-9;

        public static Solid3d Create(
            Polyline outer,
            IReadOnlyList<Polyline> holes,
            TinSurface surface,
            double height,
            double shapeTolerance,
            double elevationTolerance)
        {
            Point3d origin = outer.GetPointAtParameter(0);
            var xyOffset = new Vector3d(origin.X, origin.Y, 0);
            List<SurfaceSample> outerRing = SampleRing(
                outer, surface, shapeTolerance, elevationTolerance, xyOffset);
            var holeRings = new List<List<SurfaceSample>>();
            foreach (Polyline hole in holes)
            {
                List<SurfaceSample> ring = SampleRing(
                    hole, surface, shapeTolerance, elevationTolerance, xyOffset);
                if (SignedArea(ring) > 0)
                {
                    ring.Reverse();
                }

                holeRings.Add(ring);
            }

            if (SignedArea(outerRing) < 0)
            {
                outerRing.Reverse();
            }

            List<SurfaceSample> polygon = MergeHoles(outerRing, holeRings, TopologyTolerance);
            List<Triangle> triangles = Triangulate(polygon, TopologyTolerance);

            // Bridges repeat their endpoints in the clipping walk. Both copies
            // must share mesh indices so the solid caps have no open seams.
            var samples = new List<SurfaceSample>();
            var meshIndices = new Dictionary<SurfaceSample, int>();
            foreach (SurfaceSample sample in polygon)
            {
                if (meshIndices.TryAdd(sample, samples.Count))
                {
                    samples.Add(sample);
                }
            }

            double elevationOrigin = outerRing[0].Elevation;
            var vertices = new Point3dCollection();
            int topOffset = samples.Count;
            foreach (SurfaceSample sample in samples)
            {
                vertices.Add(new Point3d(sample.X, sample.Y,
                    sample.Elevation - elevationOrigin + Math.Min(0, height)));
            }

            foreach (SurfaceSample sample in samples)
            {
                vertices.Add(new Point3d(sample.X, sample.Y,
                    sample.Elevation - elevationOrigin + Math.Max(0, height)));
            }

            var faces = new Int32Collection();
            foreach (Triangle triangle in triangles)
            {
                int first = meshIndices[polygon[triangle.First]];
                int second = meshIndices[polygon[triangle.Second]];
                int third = meshIndices[polygon[triangle.Third]];
                AddFace(faces, second, first, third);
                AddFace(faces, topOffset + first, topOffset + second, topOffset + third);
            }

            AddBoundaryFaces(faces, meshIndices, outerRing, topOffset);
            foreach (List<SurfaceSample> ring in holeRings)
            {
                AddBoundaryFaces(faces, meshIndices, ring, topOffset);
            }

            using (var mesh = new SubDMesh())
            {
                mesh.SetSubDMesh(vertices, faces, 0);
                Solid3d solid;
                try
                {
                    solid = mesh.ConvertToSolid(convertAsSmooth: false, optimize: true);
                }
                catch (Autodesk.AutoCAD.Runtime.Exception exception)
                    when (exception.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.AmbiguousInput)
                {
                    // Preserve facets when the modeler cannot optimize the mesh.
                    try
                    {
                        solid = mesh.ConvertToSolid(convertAsSmooth: false, optimize: false);
                    }
                    catch (Autodesk.AutoCAD.Runtime.Exception retryException)
                    {
                        try
                        {
                            solid = ExtrudeCapTriangles(polygon, triangles, elevationOrigin, height);
                        }
                        catch (System.Exception extrusionError)
                        {
                            throw new InvalidOperationException(
                                $"Mesh conversion: {retryException.Message} ({samples.Count} samples); " +
                                $"triangle extrusion: {extrusionError.Message}", extrusionError);
                        }
                    }
                }
                if (solid == null)
                {
                    throw new InvalidOperationException(
                        "The sampled surface mesh could not be converted to a solid.");
                }

                try
                {
                    solid.TransformBy(Matrix3d.Displacement(
                        new Vector3d(origin.X, origin.Y, elevationOrigin)));
                    return solid;
                }
                catch
                {
                    solid.Dispose();
                    throw;
                }
            }
        }

        private static Solid3d ExtrudeCapTriangles(
            List<SurfaceSample> polygon, List<Triangle> triangles, double elevationOrigin, double height)
        {
            Solid3d result = null;
            double expectedVolume = 0;
            try
            {
                using var options = new SweepOptions();
                // Reverse ear-clipping order: each added prism shares a side
                // with the body already assembled, even for concave outlines.
                for (int index = triangles.Count - 1; index >= 0; index--)
                {
                    Triangle triangle = triangles[index];
                    SurfaceSample a = polygon[triangle.First];
                    SurfaceSample b = polygon[triangle.Second];
                    SurfaceSample c = polygon[triangle.Third];
                    expectedVolume += Cross(a, b, c) * Math.Abs(height) / 2;
                    var points = new Point3dCollection();
                    foreach (SurfaceSample corner in new[] { a, b, c })
                    {
                        points.Add(new Point3d(corner.X, corner.Y, corner.Elevation - elevationOrigin));
                    }

                    using var outline = new Polyline3d(Poly3dType.SimplePoly, points, true);
                    using var prism = new Solid3d();
                    prism.CreateExtrudedSolid(outline, new Vector3d(0, 0, height), options);
                    if (result == null)
                        result = (Solid3d)prism.Clone();
                    else
                        result.BooleanOperation(BooleanOperationType.BoolUnite, prism);
                }

                double volume = result.MassProperties.Volume;
                if (!IsFinite(expectedVolume) || expectedVolume <= 0 ||
                    !IsFinite(volume) || Math.Abs(volume - expectedVolume) > expectedVolume * 1e-6)
                    throw new InvalidOperationException("United prisms do not cover the sampled cap.");
                return result;
            }
            catch
            {
                result?.Dispose();
                throw;
            }
        }

        private static List<SurfaceSample> SampleRing(
            Polyline polyline,
            TinSurface surface,
            double shapeTolerance,
            double elevationTolerance,
            Vector3d coordinateOffset)
        {
            int segmentCount = polyline.Closed
                ? polyline.NumberOfVertices
                : polyline.NumberOfVertices - 1;
            if (segmentCount < 3)
            {
                throw new InvalidOperationException(
                    "A sampled marking boundary needs at least three segments.");
            }

            // Existing polyline vertices do not consume the refinement budget.
            int remainingExtraSamples = ExtraSamplesPerRing;
            var result = new List<SurfaceSample>(segmentCount + 1);
            Point3d start = polyline.GetPointAtParameter(0);
            SurfaceSample startSample = CreateSample(start, surface, coordinateOffset);
            result.Add(startSample);
            for (int segment = 0; segment < segmentCount; segment++)
            {
                double startParameter = segment;
                double endParameter = segment + 1.0;
                Point3d end = polyline.GetPointAtParameter(endParameter);
                SurfaceSample endSample = polyline.Closed && segment == segmentCount - 1
                    ? result[0]
                    : CreateSample(end, surface, coordinateOffset);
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
                    shapeTolerance,
                    elevationTolerance,
                    MaximumSubdivisionDepth,
                    ref remainingExtraSamples,
                    result);
                start = end;
                startSample = endSample;
            }

            if (result.Count > 1 &&
                DistanceSquared(result[0], result[result.Count - 1]) <=
                    TopologyTolerance * TopologyTolerance)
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
            double shapeTolerance,
            double elevationTolerance,
            int depth,
            ref int remainingExtraSamples,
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

            bool canRefine = depth > 0 && remainingExtraSamples > 0;
            if (shapeError > shapeTolerance || (canRefine && surfaceError > elevationTolerance))
            {
                if (!canRefine)
                {
                    throw new InvalidOperationException(
                        "Boundary refinement reached its mesh limit " +
                        $"(XY {shapeTolerance:G4}, elevation {elevationTolerance:G4}, drawing units). " +
                        "Split the boundary to preserve its XY outline.");
                }

                remainingExtraSamples--;
                AppendSegment(
                    polyline, surface, coordinateOffset,
                    startParameter, middleParameter,
                    startPoint, middlePoint,
                    startSample, middleSample,
                    shapeTolerance, elevationTolerance, depth - 1,
                    ref remainingExtraSamples, result);
                AppendSegment(
                    polyline, surface, coordinateOffset,
                    middleParameter, endParameter,
                    middlePoint, endPoint,
                    middleSample, endSample,
                    shapeTolerance, elevationTolerance, depth - 1,
                    ref remainingExtraSamples, result);
                return;
            }

            if (DistanceSquared(result[result.Count - 1], endSample) >
                TopologyTolerance * TopologyTolerance)
            {
                result.Add(endSample);
            }
        }

        private static SurfaceSample CreateSample(
            Point3d point,
            TinSurface surface,
            Vector3d coordinateOffset)
        {
            double elevation;
            try
            {
                elevation = surface.FindElevationAtXY(point.X, point.Y);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception exception)
            {
                throw new InvalidOperationException(
                    $"TIN elevation lookup failed at X={point.X:R}, Y={point.Y:R}: " +
                    exception.Message, exception);
            }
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

        private static List<SurfaceSample> MergeHoles(
            List<SurfaceSample> outer,
            List<List<SurfaceSample>> holes,
            double tolerance)
        {
            var polygon = outer;
            foreach (List<SurfaceSample> hole in holes)
            {
                polygon = BridgeHole(polygon, hole, tolerance);
            }

            return polygon;
        }

        private static List<SurfaceSample> BridgeHole(
            List<SurfaceSample> polygon,
            List<SurfaceSample> hole,
            double tolerance)
        {
            int holeIndex = 0;
            for (int index = 1; index < hole.Count; index++)
            {
                if (hole[index].X > hole[holeIndex].X ||
                    hole[index].X == hole[holeIndex].X &&
                    hole[index].Y < hole[holeIndex].Y)
                {
                    holeIndex = index;
                }
            }

            int polygonIndex = -1;
            double bestDistance = double.MaxValue;
            for (int index = 0; index < polygon.Count; index++)
            {
                double distance = DistanceSquared(
                    polygon[index], hole[holeIndex]);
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

            var result = new List<SurfaceSample>();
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

            return result;
        }

        private static bool IsBridgeVisible(
            List<SurfaceSample> polygon,
            List<SurfaceSample> hole,
            int polygonIndex,
            int holeIndex,
            double tolerance)
        {
            SurfaceSample start = polygon[polygonIndex];
            SurfaceSample end = hole[holeIndex];
            foreach (List<SurfaceSample> ring in new[] { polygon, hole })
            {
                for (int index = 0; index < ring.Count; index++)
                {
                    SurfaceSample first = ring[index];
                    SurfaceSample second = ring[(index + 1) % ring.Count];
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
            List<SurfaceSample> polygon,
            double tolerance)
        {
            var remaining = new List<int>();
            for (int index = 0; index < polygon.Count; index++)
            {
                remaining.Add(index);
            }

            var triangles = new List<Triangle>();
            while (remaining.Count > 3)
            {
                bool clipped = false;
                for (int current = 0; current < remaining.Count; current++)
                {
                    int previous = remaining[
                        (current + remaining.Count - 1) % remaining.Count];
                    int next = remaining[(current + 1) % remaining.Count];
                    if (Cross(polygon[previous],
                              polygon[remaining[current]],
                              polygon[next]) <= tolerance * tolerance ||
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

            if (Cross(polygon[remaining[0]], polygon[remaining[1]],
                      polygon[remaining[2]]) <= tolerance * tolerance)
            {
                throw new InvalidOperationException(
                    "The sampled marking boundary produced a degenerate triangle.");
            }

            triangles.Add(new Triangle(remaining[0], remaining[1], remaining[2]));
            return triangles;
        }

        private static bool ContainsOtherPoint(
            List<SurfaceSample> polygon,
            List<int> remaining,
            int first,
            int middle,
            int last,
            double tolerance)
        {
            SurfaceSample a = polygon[first];
            SurfaceSample b = polygon[middle];
            SurfaceSample c = polygon[last];
            foreach (int index in remaining)
            {
                SurfaceSample point = polygon[index];
                if (ReferenceEquals(point, a) || ReferenceEquals(point, b) ||
                    ReferenceEquals(point, c))
                {
                    continue;
                }

                if (PointInTriangle(point, a, b, c, tolerance))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AddBoundaryFaces(
            Int32Collection faces,
            Dictionary<SurfaceSample, int> meshIndices,
            List<SurfaceSample> ring,
            int topOffset)
        {
            for (int index = 0; index < ring.Count; index++)
            {
                int first = meshIndices[ring[index]];
                int second = meshIndices[ring[(index + 1) % ring.Count]];
                AddFace(faces, first, second, topOffset + second, topOffset + first);
            }
        }

        private static void AddFace(Int32Collection faces, params int[] indices)
        {
            faces.Add(indices.Length);
            foreach (int index in indices)
            {
                faces.Add(index);
            }
        }

        private static double SignedArea(List<SurfaceSample> polygon)
        {
            double area = 0;
            for (int index = 0; index < polygon.Count; index++)
            {
                SurfaceSample first = polygon[index];
                SurfaceSample second = polygon[(index + 1) % polygon.Count];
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
            double areaTolerance = tolerance * tolerance;
            return firstCross >= -areaTolerance &&
                   secondCross >= -areaTolerance &&
                   thirdCross >= -areaTolerance;
        }

        private static bool PointInPolygon(
            SurfaceSample point,
            List<SurfaceSample> polygon)
        {
            bool inside = false;
            for (int index = 0, previous = polygon.Count - 1;
                 index < polygon.Count;
                 previous = index++)
            {
                SurfaceSample first = polygon[index];
                SurfaceSample second = polygon[previous];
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
