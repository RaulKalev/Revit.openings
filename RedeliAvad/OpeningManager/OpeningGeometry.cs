using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;

namespace RedeliAvad
{
    /// <summary>
    /// Geometry utilities shared by opening creation, validation and fixing.
    /// Kept intentionally simple (bounding boxes, centroids, direction vectors) so a more
    /// advanced implementation can be swapped in later without touching callers.
    /// </summary>
    /// <summary>How a tray crosses a host: where the opening's middle goes and how deep it is.</summary>
    internal sealed class Penetration
    {
        /// <summary>Middle of the crossing, before the PlacementSpec offset (host coordinates).</summary>
        public XYZ Center { get; set; }
        /// <summary>Host thickness along the tray, in feet.</summary>
        public double Thickness { get; set; }
        /// <summary>Tray goes up/down through a slab (or other host) instead of sideways through a wall.</summary>
        public bool Vertical { get; set; }
        /// <summary>Vertical crossings: horizontal unit vector across the tray width (null if unknown).</summary>
        public XYZ WidthDirection { get; set; }
    }

    internal static class OpeningGeometry
    {
        // ---------- solids / boxes ----------

        /// <summary>Largest solid of an element (instance geometry included), or null.</summary>
        public static Solid GetMainSolid(Element e)
        {
            if (e == null) return null;
            var opt = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            GeometryElement geo = null;
            try { geo = e.get_Geometry(opt); } catch { }
            if (geo == null) return null;

            Solid best = null;
            double maxV = 0.0;

            foreach (var obj in geo)
            {
                if (obj is Solid s && s.Volume > maxV) { best = s; maxV = s.Volume; }
                else if (obj is GeometryInstance gi)
                {
                    GeometryElement sym = null;
                    try { sym = gi.GetInstanceGeometry(); } catch { }
                    if (sym == null) continue;
                    foreach (var g in sym)
                    {
                        if (g is Solid ss && ss.Volume > maxV) { best = ss; maxV = ss.Volume; }
                    }
                }
            }
            return best;
        }

        /// <summary>
        /// Solid of a linked host element. Like <see cref="GetMainSolid"/>, but also reads elements that were
        /// imported or exported badly: IFC proxies and DirectShapes made of meshes (turned into a solid) and
        /// generic models made of several solids (united, so layered walls keep their full thickness).
        /// Native walls, beams and floors give the same solid as before.
        /// </summary>
        public static Solid GetHostSolid(Element e)
        {
            if (e == null) return null;
            var opt = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            GeometryElement geo = null;
            try { geo = e.get_Geometry(opt); } catch { }
            if (geo == null) return null;

            var solids = new List<Solid>();
            var meshes = new List<Mesh>();
            CollectGeometry(geo, solids, meshes);

            solids = solids.Where(x => x != null && x.Volume > 1e-9).OrderByDescending(x => x.Volume).ToList();
            var native = e is Wall || e is Floor || e is RoofBase ||
                         (e is FamilyInstance && HostCategories.IsWallOrBeam(e));
            if (solids.Count > 0)
            {
                if (native || solids.Count == 1) return solids[0];
                return UniteOrLargest(solids);
            }

            // Only meshes (typical for IFC links and DirectShapes): build closed solids from them.
            var fromMeshes = meshes.Select(MeshToSolid).Where(x => x != null && x.Volume > 1e-9)
                                   .OrderByDescending(x => x.Volume).ToList();
            if (fromMeshes.Count == 0) return null;
            return fromMeshes.Count == 1 ? fromMeshes[0] : UniteOrLargest(fromMeshes);
        }

        private static void CollectGeometry(GeometryElement geo, List<Solid> solids, List<Mesh> meshes)
        {
            foreach (var obj in geo)
            {
                if (obj is Solid s) solids.Add(s);
                else if (obj is Mesh m) meshes.Add(m);
                else if (obj is GeometryInstance gi)
                {
                    GeometryElement sym = null;
                    try { sym = gi.GetInstanceGeometry(); } catch { }
                    if (sym != null) CollectGeometry(sym, solids, meshes);
                }
            }
        }

        private static Solid UniteOrLargest(List<Solid> solids)
        {
            var result = solids[0];
            for (int i = 1; i < solids.Count && i < 50; i++)
            {
                try
                {
                    var u = BooleanOperationsUtils.ExecuteBooleanOperation(result, solids[i], BooleanOperationsType.Union);
                    if (u != null && u.Volume >= result.Volume - 1e-9) result = u;
                }
                catch { /* keep what we have */ }
            }
            return result;
        }

