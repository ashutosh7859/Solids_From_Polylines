using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using TinSurface = Autodesk.Civil.DatabaseServices.TinSurface;

namespace SolidsFromPolylines
{
    /// <summary>
    /// Builds marking solids from prepared closed boundary polylines.
    /// Prefer direct extrusion at a fixed elevation or representative pavement grade.
    /// Use terrain geometry when the marking does not fit a single plane.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static class MarkingSolidEngine
    {
        public enum NestedMode { Annular, AnnularInner, Skip }

        public sealed class Failure
        {
            public Failure(ObjectId id, string message) { Id = id; Message = message; }
            public ObjectId Id { get; }
            public string Message { get; }
        }

        public sealed class Result
        {
            public int SolidsCreated;
            public int BlocksCreated;
            public int Approximated;
            public int Skipped;
            public List<Failure> Failures = new List<Failure>();
        }

        // Visual pavement fit, independent of paint thickness and drawing units.
        private const double GradeToleranceMm = 10;
        private const double GradeStepMm = 4000;
        private const double PlaneFitToleranceFactor = 3.0;
        private const double VolumeTolerance = 1e-3;

        private struct P3
        {
            public double X, Y, Z;
            public P3(double x, double y, double z) { X = x; Y = y; Z = z; }
        }

        private sealed class Loop
        {
            public ObjectId Id;
            public Polyline Open(Transaction tr) => (Polyline)tr.GetObject(Id, OpenMode.ForRead);
            public P3[] Xy;
            public double Area;
            public double Weld;
            public bool HasArcs;
            public double MinX, MinY, MaxX, MaxY;
            public int Parent = -1;
            public double ParentArea = double.MaxValue;
            public int Depth;
            public List<int> Children = new List<int>();
        }

        private sealed class SurfaceLookupException : InvalidOperationException
        {
            public SurfaceLookupException(string message, Exception inner)
                : base(message, inner) { }
        }

        // ------------------------------------------------------------------
        // Public entry points
        // ------------------------------------------------------------------

        internal sealed class BoundaryPlan
        {
            private readonly List<Loop> loops;
            private readonly List<Failure> failures = new List<Failure>();

            internal BoundaryPlan(Database db, IList<ObjectId> ids, double oneMm)
            {
                using Transaction tr = db.TransactionManager.StartTransaction();
                loops = BuildLoops(db, tr, ids, oneMm, failures);
                AssignNesting(loops, 0.1 * oneMm);
            }

            internal bool HasNesting => loops.Any(loop => loop.Parent >= 0);

            internal Result Create(Database db, ObjectId? surfaceId, double? elevation,
                double thickness, NestedMode mode, double innerThickness, double oneMm, bool createBlocks)
            {
                return CreateSolids(db, loops, failures, surfaceId, elevation, thickness,
                    mode, innerThickness, oneMm, createBlocks);
            }
        }

        /// <param name="oneMm">One millimetre expressed in drawing units.</param>
        private static Result CreateSolids(
            Database db,
            List<Loop> loops, List<Failure> failures,
            ObjectId? surfaceId,
            double? customElevation,
            double thickness,
            NestedMode mode,
            double innerThickness,
            double oneMm, bool createBlocks)
        {
            var result = new Result();
            result.Failures.AddRange(failures);
            var blocks = new Dictionary<ObjectId, BlockTableRecord>();
            var boundariesToErase = new HashSet<ObjectId>();

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                Func<double, double, double> elev;
                TinSurface surface = null;
                if (customElevation.HasValue)
                {
                    double fixedZ = customElevation.Value;
                    if (!IsFinite(fixedZ))
                    {
                        throw new InvalidOperationException("The custom elevation must be finite.");
                    }

                    elev = (x, y) => fixedZ;
                }
                else
                {
                    surface = surfaceId.HasValue
                        ? tr.GetObject(surfaceId.Value, OpenMode.ForRead) as TinSurface
                        : null;
                    if (surface == null)
                    {
                        throw new InvalidOperationException(
                            "A TIN surface or a custom elevation is required.");
                    }

                    elev = (x, y) =>
                    {
                        double z;
                        try
                        {
                            z = surface.FindElevationAtXY(x, y);
                        }
                        catch (Autodesk.Civil.PointNotOnEntityException e)
                        {
                            throw new SurfaceLookupException(
                                $"Marking sample outside the TIN at X={x:F3}, Y={y:F3}.", e);
                        }
                        catch (Exception e)
                        {
                            throw new SurfaceLookupException(
                                $"Could not sample the TIN at X={x:F3}, Y={y:F3}: {e.Message}", e);
                        }

                        if (!IsFinite(z))
                        {
                            throw new SurfaceLookupException(
                                $"The TIN returned an invalid elevation near X={x:F3}, Y={y:F3}.", null);
                        }

                        return z;
                    };
                }

                var owner = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                for (int i = 0; i < loops.Count; i++)
                {
                    Loop node = loops[i];
                    bool solidNode = mode == NestedMode.AnnularInner || node.Depth % 2 == 0;
                    if (!solidNode)
                    {
                        continue;
                    }

                    if (mode == NestedMode.Skip && (node.Parent >= 0 || node.Children.Count > 0))
                    {
                        result.Skipped++;
                        continue;
                    }

                    List<Loop> holes = node.Children.Select(c => loops[c]).ToList();
                    double t = node.Depth % 2 == 0 ? thickness : innerThickness;
                    Solid3d solid;
                    bool approximated;
                    try
                    {
                        solid = CreateMarkingSolid(db, tr, node, holes, surface, customElevation,
                            elev, t, oneMm, out approximated);
                    }
                    catch (Exception exception)
                    {
                        result.Failures.Add(new Failure(node.Id, exception.Message));
                        foreach (Loop hole in holes)
                        {
                            result.Failures.Add(new Failure(
                                hole.Id,
                                $"Its group failed at {node.Id.Handle}: {exception.Message}"));
                        }
                        continue;
                    }

                    // Database mutations must succeed together, including optional blocking.
                    using (solid)
                    {
                        solid.SetDatabaseDefaults(db);
                        ObjectId layerId = node.Open(tr).LayerId;
                        solid.LayerId = layerId;
                        BlockTableRecord destination = owner;
                        if (createBlocks && !blocks.TryGetValue(layerId, out destination))
                        {
                            destination = MarkingCommands.CreateLayerBlock(db, tr, owner, layerId);
                            blocks.Add(layerId, destination);
                        }
                        destination.AppendEntity(solid);
                        tr.AddNewlyCreatedDBObject(solid, true);
                    }
                    result.SolidsCreated++;
                    if (approximated)
                        result.Approximated++;

                    boundariesToErase.Add(node.Id);
                    if (mode != NestedMode.AnnularInner)
                    {
                        foreach (Loop hole in holes)
                            boundariesToErase.Add(hole.Id);
                    }
                }

                result.BlocksCreated = blocks.Count;
                foreach (ObjectId id in boundariesToErase)
                {
                    var boundary = (Polyline)tr.GetObject(id, OpenMode.ForWrite);
                    boundary.Erase();
                }
                result.Failures.RemoveAll(f => boundariesToErase.Contains(f.Id));
                tr.Commit();
            }

            return result;
        }