        /// <summary>Closed triangle mesh → solid; null when the mesh is open or too large.</summary>
        public static Solid MeshToSolid(Mesh mesh)
        {
            if (mesh == null || mesh.NumTriangles < 4 || mesh.NumTriangles > 20000) return null;
            try
            {
                var b = new TessellatedShapeBuilder();
                b.OpenConnectedFaceSet(true);
                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    var tri = mesh.get_Triangle(i);
                    var pts = new List<XYZ> { tri.get_Vertex(0), tri.get_Vertex(1), tri.get_Vertex(2) };
                    b.AddFace(new TessellatedFace(pts, ElementId.InvalidElementId));
                }
                b.CloseConnectedFaceSet();
                b.Target = TessellatedShapeBuilderTarget.Solid;
                b.Fallback = TessellatedShapeBuilderFallback.Abort;
                b.Build();
                var r = b.GetBuildResult();
                if (r == null || r.Outcome == TessellatedShapeBuilderOutcome.Nothing) return null;
                return r.GetGeometricalObjects().OfType<Solid>().OrderByDescending(x => x.Volume).FirstOrDefault();
            }
            catch { return null; }
        }

        public static BoundingBoxXYZ ComputeBoundingBox(Solid s)
        {
            var bb = new BoundingBoxXYZ
            {
                Min = new XYZ(double.MaxValue, double.MaxValue, double.MaxValue),
                Max = new XYZ(double.MinValue, double.MinValue, double.MinValue)
            };

            foreach (Face f in s.Faces)
            {
                Mesh mesh = null;
                try { mesh = f.Triangulate(); } catch { }
                if (mesh == null) continue;
                var n = mesh.Vertices.Count;
                for (int i = 0; i < n; i++)
                {
                    var v = mesh.Vertices[i];
                    bb.Min = new XYZ(Math.Min(bb.Min.X, v.X), Math.Min(bb.Min.Y, v.Y), Math.Min(bb.Min.Z, v.Z));
                    bb.Max = new XYZ(Math.Max(bb.Max.X, v.X), Math.Max(bb.Max.Y, v.Y), Math.Max(bb.Max.Z, v.Z));
                }
            }
            return bb;
        }

        public static bool BboxIntersects(BoundingBoxXYZ a, BoundingBoxXYZ b)
        {
            if (a == null || b == null) return false;
            return !(a.Max.X < b.Min.X || a.Min.X > b.Max.X ||
                     a.Max.Y < b.Min.Y || a.Min.Y > b.Max.Y ||
                     a.Max.Z < b.Min.Z || a.Min.Z > b.Max.Z);
        }