        // ------------------------------------------------------------------
        // Loop construction and nesting (pure 2D, no ACIS regions)
        // ------------------------------------------------------------------

        private static List<Loop> BuildLoops(
            Database db, Transaction tr, IEnumerable<ObjectId> ids,
            double oneMm, List<Failure> failures)
        {
            double defaultWeld = 0.1 * oneMm;
            var loops = new List<Loop>();
            foreach (ObjectId id in ids)
            {
                try
                {
                    var pl = tr.GetObject(id, OpenMode.ForRead) as Polyline;
                    if (pl == null || !pl.Closed || pl.OwnerId != db.CurrentSpaceId ||
                        Math.Abs(Math.Abs(pl.Normal.Z) - 1.0) > 1e-9)
                    {
                        throw new InvalidOperationException(
                            "Boundary must be a closed horizontal polyline in the current space.");
                    }

                    double weld = defaultWeld;
                    P3[] xy = Discretize(pl, oneMm, ref weld);
                    if (xy.Length < 3)
                    {
                        throw new InvalidOperationException(
                            $"Only {xy.Length} distinct outline points remain even with " +
                            $"short edges preserved ({pl.NumberOfVertices} source vertices; " +
                            $"INSUNITS={db.Insunits}). Check for a doubled-back centerline.");
                    }

                    bool hasArcs = pl.HasBulges;
                    double area = hasArcs ? Math.Abs(pl.Area) : Math.Abs(SignedArea(xy));
                    if (!IsFinite(area) || area <= defaultWeld * defaultWeld)
                    {
                        throw new InvalidOperationException(
                            $"Net XY area is {area / (oneMm * oneMm):G6} mm² " +
                            $"({xy.Length} outline points; must exceed 0.01 mm²). " +
                            "Check for a retraced or self-crossing outline.");
                    }

                    var loop = new Loop
                    {
                        Id = id,
                        Xy = xy,
                        Area = area,
                        Weld = weld,
                        HasArcs = hasArcs,
                        MinX = xy.Min(v => v.X),
                        MaxX = xy.Max(v => v.X),
                        MinY = xy.Min(v => v.Y),
                        MaxY = xy.Max(v => v.Y)
                    };
                    loops.Add(loop);
                }
                catch (Exception exception)
                {
                    failures?.Add(new Failure(id, exception.Message));
                }
            }

            return loops;
        }

        private static P3[] Discretize(Polyline pl, double chordTol, ref double weld,
            int enclosingOrientation = 0)
        {
            int n = pl.NumberOfVertices;
            var pts = new List<P3>(n * 2);
            for (int s = 0; s < n; s++)
            {
                Point3d a = pl.GetPoint3dAt(s);
                Point3d b = pl.GetPoint3dAt((s + 1) % n);
                pts.Add(new P3(a.X, a.Y, 0));
                double bulge = pl.GetBulgeAt(s);
                if (bulge == 0 || (enclosingOrientation == 0 && Math.Abs(bulge) <= 1e-12))
                {
                    continue;
                }

                double chord = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                double radius = chord * (1 + bulge * bulge) / (4 * Math.Abs(bulge));
                double sweep = 4.0 * Math.Atan(Math.Abs(bulge));
                double maxAngle = Math.PI / 12.0;
                if (radius > chordTol)
                {
                    maxAngle = Math.Min(maxAngle,
                        2.0 * Math.Acos(Math.Max(-1.0, 1.0 - chordTol / radius)));
                }

                if (!IsFinite(maxAngle) || maxAngle <= 1e-6)
                {
                    throw new InvalidOperationException("An arc could not be discretized.");
                }

                int k = Math.Max(2, (int)Math.Ceiling(sweep / maxAngle));

                if (k > 4000)
                {
                    throw new InvalidOperationException("An arc needs too many segments.");
                }

                // For an enclosing border use tangent pairs on outward arcs; chords
                // already enclose inward arcs. Use WCS winding, including a -Z normal.
                bool tangentCover = enclosingOrientation != 0 &&
                    Math.Sign(bulge * pl.Normal.Z) == enclosingOrientation;
                Point3d previous = a;
                double tangent = tangentCover ? Math.Tan(sweep / (2 * k)) * enclosingOrientation / 2 : 0;
                for (int j = 1; j <= k; j++)
                {
                    Point3d next = j == k ? b : pl.GetPointAtParameter(s + j / (double)k);
                    if (tangentCover)
                    {
                        double dx = next.X - previous.X, dy = next.Y - previous.Y;
                        pts.Add(new P3(previous.X + dx / 2 + dy * tangent,
                            previous.Y + dy / 2 - dx * tangent, 0));
                    }
                    if (j < k)
                        pts.Add(new P3(next.X, next.Y, 0));
                    previous = next;
                }
            }

            if (enclosingOrientation != 0)
                return Dedupe(pts, 0); // Welding a short tangent away can shrink the cover.
            P3[] ring = Dedupe(pts, weld);
            if (ring.Length >= 3 || pts.Count < 3)
            {
                return ring;
            }

            // A short end edge of a narrow strip is not a duplicate vertex.
            for (int i = 0; i < pts.Count; i++)
            {
                double edge = Dist(pts[i], pts[(i + 1) % pts.Count]);
                if (edge > 0)
                {
                    weld = Math.Min(weld, edge / 4);
                }
            }

            return Dedupe(pts, weld);
        }

        private static P3[] Dedupe(List<P3> pts, double weld)
        {
            var result = new List<P3>(pts.Count);
            foreach (P3 p in pts)
            {
                if (result.Count == 0 || Dist(result[result.Count - 1], p) > weld)
                {
                    result.Add(p);
                }
            }

            while (result.Count > 1 && Dist(result[0], result[result.Count - 1]) <= weld)
            {
                result.RemoveAt(result.Count - 1);
            }

            return result.ToArray();
        }

        private static void AssignNesting(List<Loop> loops, double tol)
        {
            List<int> order = Enumerable.Range(0, loops.Count)
                .OrderBy(i => loops[i].MinX).ToList();
            for (int a = 0; a < order.Count; a++)
            {
                int ia = order[a];
                for (int b = a + 1; b < order.Count; b++)
                {
                    int ib = order[b];
                    if (loops[ib].MinX > loops[ia].MaxX + tol)
                    {
                        break;
                    }

                    double pairTol = Math.Min(loops[ia].Weld, loops[ib].Weld);
                    TryNest(loops, ia, ib, pairTol);
                    TryNest(loops, ib, ia, pairTol);
                }
            }

            for (int i = 0; i < loops.Count; i++)
            {
                int depth = 0;
                for (int p = loops[i].Parent; p >= 0; p = loops[p].Parent)
                {
                    depth++;
                }

                loops[i].Depth = depth;
                if (loops[i].Parent >= 0)
                {
                    loops[loops[i].Parent].Children.Add(i);
                }
            }
        }