        /// <summary>Axis-aligned box of the 8 transformed corners (for linked-model elements).</summary>
        public static BoundingBoxXYZ TransformBoundingBox(BoundingBoxXYZ bb, Transform t)
        {
            if (bb == null) return null;
            if (t == null || t.IsIdentity) return bb;

            var pts = new List<XYZ>
            {
                new XYZ(bb.Min.X, bb.Min.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z),
                new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z),
                new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Max.Y, bb.Max.Z)
            };

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            foreach (var p in pts)
            {
                var q = t.OfPoint(p);
                minX = Math.Min(minX, q.X); minY = Math.Min(minY, q.Y); minZ = Math.Min(minZ, q.Z);
                maxX = Math.Max(maxX, q.X); maxY = Math.Max(maxY, q.Y); maxZ = Math.Max(maxZ, q.Z);
            }
            return new BoundingBoxXYZ { Min = new XYZ(minX, minY, minZ), Max = new XYZ(maxX, maxY, maxZ) };
        }

        /// <summary>Element bounding box in host-document coordinates (model box + optional link transform).</summary>
        public static BoundingBoxXYZ GetElementBox(Element e, Transform toHost)
        {
            if (e == null) return null;
            BoundingBoxXYZ bb = null;
            try { bb = e.get_BoundingBox(null); } catch { }
            if (bb == null) return null;
            return TransformBoundingBox(bb, toHost);
        }

        public static XYZ BoxCenter(BoundingBoxXYZ bb)
        {
            if (bb == null) return null;
            return (bb.Min + bb.Max) * 0.5;
        }

        public static BoundingBoxXYZ UnionBox(BoundingBoxXYZ a, BoundingBoxXYZ b)
        {
            if (a == null) return b;
            if (b == null) return a;
            return new BoundingBoxXYZ
            {
                Min = new XYZ(Math.Min(a.Min.X, b.Min.X), Math.Min(a.Min.Y, b.Min.Y), Math.Min(a.Min.Z, b.Min.Z)),
                Max = new XYZ(Math.Max(a.Max.X, b.Max.X), Math.Max(a.Max.Y, b.Max.Y), Math.Max(a.Max.Z, b.Max.Z))
            };
        }

        // ---------- element info ----------

        /// <summary>Location point of an element in host coordinates (LocationPoint, curve midpoint or bbox center).</summary>
        public static XYZ GetLocationPoint(Element e, Transform toHost)
        {
            if (e == null) return null;
            XYZ p = null;
            var lp = e.Location as LocationPoint;
            if (lp != null) p = lp.Point;
            else
            {
                var lc = e.Location as LocationCurve;
                if (lc != null && lc.Curve != null) p = lc.Curve.Evaluate(0.5, true);
            }
            if (p == null) p = BoxCenter(GetElementBox(e, null));
            if (p == null) return null;
            return (toHost == null || toHost.IsIdentity) ? p : toHost.OfPoint(p);
        }

        /// <summary>Normalized run direction of a curve-based element in host coordinates, or null.</summary>
        public static XYZ GetDirection(Element e, Transform toHost)
        {
            var lc = e?.Location as LocationCurve;
            if (lc == null || lc.Curve == null) return null;
            XYZ dir;
            try { dir = lc.Curve.GetEndPoint(1) - lc.Curve.GetEndPoint(0); }
            catch { return null; }
            if (dir.GetLength() < 1e-9) return null;
            if (toHost != null && !toHost.IsIdentity) dir = toHost.OfVector(dir);
            return dir.Normalize();
        }

        /// <summary>True when the penetration is vertical (through floors/roofs) rather than horizontal (through walls).</summary>
        public static bool IsVerticalPenetration(XYZ sourceDirection, string hostCategory)
        {
            if (sourceDirection != null && sourceDirection.GetLength() > 1e-9)
                return Math.Abs(sourceDirection.Normalize().Z) > 0.7;

            if (!string.IsNullOrEmpty(hostCategory))
            {
                var c = hostCategory.ToLowerInvariant();
                if (c.Contains("floor") || c.Contains("roof") || c.Contains("ceiling") ||
                    c.Contains("põrand") || c.Contains("katus") || c.Contains("lagi"))
                    return true;
            }
            return false;
        }

        // ---------- penetration point ----------

        /// <summary>
        /// Expected penetration point (see <see cref="ComputePenetration"/>), with both elements read fresh.
        /// For horizontal trays through walls and beams it falls back to the midpoint of the source curve clipped
        /// by the host box, as before. Returns null when the elements no longer cross.
        /// </summary>
        public static XYZ ComputeExpectedPenetrationPoint(Element source, Transform sourceToHost, Element host, Transform hostToHost)
        {
            var srcSolid = GetTransformedSolid(source, sourceToHost);
            var hostSolid = GetTransformedHostSolid(host, hostToHost);

            if (srcSolid != null && hostSolid != null)
            {
                var a = ComputeBoundingBox(srcSolid);
                var b = ComputeBoundingBox(hostSolid);
                if (!BboxIntersects(a, b)) return null;

                var pen = ComputePenetration(source, srcSolid, sourceToHost, host, hostSolid);
                if (pen != null) return pen.Center;
                if (HostCategories.NeedsPlateCheck(host) || IsVerticalSource(source, sourceToHost)) return null;
            }

            // Fallback (walls/beams): clip the source location curve by the host box and take the midpoint.
            var hostBox = GetElementBox(host, hostToHost);
            var lc = source?.Location as LocationCurve;
            if (hostBox != null && lc != null && lc.Curve != null)
            {
                var clipped = ClipCurvePointsByBox(lc.Curve, sourceToHost, hostBox);
                if (clipped.Count > 0)
                {
                    double x = clipped.Average(p => p.X);
                    double y = clipped.Average(p => p.Y);
                    double z = clipped.Average(p => p.Z);
                    return new XYZ(x, y, z);
                }
            }
            return null;
        }

        /// <summary>Host thickness through which the opening goes, in feet; NaN when unavailable.</summary>
        public static double MeasureIntersectionThickness(Element source, Transform sourceToHost, Element host, Transform hostToHost)
        {
            var srcSolid = GetTransformedSolid(source, sourceToHost);
            var hostSolid = GetTransformedHostSolid(host, hostToHost);
            if (srcSolid == null || hostSolid == null) return double.NaN;
            var pen = ComputePenetration(source, srcSolid, sourceToHost, host, hostSolid);
            return pen != null ? pen.Thickness : double.NaN;
        }

        public static bool IsVerticalSource(Element source, Transform sourceToHost)
        {
            var d = GetDirection(source, sourceToHost);
            return d != null && Math.Abs(d.Z) > VerticalZ;
        }

        /// <summary>A tray whose run is steeper than this (|dir.Z|) goes through slabs, not walls.</summary>
        public const double VerticalZ = 0.7;

        /// <summary>
        /// Where and how a tray crosses a host. Rules, in order:
        ///  - Horizontal tray through a wall or beam: the original behaviour — centre of the tray/host overlap,
        ///    thickness = its smaller plan extent.
        ///  - Anything else (vertical trays, slabs, generic models, walls exported as other categories): the tray
        ///    must come into the host from outside, and the host must be plate-like along the tray (at most
        ///    <see cref="HostCategories.MaxPlateThicknessMm"/> thick there). The opening spans the host's full
        ///    thickness along the tray and is centred in it, so a riser split at the slab still gets one opening.
        /// Returns null when the elements don't cross (or only touch / run along each other).
        /// </summary>
        public static Penetration ComputePenetration(Element source, Solid srcSolid, Transform sourceToHost, Element host, Solid hostSolid)
        {
            if (srcSolid == null || hostSolid == null) return null;
            Solid inter = null;
            try { inter = BooleanOperationsUtils.ExecuteBooleanOperation(srcSolid, hostSolid, BooleanOperationsType.Intersect); }
            catch { /* robustly ignore */ }
            if (inter == null || inter.Volume <= 1e-12) return null;

            var centroid = SafeCentroid(inter);
            if (centroid == null) return null;
            var ibb = ComputeBoundingBox(inter);
            double dx = ibb.Max.X - ibb.Min.X, dy = ibb.Max.Y - ibb.Min.Y;

            var dir = GetDirection(source, sourceToHost);
            var vertical = dir != null ? Math.Abs(dir.Z) > VerticalZ : HostCategories.IsFloorLike(host);

            if (!vertical && !HostCategories.NeedsPlateCheck(host))
                return new Penetration { Center = centroid, Thickness = Math.Min(dx, dy), Vertical = false };

            XYZ axis;
            if (vertical) axis = XYZ.BasisZ;
            else if (dir != null && new XYZ(dir.X, dir.Y, 0).GetLength() > 1e-6) axis = new XYZ(dir.X, dir.Y, 0).Normalize();
            else axis = dx < dy ? XYZ.BasisX : XYZ.BasisY;

            var c0 = centroid.DotProduct(axis);
            var span = HostSpanAlong(hostSolid, centroid, axis) ?? ProjectSpan(inter, axis);
            var srcSpan = ProjectSpan(srcSolid, axis);
            if (span == null || srcSpan == null) return null;
            double lo = span.Item1, hi = span.Item2;

            // The tray must enter from outside: a tray lying on a slab or running inside an element isn't a crossing.
            var tol = MmToFeet(2.0);
            if (!(srcSpan.Item1 < lo - tol || srcSpan.Item2 > hi + tol)) return null;

            var thickness = hi - lo;
            if (thickness <= MmToFeet(1.0) || thickness > MmToFeet(HostCategories.MaxPlateThicknessMm)) return null;

            return new Penetration
            {
                Center = centroid + axis * ((lo + hi) / 2.0 - c0),
                Thickness = thickness,
                Vertical = vertical,
                WidthDirection = vertical ? GetWidthDirection(source, sourceToHost, inter) : null
            };
        }

        /// <summary>
        /// Extent (min, max of p·axis) of the host along a line through <paramref name="through"/>: a thin probe
        /// prism is cut by the host and the piece containing the point is measured. Null when the probe misses.
        /// </summary>
        private static Tuple<double, double> HostSpanAlong(Solid host, XYZ through, XYZ axis)
        {
            try
            {
                var hb = host.GetBoundingBox();
                var L = (hb.Max - hb.Min).GetLength() + 1.0;
                var u = axis.CrossProduct(Math.Abs(axis.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX).Normalize();
                var v = axis.CrossProduct(u).Normalize();
                var h = MmToFeet(1.0);
                var o = through - axis * L;
                var p0 = o - u * h - v * h; var p1 = o + u * h - v * h;
                var p2 = o + u * h + v * h; var p3 = o - u * h + v * h;
                var loop = new CurveLoop();
                loop.Append(Line.CreateBound(p0, p1));
                loop.Append(Line.CreateBound(p1, p2));
                loop.Append(Line.CreateBound(p2, p3));
                loop.Append(Line.CreateBound(p3, p0));
                var probe = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, axis, 2.0 * L);
                var cut = BooleanOperationsUtils.ExecuteBooleanOperation(probe, host, BooleanOperationsType.Intersect);
                if (cut == null || cut.Volume <= 1e-12) return null;

                IList<Solid> pieces;
                try { pieces = SolidUtils.SplitVolumes(cut); } catch { pieces = new List<Solid> { cut }; }

                var c0 = through.DotProduct(axis);
                Tuple<double, double> best = null;
                double bestGap = double.MaxValue;
                foreach (var piece in pieces)
                {
                    var sp = ProjectSpan(piece, axis);
                    if (sp == null) continue;
                    var gap = c0 < sp.Item1 ? sp.Item1 - c0 : (c0 > sp.Item2 ? c0 - sp.Item2 : 0.0);
                    if (gap < bestGap) { bestGap = gap; best = sp; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>(min, max) of p·axis over the solid's vertices.</summary>
        private static Tuple<double, double> ProjectSpan(Solid s, XYZ axis)
        {
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (Face f in s.Faces)
            {
                Mesh m = null;
                try { m = f.Triangulate(); } catch { }
                if (m == null) continue;
                for (int i = 0; i < m.Vertices.Count; i++)
                {
                    var d = m.Vertices[i].DotProduct(axis);
                    if (d < lo) lo = d;
                    if (d > hi) hi = d;
                }
            }
            return lo <= hi ? Tuple.Create(lo, hi) : null;
        }

        /// <summary>
        /// Horizontal unit vector across a vertical tray's width (from its rectangular connector), checked against
        /// the tray's plan extents so width and height are never swapped. Null when unknown.
        /// </summary>
        public static XYZ GetWidthDirection(Element source, Transform sourceToHost, Solid overlap = null)
        {
            XYZ w = null;
            try
            {
                ConnectorManager cm = (source as MEPCurve)?.ConnectorManager ?? (source as FamilyInstance)?.MEPModel?.ConnectorManager;
                if (cm != null)
                {
                    foreach (Connector c in cm.Connectors)
                    {
                        if (c.Shape != ConnectorProfileType.Rectangular) continue;
                        var x = c.CoordinateSystem.BasisX;
                        if (sourceToHost != null && !sourceToHost.IsIdentity) x = sourceToHost.OfVector(x);
                        var flat = new XYZ(x.X, x.Y, 0);
                        if (flat.GetLength() > 0.5) { w = flat.Normalize(); break; }
                    }
                }
            }
            catch { }

            var widthFt = GetDoubleParam(source, "Width");
            var heightFt = GetDoubleParam(source, "Height");
            if (overlap == null && IsVerticalSource(source, sourceToHost))
                overlap = GetTransformedSolid(source, sourceToHost); // a riser's own plan extents are width × height
            if (overlap == null || double.IsNaN(widthFt) || double.IsNaN(heightFt) || Math.Abs(widthFt - heightFt) < MmToFeet(5))
                return w;

            // Measure the overlap across w and across the other horizontal direction; swap if they don't match.
            if (w == null) w = XYZ.BasisX;
            var across = XYZ.BasisZ.CrossProduct(w).Normalize();
            var sw = ProjectSpan(overlap, w);
            var sa = ProjectSpan(overlap, across);
            if (sw == null || sa == null) return w;
            var ew = sw.Item2 - sw.Item1;
            var ea = sa.Item2 - sa.Item1;
            var fits = Math.Abs(ew - widthFt) + Math.Abs(ea - heightFt);
            var swapped = Math.Abs(ew - heightFt) + Math.Abs(ea - widthFt);
            return swapped < fits ? across : w;
        }

        public static Solid GetTransformedHostSolid(Element e, Transform t)
        {
            var s = GetHostSolid(e);
            if (s == null || s.Volume <= 1e-9) return null;
            if (t == null || t.IsIdentity) return s;
            try { return SolidUtils.CreateTransformed(s, t); }
            catch { return null; }
        }

        // ---------- opening instance: size + orientation ----------

        /// <summary>
        /// Writes the opening size. Width runs across the tray, Height across the tray's height, Depth through the
        /// host. The built-in Ava is a box (Width = local Y, Height = Z, Depth = local X, origin in the middle), so a
        /// vertical opening through a slab stores the tray height in Depth and the slab thickness in Height.
        /// Round openings take their diameter from the type and only get Depth.
        /// </summary>
        public static void SetOpeningSize(FamilyInstance fi, PlacementSpec spec, double widthFt, double heightFt, double depthFt)
        {
            var round = spec != null && spec.IsRound;
            var vertical = spec != null && spec.Vertical;
            if (!round)
            {
                if (widthFt > 1e-6) SetDoubleParam(fi, "Width", widthFt);
                if (heightFt > 1e-6) SetDoubleParam(fi, vertical ? "Depth" : "Height", heightFt);
            }
            if (depthFt > 1e-6) SetDoubleParam(fi, (vertical && !round) ? "Height" : "Depth", depthFt);
        }

        /// <summary>Reads the opening size in the same terms as <see cref="SetOpeningSize"/> (feet, NaN if missing).</summary>
        public static void ReadOpeningSize(FamilyInstance fi, PlacementSpec spec, out double widthFt, out double heightFt, out double depthFt)
        {
            var vertical = spec != null && spec.Vertical && !spec.IsRound;
            widthFt = GetDoubleParam(fi, "Width");
            heightFt = GetDoubleParam(fi, vertical ? "Depth" : "Height");
            depthFt = GetDoubleParam(fi, vertical ? "Height" : "Depth");
        }

        /// <summary>
        /// Turns a freshly placed opening (no rotation yet) to its tray: horizontal openings face along the run,
        /// vertical ones put their Width across the tray width.
        /// </summary>
        public static void OrientOpening(Document doc, FamilyInstance fi, XYZ pivot, Element source, Transform sourceToHost, PlacementSpec spec)
        {
            double angle;
            if (spec != null && spec.Vertical)
            {
                if (spec.IsRound) return;
                var w = GetWidthDirection(source, sourceToHost);
                if (w == null) return;
                angle = Math.Atan2(w.Y, w.X) - Math.PI / 2.0; // local Y (Width) → across the tray
            }
            else
            {
                var dir = GetDirection(source, sourceToHost);
                if (dir == null || Math.Abs(dir.Z) >= 0.99) return;
                angle = Math.Atan2(dir.Y, dir.X);
            }
            if (Math.Abs(angle) < 1e-9) return;
            var axis = Line.CreateBound(pivot, pivot + XYZ.BasisZ);
            try { ElementTransformUtils.RotateElement(doc, fi.Id, axis, angle); } catch { }
        }

        public static Solid GetTransformedSolid(Element e, Transform t)
        {
            var s = GetMainSolid(e);
            if (s == null || s.Volume <= 1e-9) return null;
            if (t == null || t.IsIdentity) return s;
            try { return SolidUtils.CreateTransformed(s, t); }
            catch { return null; }
        }

        public static XYZ SafeCentroid(Solid s)
        {
            try { return s.ComputeCentroid(); }
            catch { /* fall back to average of mesh verts */ }

            var pts = new List<XYZ>();
            foreach (Face f in s.Faces)
            {
                Mesh m = null;
                try { m = f.Triangulate(); } catch { }
                if (m == null) continue;
                var n = m.Vertices.Count;
                for (int i = 0; i < n; i++) pts.Add(m.Vertices[i]);
            }
            if (pts.Count == 0) return null;
            return new XYZ(pts.Average(p => p.X), pts.Average(p => p.Y), pts.Average(p => p.Z));
        }

        private static List<XYZ> ClipCurvePointsByBox(Curve curve, Transform toHost, BoundingBoxXYZ box)
        {
            var result = new List<XYZ>();
            try
            {
                const int steps = 64;
                for (int i = 0; i <= steps; i++)
                {
                    var p = curve.Evaluate(i / (double)steps, true);
                    if (toHost != null && !toHost.IsIdentity) p = toHost.OfPoint(p);
                    if (p.X >= box.Min.X && p.X <= box.Max.X &&
                        p.Y >= box.Min.Y && p.Y <= box.Max.Y &&
                        p.Z >= box.Min.Z && p.Z <= box.Max.Z)
                        result.Add(p);
                }
            }
            catch { }
            return result;
        }

        // ---------- geometry signatures ----------

        /// <summary>
        /// Change-detection signature of a source/host element: rounded bounding box, location,
        /// direction and size parameters. Not security related — SHA256 is used purely as a
        /// compact stable digest.
        /// </summary>
        public static string ComputeElementSignature(Element e, Transform toHost)
        {
            if (e == null) return "";
            var sb = new StringBuilder();

            var bb = GetElementBox(e, toHost);
            if (bb != null) { AppendXyz(sb, bb.Min); AppendXyz(sb, bb.Max); }

            var p = GetLocationPoint(e, toHost);
            if (p != null) AppendXyz(sb, p);

            var dir = GetDirection(e, toHost);
            if (dir != null) AppendXyz(sb, dir);

            AppendParam(sb, e, "Width");
            AppendParam(sb, e, "Height");
            AppendParam(sb, e, "Diameter");

            return Sha256Hex(sb.ToString());
        }

        /// <summary>
        /// Signature of the opening instance itself: insertion point + Width/Height/Depth parameters.
        /// Deliberately avoids bounding boxes so it can be computed right after creation without regeneration.
        /// </summary>
        public static string ComputeOpeningSignature(FamilyInstance fi)
        {
            if (fi == null) return "";
            var sb = new StringBuilder();

            var lp = fi.Location as LocationPoint;
            if (lp != null) AppendXyz(sb, lp.Point);

            AppendParam(sb, fi, "Width");
            AppendParam(sb, fi, "Height");
            AppendParam(sb, fi, "Depth");
            AppendParam(sb, fi, "Diameter");

            try { if (lp != null) sb.Append(RoundMm(lp.Rotation * 1000.0)); } catch { }

            return Sha256Hex(sb.ToString());
        }

        private static void AppendParam(StringBuilder sb, Element e, string name)
        {
            try
            {
                var p = e.LookupParameter(name);
                if (p != null && p.StorageType == StorageType.Double)
                    sb.Append('|').Append(RoundMm(FeetToMm(p.AsDouble())).ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

        private static void AppendXyz(StringBuilder sb, XYZ p)
        {
            sb.Append('|').Append(RoundMm(FeetToMm(p.X)).ToString(CultureInfo.InvariantCulture))
              .Append(';').Append(RoundMm(FeetToMm(p.Y)).ToString(CultureInfo.InvariantCulture))
              .Append(';').Append(RoundMm(FeetToMm(p.Z)).ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>Round to 0.5 mm to suppress floating point noise between validations.</summary>
        private static double RoundMm(double mm) => Math.Round(mm * 2.0, MidpointRounding.AwayFromZero) / 2.0;

        private static string Sha256Hex(string input)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        // ---------- units + XYZ serialization ----------

        public static double FeetToMm(double feet) => UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters);
        public static double MmToFeet(double mm) => UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static string XyzToString(XYZ p)
        {
            if (p == null) return "";
            return p.X.ToString("R", CultureInfo.InvariantCulture) + ";" +
                   p.Y.ToString("R", CultureInfo.InvariantCulture) + ";" +
                   p.Z.ToString("R", CultureInfo.InvariantCulture);
        }

        public static XYZ TryParseXyz(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var parts = s.Split(';');
            if (parts.Length != 3) return null;
            double x, y, z;
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out z))
                return new XYZ(x, y, z);
            return null;
        }

        public static double GetDoubleParam(Element e, string name)
        {
            var p = e?.LookupParameter(name);
            if (p == null || p.StorageType != StorageType.Double) return double.NaN;
            try { return p.AsDouble(); } catch { return double.NaN; }
        }

        public static void SetDoubleParam(Element e, string name, double value)
        {
            var p = e?.LookupParameter(name);
            if (p == null || p.IsReadOnly || p.StorageType != StorageType.Double) return;
            try { p.Set(value); } catch { /* ignore */ }
        }
    }
}