        private static void TryNest(List<Loop> loops, int parentIndex, int childIndex, double tol)
        {
            Loop p = loops[parentIndex];
            Loop c = loops[childIndex];
            if (p.Area <= c.Area + tol * tol || p.Area >= c.ParentArea ||
                c.MinX < p.MinX - tol || c.MaxX > p.MaxX + tol ||
                c.MinY < p.MinY - tol || c.MaxY > p.MaxY + tol)
            {
                return;
            }

            int stride = Math.Max(1, c.Xy.Length / 64);
            bool anyInside = false;
            for (int i = 0; i < c.Xy.Length; i += stride)
            {
                int cls = ClassifyPoint(p.Xy, c.Xy[i], tol);
                if (cls < 0)
                {
                    return;
                }

                if (cls > 0)
                {
                    anyInside = true;
                }
            }

            if (anyInside)
            {
                c.Parent = parentIndex;
                c.ParentArea = p.Area;
            }
        }

        /// <summary>-1 outside, 0 on boundary, 1 inside.</summary>
        private static int ClassifyPoint(P3[] ring, P3 pt, double tol)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                if (DistanceToSegment(pt, ring[i], ring[j]) <= tol)
                {
                    return 0;
                }

                if ((ring[i].Y > pt.Y) != (ring[j].Y > pt.Y) &&
                    pt.X < (ring[j].X - ring[i].X) * (pt.Y - ring[i].Y) /
                           (ring[j].Y - ring[i].Y) + ring[i].X)
                {
                    inside = !inside;
                }
            }

            return inside ? 1 : -1;
        }

        // ------------------------------------------------------------------
        // Solid construction with fallback chain
        // ------------------------------------------------------------------

        // Keep the original circular edges in ACIS. Samples used for nesting
        // are never used as the extrusion profile for a curved marking.
        private static Region ArcProfile(Polyline source, Point3d origin)
        {
            using var outline = (Polyline)source.Clone();
            Point3d start = outline.GetPoint3dAt(0);
            outline.TransformBy(Matrix3d.Displacement(
                new Vector3d(-origin.X, -origin.Y, -start.Z)));
            using var curves = new DBObjectCollection { outline };
            using DBObjectCollection regions = Region.CreateFromCurves(curves);
            if (regions.Count == 1 && regions[0] is Region region)
            {
                return region;
            }

            foreach (DBObject item in regions)
            {
                item.Dispose();
            }
            throw new InvalidOperationException("The original curved outline did not form one region.");
        }

        private static Solid3d ExtrudeProfile(Region profile, double baseZ, double height)
        {
            var solid = new Solid3d();
            try
            {
                using var options = new SweepOptions();
                solid.CreateExtrudedSolid(profile, new Vector3d(0, 0, height), options);
                solid.TransformBy(Matrix3d.Displacement(new Vector3d(0, 0, baseZ)));
                return solid;
            }
            catch
            {
                solid.Dispose();
                throw;
            }
        }

        private static Solid3d CreateMarkingSolid(Database db, Transaction tr, Loop outer, List<Loop> holes,
            TinSurface surface, double? elevation, Func<double, double, double> elev,
            double thickness, double oneMm, out bool approximated)
        {
            approximated = false;
            bool curved = outer.HasArcs || holes.Any(h => h.HasArcs);
            Polyline outline = outer.Open(tr);
            Point3d origin = outline.GetPoint3dAt(0);
            // Fit in local XY so survey coordinates do not dominate the calculation.
            bool planar = elevation.HasValue;
            double z = elevation.GetValueOrDefault(), dx = 0, dy = 0;
            if (!planar)
                planar = TrySampleGrade(tr, outer, holes, elev, origin, oneMm, out z, out dx, out dy);

            TinSurface clearanceSurface = thickness > 0 ? surface : null;
            P3[] tightBorder = null;
            P3[] FootprintCover()
            {
                double weld = 0;
                return tightBorder ??= Discretize(outline, oneMm, ref weld, Math.Sign(SignedArea(outer.Xy)));
            }
            if (planar)
            {
                try
                {
                    if (clearanceSurface != null)
                    {
                        // A chord can cut inside an arc, so enclose curved outlines in their
                        // true extents. Including holes is conservative, never an under-lift.
                        P3[] border = outer.Xy;
                        if (outer.HasArcs || (dx == 0 && dy == 0 && border.Length != outline.NumberOfVertices))
                        {
                            Extents3d box = outline.GeometricExtents;
                            double x0 = box.MinPoint.X, x1 = box.MaxPoint.X;
                            double y0 = box.MinPoint.Y, y1 = box.MaxPoint.Y;
                            border = new[] { new P3(x0, y0, 0), new P3(x1, y0, 0),
                                new P3(x1, y1, 0), new P3(x0, y1, 0) };
                        }
                        var anchor = new P3(origin.X, origin.Y, z);
                        try
                        {
                            z += RequiredLift(clearanceSurface, border, anchor, dx, dy, oneMm);
                        }
                        catch (ClearanceException) when (border != outer.Xy)
                        {
                            // A curved road can be entirely on the TIN while its box corners are not.
                            z += RequiredLift(clearanceSurface, FootprintCover(), anchor, dx, dy, oneMm);
                        }
                    }
                    Solid3d solid;
                    if (!curved && (dx != 0 || dy != 0))
                    {
                        var rings = new List<P3[]> { outer.Xy };
                        foreach (Loop hole in holes)
                            rings.Add(hole.Xy);
                        solid = ExtrudePlanarRings(rings, thickness, origin.X, origin.Y, z, dx, dy);
                    }
                    else
                    {
                        using Region profile = CreateProfile(tr, outline, holes, origin);
                        solid = ExtrudeGrade(profile, origin, z, dx, dy, thickness, oneMm);
                    }
                    approximated = !elevation.HasValue;
                    return solid;
                }
                catch (Exception e) when ((e is Autodesk.AutoCAD.Runtime.Exception ||
                    e is InvalidOperationException) && (!curved || !elevation.HasValue))
                {
                    // If ACIS rejects this profile/section, try the original construction path.
                }
            }
            if (!curved)
            {
                try
                {
                    return BuildSolid(outer, holes, elev, thickness, oneMm, clearanceSurface, out approximated);
                }
                catch (ClearanceException)
                {
                    // Do not substitute an unchecked plane when the mesh cannot clear the TIN.
                }
            }

            using Region terrainProfile = CreateProfile(tr, outline, holes, origin);
            try
            {
                return ClipTerrain(db, outline, surface.ObjectId, terrainProfile, origin, thickness, oneMm, null);
            }
            catch (Exception e) when (IsTerrainRangeError(e))
            {
                // The padded extraction box can also extend off a narrow corridor.
                return ClipTerrain(db, outline, surface.ObjectId, terrainProfile, origin, thickness, oneMm, FootprintCover());
            }
        }

        private static bool IsTerrainRangeError(Exception error) =>
            error is Autodesk.Civil.PointNotOnEntityException || error is Autodesk.Civil.SurfaceException;

        private sealed class ClearanceException : InvalidOperationException
        {
            public ClearanceException(string message) : base(message) { }
            public ClearanceException(string message, Exception inner) : base(message, inner) { }
        }

        private static double RequiredLift(TinSurface surface, P3[] border, P3 anchor,
            double dx, double dy, double oneMm)
        {
            // On each clipped TIN facet the elevation difference is linear. Its maximum
            // occurs at a polygon corner, a TIN edge crossing, or an enclosed TIN vertex.
            double rise = 0;
            void Check(Point3d p)
            {
                double delta = (p.Z - anchor.Z) - dx * (p.X - anchor.X) - dy * (p.Y - anchor.Y);
                if (!IsFinite(delta) || delta > GradeToleranceMm * oneMm)
                    throw new ClearanceException("The pavement requires a closer terrain fit.");
                rise = Math.Max(rise, delta);
            }

            using var points = new Point3dCollection();
            try
            {
                // Short dashes often lie wholly on a single facet. A triangle is convex:
                // in that case corner checks suffice and no spatial query for vertices is needed.
                var facet = surface.FindTriangleAtXY(border[0].X, border[0].Y);
                Point3d a = facet.Vertex1.Location, b = facet.Vertex2.Location, c = facet.Vertex3.Location;
                bool singleFacet = true;
                foreach (P3 corner in border)
                {
                    points.Add(new Point3d(corner.X, corner.Y, 0));
                    Check(new Point3d(corner.X, corner.Y, surface.FindElevationAtXY(corner.X, corner.Y)));
                    singleFacet &= InsideTriangle(a, b, c, corner);
                }
                if (singleFacet)
                    return rise + oneMm;
                for (int i = 0; i < points.Count; i++)
                {
                    using var edge = new LineSegment3d(points[i], points[(i + 1) % points.Count]);
                    using var crossings = surface.FindPointsAlongLine(edge);
                    if (crossings == null || crossings.Count == 0)
                        throw new ClearanceException("No terrain profile was returned for an edge.");
                    foreach (Point3d p in crossings)
                        Check(p);
                }
                foreach (var vertex in surface.GetVerticesInsideBorder(points))
                    Check(vertex.Location);
            }
            catch (Exception e) when (IsTerrainRangeError(e) ||
                e is Autodesk.AutoCAD.Runtime.Exception || e is ArgumentException)
            {
                throw new ClearanceException("Could not verify pavement clearance.", e);
            }
            return rise + oneMm;
        }

        private static bool InsideTriangle(Point3d a, Point3d b, Point3d c, P3 p)
        {
            double Side(Point3d u, Point3d v) =>
                (v.X - u.X) * (p.Y - u.Y) - (v.Y - u.Y) * (p.X - u.X);
            double ab = Side(a, b), bc = Side(b, c), ca = Side(c, a);
            return (ab >= 0 && bc >= 0 && ca >= 0) || (ab <= 0 && bc <= 0 && ca <= 0);
        }

        private static Region CreateProfile(Transaction tr, Polyline outline, List<Loop> holes,
            Point3d origin)
        {
            Region profile = ArcProfile(outline, origin);
            try
            {
                foreach (Loop hole in holes)
                {
                    using Region cut = ArcProfile(hole.Open(tr), origin);
                    profile.BooleanOperation(BooleanOperationType.BoolSubtract, cut);
                }
                return profile;
            }
            catch
            {
                profile.Dispose();
                throw;
            }
        }

        private static bool TrySampleGrade(Transaction tr, Loop outer, List<Loop> holes,
            Func<double, double, double> elev, Point3d origin, double oneMm,
            out double z, out double dx, out double dy)
        {
            var samples = new List<P3>();
            void Sample(double x, double y) =>
                samples.Add(new P3(x - origin.X, y - origin.Y, elev(x, y)));

            void SampleOutline(Loop loop)
            {
                Polyline pl = loop.Open(tr);
                int count = pl.NumberOfVertices;
                Point3d vertex = pl.GetPoint3dAt(0);
                for (int i = 0; i < count; i++)
                {
                    Sample(vertex.X, vertex.Y);
                    Point3d next = pl.GetPoint3dAt((i + 1) % count);
                    double bulge = Math.Abs(pl.GetBulgeAt(i));
                    double length = vertex.DistanceTo(next);
                    if (bulge > 0)
                        length *= (1 + bulge * bulge) * Math.Atan(bulge) / bulge;
                    int divisions = Math.Max(bulge == 0 ? 1 : 4,
                        checked((int)Math.Ceiling(length / (GradeStepMm * oneMm))));
                    for (int j = 1; j < divisions; j++)
                    {
                        Point3d p = pl.GetPointAtParameter(i + j / (double)divisions);
                        Sample(p.X, p.Y);
                    }
                    vertex = next;
                }
            }
            SampleOutline(outer);
            foreach (Loop hole in holes)
                SampleOutline(hole);

            // Catch a broad crown without querying the TIN inside a hole or outside a concavity.
            var center = new P3((outer.MinX + outer.MaxX) / 2, (outer.MinY + outer.MaxY) / 2, 0);
            if (ClassifyPoint(outer.Xy, center, outer.Weld) == 1 &&
                !holes.Any(h => ClassifyPoint(h.Xy, center, h.Weld) >= 0))
                Sample(center.X, center.Y);

            return TryFitGrade(samples, GradeToleranceMm * oneMm, out z, out dx, out dy);
        }

        private static bool TryFitGrade(List<P3> samples, double tolerance,
            out double z, out double dx, out double dy)
        {
            // Fit along/across the marking rather than world X/Y. This avoids subtracting
            // nearly equal covariance products on long, narrow diagonal stripes.
            P3 far = samples.MaxBy(p => p.X * p.X + p.Y * p.Y);
            double length = Math.Sqrt(far.X * far.X + far.Y * far.Y);
            z = dx = dy = 0;
            if (length == 0) return false;
            double ux = far.X / length, uy = far.Y / length;
            double mx = samples.Average(p => p.X), my = samples.Average(p => p.Y);
            double mz = samples.Average(p => p.Z);
            double uu = 0, uv = 0, vv = 0, uz = 0, vz = 0;
            foreach (P3 p in samples)
            {
                double u = (p.X - mx) * ux + (p.Y - my) * uy;
                double v = (p.Y - my) * ux - (p.X - mx) * uy;
                uu += u * u; uv += u * v; vv += v * v;
                uz += u * (p.Z - mz); vz += v * (p.Z - mz);
            }
            double det = uu * vv - uv * uv;
            if (det <= 1e-12 * uu * vv) return false;
            double along = (uz * vv - vz * uv) / det;
            double across = (vz * uu - uz * uv) / det;
            dx = along * ux - across * uy;
            dy = along * uy + across * ux;
            z = mz - dx * mx - dy * my;
            foreach (P3 p in samples)
            {
                if (Math.Abs(z + dx * p.X + dy * p.Y - p.Z) > tolerance)
                    return false;
            }
            return IsFinite(z) && IsFinite(dx) && IsFinite(dy);
        }

        private static Solid3d ExtrudeGrade(Region profile, Point3d origin, double z,
            double dx, double dy, double thickness, double oneMm)
        {
            Solid3d solid;
            if (dx == 0 && dy == 0)
            {
                solid = ExtrudeProfile(profile, 0, thickness);
            }
            else
            {
                // Section an upright prism to preserve the exact XY arcs on a slope.
                Extents3d box = profile.GeometricExtents;
                double halfHeight = oneMm +
                    Math.Abs(dx) * Math.Max(Math.Abs(box.MinPoint.X), Math.Abs(box.MaxPoint.X)) +
                    Math.Abs(dy) * Math.Max(Math.Abs(box.MinPoint.Y), Math.Abs(box.MaxPoint.Y));
                using Solid3d prism = ExtrudeProfile(profile, -halfHeight, 2 * halfHeight);
                using var plane = new Plane(Point3d.Origin, new Vector3d(-dx, -dy, 1));
                using Region cap = prism.GetSection(plane);
                if (cap == null)
                    throw new InvalidOperationException("The fitted plane did not section the profile.");
                solid = ExtrudeProfile(cap, 0, thickness);
            }

            try
            {
                CheckVolume(solid, profile.Area * Math.Abs(thickness));
                solid.TransformBy(Matrix3d.Displacement(new Vector3d(origin.X, origin.Y, z)));
                return solid;
            }
            catch
            {
                solid.Dispose();
                throw;
            }
        }

        private static Solid3d ClipTerrain(Database db, Polyline outline, ObjectId surfaceId,
            Region profile, Point3d origin, double thickness, double oneMm, P3[] tightBorder)
        {
            double expected = profile.Area * Math.Abs(thickness);
            Solid3d result = null;
            try
            {
                // Both borders enclose the original arcs. The final Boolean uses the
                // native profile, not the polygon used for extracting the terrain.
                Extents3d box = outline.GeometricExtents;
                double x0 = box.MinPoint.X - oneMm, x1 = box.MaxPoint.X + oneMm;
                double y0 = box.MinPoint.Y - oneMm, y1 = box.MaxPoint.Y + oneMm;
                using var border = new Point3dCollection(tightBorder != null
                    ? tightBorder.Select(p => new Point3d(p.X, p.Y, 0)).ToArray()
                    : new[] {
                    new Point3d(x0, y0, 0), new Point3d(x1, y0, 0),
                    new Point3d(x1, y1, 0), new Point3d(x0, y1, 0)
                });
                using var scratch = db.TransactionManager.StartTransaction();
                ObjectId patchId = TinSurface.Create(db, $"Marking-{Guid.NewGuid():N}");
                var patch = (TinSurface)scratch.GetObject(patchId, OpenMode.ForWrite);
                patch.PasteSurface(surfaceId);
                patch.BoundariesDefinition.AddBoundaries(border, oneMm,
                    Autodesk.Civil.SurfaceBoundaryType.Outer, true);
                patch.Rebuild();
                foreach (ObjectId id in patch.CreateSolidsAtDepth(thickness, "0", 256))
                {
                    var body = (Solid3d)scratch.GetObject(id, OpenMode.ForRead);
                    Extents3d ext = body.GeometricExtents;
                    using var local = (Solid3d)body.Clone();
                    local.TransformBy(Matrix3d.Displacement(new Vector3d(-origin.X, -origin.Y, 0)));
                    using Solid3d prism = ExtrudeProfile(profile, ext.MinPoint.Z - oneMm,
                        ext.MaxPoint.Z - ext.MinPoint.Z + 2 * oneMm);
                    if (!prism.CheckInterference(local)) continue;
                    prism.BooleanOperation(BooleanOperationType.BoolIntersect, local);
                    if (result == null) result = (Solid3d)prism.Clone();
                    else result.BooleanOperation(BooleanOperationType.BoolUnite, prism);
                }
                scratch.Abort();

                if (result == null)
                    throw new InvalidOperationException("No terrain solid intersects the marking footprint.");
                CheckVolume(result, expected);
                result.TransformBy(Matrix3d.Displacement(new Vector3d(origin.X, origin.Y, thickness > 0 ? oneMm : 0)));
                return result;
            }
            catch (Exception e) when (tightBorder != null && IsTerrainRangeError(e))
            {
                result?.Dispose();
                throw new InvalidOperationException(
                    $"Terrain extraction could not verify the marking footprint on the selected TIN: {e.Message}", e);
            }
            catch
            {
                result?.Dispose();
                throw;
            }
        }

        private static Solid3d BuildSolid(
            Loop outer, List<Loop> holes, Func<double, double, double> elev,
            double thickness, double oneMm, TinSurface clearanceSurface, out bool approximated)
        {
            approximated = false;
            if (!IsFinite(thickness) || Math.Abs(thickness) <= 1e-9)
            {
                throw new InvalidOperationException("Thickness must be finite and non-zero.");
            }

            double vTol = GradeToleranceMm * oneMm;
            double maxStep = GradeStepMm * oneMm;
            double weld = outer.Weld;
            foreach (Loop hole in holes)
            {
                weld = Math.Min(weld, hole.Weld);
            }
            string meshError = null;

            foreach (double relax in new[] { 1.0, 4.0 })
            {
                try
                {
                    List<P3[]> rings = SampleGroup(
                        outer, holes, elev, vTol * relax, maxStep * Math.Sqrt(relax), weld);
                    return MeshSolid(rings, thickness, weld, clearanceSurface, oneMm);
                }
                catch (ClearanceException) { throw; }
                catch (SurfaceLookupException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    meshError = exception.Message;
                }
            }

            if (clearanceSurface != null)
                throw new ClearanceException($"No verified mesh available: {meshError}");
            try
            {
                List<P3[]> rings = SampleGroup(
                    outer, holes, elev, vTol * 10, maxStep * 2, weld);
                Solid3d planar = PlanarSolid(rings, thickness, PlaneFitToleranceFactor * vTol);
                approximated = true;
                return planar;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Mesh solid failed ({meshError}); planar fallback failed ({exception.Message}).");
            }
        }

        private static List<P3[]> SampleGroup(
            Loop outer, List<Loop> holes, Func<double, double, double> elev,
            double vTol, double maxStep, double weld)
        {
            var rings = new List<P3[]>();
            P3[] o = SampleRing(outer.Xy, elev, vTol, maxStep, weld);
            if (SignedArea(o) < 0)
            {
                Array.Reverse(o);
            }

            rings.Add(o);
            foreach (Loop hole in holes)
            {
                P3[] r = SampleRing(hole.Xy, elev, vTol, maxStep, weld);
                if (SignedArea(r) > 0)
                {
                    Array.Reverse(r);
                }

                rings.Add(r);
            }

            foreach (P3[] ring in rings)
            {
                if (HasSelfIntersection(ring, weld * weld))
                {
                    throw new InvalidOperationException("A sampled boundary self-intersects.");
                }
            }

            return rings;
        }

        private static P3[] SampleRing(
            P3[] xy, Func<double, double, double> elev, double vTol, double maxStep, double weld)
        {
            int n = xy.Length;
            var zs = new double[n];
            for (int i = 0; i < n; i++)
            {
                zs[i] = elev(xy[i].X, xy[i].Y);
            }

            var res = new List<P3>(n * 2);
            int budget = 20000;
            double minLen = Math.Max(4 * weld, vTol);
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                P3 a = xy[i];
                P3 b = xy[j];
                double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                int pieces = Math.Max(1, (int)Math.Ceiling(len / maxStep));
                double px = a.X, py = a.Y, pz = zs[i];
                res.Add(new P3(px, py, pz));
                for (int k = 1; k <= pieces; k++)
                {
                    double qx, qy, qz;
                    if (k == pieces)
                    {
                        qx = b.X; qy = b.Y; qz = zs[j];
                    }
                    else
                    {
                        double t = k / (double)pieces;
                        qx = a.X + (b.X - a.X) * t;
                        qy = a.Y + (b.Y - a.Y) * t;
                        qz = elev(qx, qy);
                    }

                    Refine(elev, px, py, pz, qx, qy, qz, vTol, minLen, 14, res, ref budget);
                    if (k < pieces)
                    {
                        res.Add(new P3(qx, qy, qz));
                    }

                    px = qx; py = qy; pz = qz;
                }
            }

            var clean = new List<P3>(res.Count);
            foreach (P3 p in res)
            {
                if (clean.Count == 0 || Dist(clean[clean.Count - 1], p) > weld)
                {
                    clean.Add(p);
                }
            }

            while (clean.Count > 1 && Dist(clean[0], clean[clean.Count - 1]) <= weld)
            {
                clean.RemoveAt(clean.Count - 1);
            }

            if (clean.Count < 3)
            {
                throw new InvalidOperationException("A sampled boundary is degenerate.");
            }

            return clean.ToArray();
        }

        private static void Refine(
            Func<double, double, double> elev,
            double px, double py, double pz, double qx, double qy, double qz,
            double vTol, double minLen, int depth, List<P3> res, ref int budget)
        {
            double dx = qx - px, dy = qy - py;
            if (depth <= 0 || dx * dx + dy * dy < minLen * minLen)
            {
                return;
            }

            double mx = (px + qx) / 2.0, my = (py + qy) / 2.0;
            double mz = elev(mx, my);
            if (Math.Abs(mz - (pz + qz) / 2.0) <= vTol)
            {
                return;
            }

            if (--budget < 0)
            {
                throw new InvalidOperationException("Sampling budget exceeded.");
            }

            Refine(elev, px, py, pz, mx, my, mz, vTol, minLen, depth - 1, res, ref budget);
            res.Add(new P3(mx, my, mz));
            Refine(elev, mx, my, mz, qx, qy, qz, vTol, minLen, depth - 1, res, ref budget);
        }

        // ------------------------------------------------------------------
        // Primary path: validated closed mesh -> solid
        // ------------------------------------------------------------------

        private static Solid3d MeshSolid(List<P3[]> rings, double thickness, double weld,
            TinSurface clearanceSurface, double oneMm)
        {
            double eps = weld * weld;
            P3[] outer = rings[0];
            double ox = outer[0].X, oy = outer[0].Y, oz = outer.Min(v => v.Z);

            var pts = new List<P3>();
            var ringIds = new List<int[]>();
            foreach (P3[] r in rings)
            {
                var ids = new int[r.Length];
                for (int k = 0; k < r.Length; k++)
                {
                    ids[k] = pts.Count;
                    pts.Add(new P3(r[k].X - ox, r[k].Y - oy, r[k].Z - oz));
                }

                ringIds.Add(ids);
            }

            P3[] p = pts.ToArray();
            int n = p.Length;
            List<int> polygon = MergeHoles(
                p, ringIds[0].ToList(),
                ringIds.Skip(1).Select(a => a.ToList()).ToList(), eps);
            List<int[]> tris = Triangulate(p, polygon, eps);

            if (clearanceSurface != null)
            {
                var lifts = new double[n];
                foreach (int[] t in tris)
                {
                    P3 a = p[t[0]], b = p[t[1]], c = p[t[2]];
                    double det = Cross2(a, b, c);
                    double dx = ((b.Z - a.Z) * (c.Y - a.Y) - (c.Z - a.Z) * (b.Y - a.Y)) / det;
                    double dy = ((b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z)) / det;
                    P3 World(P3 v) => new P3(v.X + ox, v.Y + oy, v.Z + oz);
                    var border = new[] { World(a), World(b), World(c) };
                    double lift = RequiredLift(clearanceSurface, border, border[0], dx, dy, oneMm);
                    foreach (int i in t)
                        lifts[i] = Math.Max(lifts[i], lift);
                }
                // Shared vertices receive the largest adjacent lift; both caps use the same Z shift.
                for (int i = 0; i < n; i++)
                    p[i].Z += lifts[i];
            }

            double capArea = 0;
            var faces = new List<int[]>();
            foreach (int[] t in tris)
            {
                capArea += Cross2(p[t[0]], p[t[1]], p[t[2]]) / 2.0;
                faces.Add(new[] { n + t[0], n + t[1], n + t[2] });
                faces.Add(new[] { t[0], t[2], t[1] });
            }

            foreach (int[] ids in ringIds)
            {
                for (int k = 0; k < ids.Length; k++)
                {
                    int i = ids[k], j = ids[(k + 1) % ids.Length];
                    faces.Add(new[] { i, j, n + j, n + i });
                }
            }

            double lo = Math.Min(0, thickness), hi = Math.Max(0, thickness);
            var vertices = new Point3dCollection();
            foreach (P3 v in p)
            {
                vertices.Add(new Point3d(v.X, v.Y, v.Z + lo));
            }

            foreach (P3 v in p)
            {
                vertices.Add(new Point3d(v.X, v.Y, v.Z + hi));
            }

            CheckClosed(faces, 2 * n);
            Point3d[] vertexArray = vertices.Cast<Point3d>().ToArray();
            if (SignedVolume(vertexArray, faces) < 0)
            {
                foreach (int[] f in faces)
                {
                    Array.Reverse(f);
                }
            }

            var faceCollection = new Int32Collection();
            foreach (int[] f in faces)
            {
                faceCollection.Add(f.Length);
                foreach (int index in f)
                {
                    faceCollection.Add(index);
                }
            }

            using (var mesh = new SubDMesh())
            {
                mesh.SetSubDMesh(vertices, faceCollection, 0);
                // Preserve the discretized arc boundary instead of optimizing its facets away.
                Solid3d solid = mesh.ConvertToSolid(false, false);

                if (solid == null)
                {
                    throw new InvalidOperationException("The mesh did not convert to a solid.");
                }

                try
                {
                    CheckVolume(solid, capArea * Math.Abs(thickness));
                    solid.TransformBy(Matrix3d.Displacement(new Vector3d(ox, oy, oz)));
                    return solid;
                }
                catch
                {
                    solid.Dispose();
                    throw;
                }
            }
        }

        private static void CheckClosed(List<int[]> faces, int vertexCount)
        {
            var edges = new Dictionary<long, int>();
            foreach (int[] f in faces)
            {
                for (int k = 0; k < f.Length; k++)
                {
                    long key = (long)f[k] * vertexCount + f[(k + 1) % f.Length];
                    if (edges.ContainsKey(key))
                    {
                        throw new InvalidOperationException("Mesh has a duplicated directed edge.");
                    }

                    edges[key] = 1;
                }
            }

            foreach (long key in edges.Keys)
            {
                long a = key / vertexCount, b = key % vertexCount;
                if (!edges.ContainsKey(b * vertexCount + a))
                {
                    throw new InvalidOperationException("Mesh is not watertight.");
                }
            }
        }

        private static double SignedVolume(Point3d[] v, List<int[]> faces)
        {
            double volume = 0;
            foreach (int[] f in faces)
            {
                for (int k = 1; k + 1 < f.Length; k++)
                {
                    Vector3d a = v[f[0]].GetAsVector();
                    Vector3d b = v[f[k]].GetAsVector();
                    Vector3d c = v[f[k + 1]].GetAsVector();
                    volume += a.DotProduct(b.CrossProduct(c)) / 6.0;
                }
            }

            return volume;
        }

        private static void CheckVolume(Solid3d solid, double expected)
        {
            double volume = Math.Abs(solid.MassProperties.Volume);
            if (!IsFinite(volume) || expected <= 0 ||
                Math.Abs(volume - expected) > expected * VolumeTolerance)
            {
                throw new InvalidOperationException(
                    $"Solid volume {volume:G6} does not match the expected {expected:G6}.");
            }
        }

        // ------------------------------------------------------------------
        // Last resort: best-fit sloped plane, extruded vertically
        // ------------------------------------------------------------------

        private static Solid3d PlanarSolid(List<P3[]> rings, double thickness, double maxDeviation)
        {
            P3[] outer = rings[0];
            double mx = outer.Average(v => v.X);
            double my = outer.Average(v => v.Y);
            double mz = outer.Average(v => v.Z);
            double sxx = 0, sxy = 0, syy = 0, sxz = 0, syz = 0;
            foreach (P3 v in outer)
            {
                double dx = v.X - mx, dy = v.Y - my, dz = v.Z - mz;
                sxx += dx * dx; sxy += dx * dy; syy += dy * dy;
                sxz += dx * dz; syz += dy * dz;
            }

            double det = sxx * syy - sxy * sxy;
            double a = 0, b = 0;
            if (Math.Abs(det) > 1e-12 * Math.Max(1.0, sxx * syy))
            {
                a = (sxz * syy - syz * sxy) / det;
                b = (syz * sxx - sxz * sxy) / det;
            }

            Func<P3, double> plane = v => (a * (v.X - mx) + b * (v.Y - my));
            double worst = outer.Max(v => Math.Abs(v.Z - mz - plane(v)));
            if (worst > maxDeviation)
            {
                throw new InvalidOperationException(
                    $"Surface deviates {worst:G4} from a plane (limit {maxDeviation:G4}).");
            }

            return ExtrudePlanarRings(rings, thickness, mx, my, mz, a, b);
        }

        private static Solid3d ExtrudePlanarRings(List<P3[]> rings, double thickness,
            double mx, double my, double mz, double a, double b)
        {
            double ox = rings[0][0].X, oy = rings[0][0].Y;
            Region region = null;
            try
            {
                for (int r = 0; r < rings.Count; r++)
                {
                    Region ringRegion = LiftedRegion(rings[r], ox, oy, mx, my, a, b);
                    if (region == null)
                    {
                        region = ringRegion;
                    }
                    else
                    {
                        using (ringRegion)
                        {
                            region.BooleanOperation(BooleanOperationType.BoolSubtract, ringRegion);
                        }
                    }
                }

                double area = Math.Abs(SignedArea(rings[0]));
                for (int r = 1; r < rings.Count; r++)
                {
                    area -= Math.Abs(SignedArea(rings[r]));
                }

                var solid = new Solid3d();
                try
                {
                    using var options = new SweepOptions();
                    solid.CreateExtrudedSolid(region, new Vector3d(0, 0, thickness), options);
                    CheckVolume(solid, area * Math.Abs(thickness));
                    solid.TransformBy(Matrix3d.Displacement(new Vector3d(ox, oy, mz)));
                    return solid;
                }
                catch
                {
                    solid.Dispose();
                    throw;
                }
            }
            finally
            {
                region?.Dispose();
            }
        }

        private static Region LiftedRegion(
            P3[] ring, double ox, double oy, double mx, double my, double a, double b)
        {
            var pts = new Point3d[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                double z = a * (ring[i].X - mx) + b * (ring[i].Y - my);
                pts[i] = new Point3d(ring[i].X - ox, ring[i].Y - oy, z);
            }

            var curves = new DBObjectCollection();
            try
            {
                for (int i = 0; i < pts.Length; i++)
                {
                    curves.Add(new Line(pts[i], pts[(i + 1) % pts.Length]));
                }

                DBObjectCollection created = Region.CreateFromCurves(curves);
                if (created.Count != 1 || !(created[0] is Region region))
                {
                    foreach (DBObject item in created)
                    {
                        item.Dispose();
                    }

                    throw new InvalidOperationException("A boundary did not form one planar region.");
                }

                return region;
            }
            finally
            {
                foreach (DBObject item in curves)
                {
                    item.Dispose();
                }
            }
        }

        // ------------------------------------------------------------------
        // Triangulation: hole bridging + shortest-diagonal ear clipping
        // ------------------------------------------------------------------

        private static List<int> MergeHoles(
            P3[] p, List<int> outer, List<List<int>> holes, double eps)
        {
            List<int> poly = outer;
            List<List<int>> pending = holes
                .OrderByDescending(h => h.Max(i => p[i].X)).ToList();
            while (pending.Count > 0)
            {
                List<int> hole = pending[0];
                pending.RemoveAt(0);

                int hi = 0;
                for (int k = 1; k < hole.Count; k++)
                {
                    if (p[hole[k]].X > p[hole[hi]].X ||
                        (p[hole[k]].X == p[hole[hi]].X && p[hole[k]].Y < p[hole[hi]].Y))
                    {
                        hi = k;
                    }
                }

                P3 target = p[hole[hi]];
                int pos = -1;
                foreach (int candidate in Enumerable.Range(0, poly.Count)
                             .OrderBy(i => Dist2(p[poly[i]], target)))
                {
                    if (BridgeVisible(p, poly, pending, hole, candidate, hi, eps))
                    {
                        pos = candidate;
                        break;
                    }
                }

                if (pos < 0)
                {
                    throw new InvalidOperationException(
                        "Could not connect a nested boundary to its outline.");
                }

                var merged = new List<int>(poly.Count + hole.Count + 2);
                for (int k = 0; k <= pos; k++)
                {
                    merged.Add(poly[k]);
                }

                for (int k = 0; k <= hole.Count; k++)
                {
                    merged.Add(hole[(hi + k) % hole.Count]);
                }

                for (int k = pos; k < poly.Count; k++)
                {
                    merged.Add(poly[k]);
                }

                poly = merged;
            }

            return poly;
        }

        private static bool BridgeVisible(
            P3[] p, List<int> poly, List<List<int>> pending, List<int> hole,
            int polyPos, int holePos, double eps)
        {
            int ida = poly[polyPos], idb = hole[holePos];
            P3 a = p[ida], b = p[idb];

            bool Blocked(List<int> ring)
            {
                for (int k = 0; k < ring.Count; k++)
                {
                    int u = ring[k], v = ring[(k + 1) % ring.Count];
                    if (u == ida || u == idb || v == ida || v == idb)
                    {
                        continue;
                    }

                    if (SegmentsIntersect(a, b, p[u], p[v], eps))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (Blocked(poly) || Blocked(hole) || pending.Any(Blocked))
            {
                return false;
            }

            var mid = new P3((a.X + b.X) / 2.0, (a.Y + b.Y) / 2.0, 0);
            return PointInRing(p, poly, mid) && !PointInRing(p, hole, mid);
        }

        private static List<int[]> Triangulate(P3[] p, List<int> poly, double eps)
        {
            int n = poly.Count;
            var prev = new int[n];
            var next = new int[n];
            var alive = new bool[n];
            var ear = new bool[n];
            for (int i = 0; i < n; i++)
            {
                prev[i] = (i + n - 1) % n;
                next[i] = (i + 1) % n;
                alive[i] = true;
            }

            bool IsEar(int i)
            {
                int ia = poly[prev[i]], ib = poly[i], ic = poly[next[i]];
                P3 a = p[ia], b = p[ib], c = p[ic];
                if (Cross2(a, b, c) <= eps)
                {
                    return false;
                }

                double minX = Math.Min(a.X, Math.Min(b.X, c.X));
                double maxX = Math.Max(a.X, Math.Max(b.X, c.X));
                double minY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
                double maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
                for (int j = 0; j < n; j++)
                {
                    if (!alive[j])
                    {
                        continue;
                    }

                    int id = poly[j];
                    if (id == ia || id == ib || id == ic)
                    {
                        continue;
                    }

                    P3 q = p[id];
                    if (q.X < minX || q.X > maxX || q.Y < minY || q.Y > maxY)
                    {
                        continue;
                    }

                    if (Cross2(a, b, q) >= -eps && Cross2(b, c, q) >= -eps &&
                        Cross2(c, a, q) >= -eps)
                    {
                        return false;
                    }
                }

                return true;
            }

            for (int i = 0; i < n; i++)
            {
                ear[i] = IsEar(i);
            }

            var tris = new List<int[]>(n);
            int remaining = n;
            bool justRecomputed = true;
            while (remaining > 3)
            {
                int best = -1;
                double bestLength = double.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    if (!alive[i] || !ear[i])
                    {
                        continue;
                    }

                    double length = Dist2(p[poly[prev[i]]], p[poly[next[i]]]);
                    if (length < bestLength)
                    {
                        bestLength = length;
                        best = i;
                    }
                }

                if (best < 0)
                {
                    if (justRecomputed)
                    {
                        throw new InvalidOperationException(
                            "Could not triangulate the sampled marking boundary.");
                    }

                    for (int i = 0; i < n; i++)
                    {
                        if (alive[i])
                        {
                            ear[i] = IsEar(i);
                        }
                    }

                    justRecomputed = true;
                    continue;
                }

                justRecomputed = false;
                int pv = prev[best], nx = next[best];
                tris.Add(new[] { poly[pv], poly[best], poly[nx] });
                alive[best] = false;
                remaining--;
                next[pv] = nx;
                prev[nx] = pv;
                ear[pv] = IsEar(pv);
                ear[nx] = IsEar(nx);
            }

            int first = Array.FindIndex(alive, x => x);
            int s = first, t = next[first], u = next[t];
            if (Cross2(p[poly[s]], p[poly[t]], p[poly[u]]) <= eps)
            {
                throw new InvalidOperationException("The final triangle is degenerate.");
            }

            tris.Add(new[] { poly[s], poly[t], poly[u] });
            return tris;
        }

        // ------------------------------------------------------------------
        // Small geometry helpers
        // ------------------------------------------------------------------

        private static double Cross2(P3 a, P3 b, P3 c)
        {
            return (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        }

        private static double SignedArea(P3[] ring)
        {
            double area = 0;
            // Work relative to the first vertex: absolute survey coordinates can
            // lose the entire area of a narrow marking in the shoelace products.
            for (int i = 1; i + 1 < ring.Length; i++)
            {
                area += Cross2(ring[0], ring[i], ring[i + 1]);
            }

            return area / 2.0;
        }

        private static double Dist(P3 a, P3 b)
        {
            return Math.Sqrt(Dist2(a, b));
        }

        private static double Dist2(P3 a, P3 b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        private static double DistanceToSegment(P3 pt, P3 a, P3 b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double lengthSquared = dx * dx + dy * dy;
            if (lengthSquared <= 0)
            {
                return Dist(pt, a);
            }

            double t = Math.Max(0, Math.Min(1,
                ((pt.X - a.X) * dx + (pt.Y - a.Y) * dy) / lengthSquared));
            double cx = a.X + t * dx, cy = a.Y + t * dy;
            return Math.Sqrt((pt.X - cx) * (pt.X - cx) + (pt.Y - cy) * (pt.Y - cy));
        }

        private static int Orient(P3 a, P3 b, P3 c, double eps)
        {
            double v = Cross2(a, b, c);
            return v > eps ? 1 : (v < -eps ? -1 : 0);
        }

        private static bool OnSegment(P3 a, P3 b, P3 c)
        {
            return c.X >= Math.Min(a.X, b.X) && c.X <= Math.Max(a.X, b.X) &&
                   c.Y >= Math.Min(a.Y, b.Y) && c.Y <= Math.Max(a.Y, b.Y);
        }

        /// <summary>Closed-segment intersection, touching and collinear overlap included.</summary>
        private static bool SegmentsIntersect(P3 a, P3 b, P3 c, P3 d, double eps)
        {
            int o1 = Orient(a, b, c, eps), o2 = Orient(a, b, d, eps);
            int o3 = Orient(c, d, a, eps), o4 = Orient(c, d, b, eps);
            if (o1 != o2 && o3 != o4)
            {
                return true;
            }

            return (o1 == 0 && OnSegment(a, b, c)) || (o2 == 0 && OnSegment(a, b, d)) ||
                   (o3 == 0 && OnSegment(c, d, a)) || (o4 == 0 && OnSegment(c, d, b));
        }

        private static bool PointInRing(P3[] p, List<int> ring, P3 pt)
        {
            bool inside = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                P3 a = p[ring[i]], b = p[ring[j]];
                if ((a.Y > pt.Y) != (b.Y > pt.Y) &&
                    pt.X < (b.X - a.X) * (pt.Y - a.Y) / (b.Y - a.Y) + a.X)
                {
                    inside = !inside;
                }
            }

            return inside;
        }

        private static bool HasSelfIntersection(P3[] ring, double eps)
        {
            int n = ring.Length;
            if (n > 4000)
            {
                return false;
            }

            for (int i = 0; i < n; i++)
            {
                P3 a = ring[i], b = ring[(i + 1) % n];
                double minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
                double minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
                for (int j = i + 2; j < n; j++)
                {
                    if (i == 0 && j == n - 1)
                    {
                        continue;
                    }

                    P3 c = ring[j], d = ring[(j + 1) % n];
                    if (Math.Max(c.X, d.X) < minX || Math.Min(c.X, d.X) > maxX ||
                        Math.Max(c.Y, d.Y) < minY || Math.Min(c.Y, d.Y) > maxY)
                    {
                        continue;
                    }

                    if (SegmentsIntersect(a, b, c, d, eps))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
