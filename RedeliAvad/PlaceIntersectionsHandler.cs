using System;
using System.Linq;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure; // <-- fixes CS0103
using Autodesk.Revit.UI;

namespace RedeliAvad
{
    public class PlaceIntersectionsHandler : IExternalEventHandler
    {
        public UIDocument UiDoc { get; set; }
        public RevitLinkInstance SelectedLink { get; set; }

        /// <summary>Custom family type from Settings; null = use the built-in Ava / Ava_Umar families.</summary>
        public FamilySymbol Symbol { get; set; }
        public OpeningShapeKind Shape { get; set; } = OpeningShapeKind.Rectangular;
        public OpeningAlignment Alignment { get; set; } = OpeningAlignment.Bottom;
        /// <summary>Bottom alignment: clearance below the tray (0 = flush with the tray bottom).</summary>
        public double BelowMm { get; set; }
        public double RoundDiameterMm { get; set; } = 110;
        public int RoundCount { get; set; } = 1;
        /// <summary>Gap between round openings that don't fit the tray width (0 = side by side, touching).</summary>
        public double RoundGapMm { get; set; }

        public bool SkipDuplicates { get; set; }
        public double ProximityTol { get; set; } = 5.0 / 304.8; // ~5 mm
        public double ExtWidth { get; set; } = 0.0; // feet, per side
        public double ExtDepth { get; set; } = 0.0; // feet, per side
        public double ExtHeight { get; set; } = 0.0; // feet, per side (above only when bottom-aligned)
        public ICollection<ElementId> SelectedTrayIds { get; set; }
        public bool UseSelectedOnly { get; set; } = false;

        /// <summary>Saved into the project inside the placement transaction (no extra undo step).</summary>
        public ProjectSettings SettingsToStore { get; set; }

        /// <summary>Inline result/error reporter (the window's result line); falls back to a TaskDialog.</summary>
        public Action<string, bool> Report { get; set; }

        /// <summary>Called after a run that created openings (the window refreshes the manager badge).</summary>
        public Action Placed { get; set; }

        private void Notify(string text, bool isError)
        {
            if (Report != null) Report(text, isError);
            else TaskDialog.Show("RedeliAvad", text);
        }

        public void Execute(UIApplication app)
        {
            try
            {
                Run();
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Placement failed", ex);
                Notify(L.T("Avade loomine ebaõnnestus: ") + ex.Message, true);
            }
            finally
            {
                // Reset so an aborted "selected only" run never leaks into the next "all" run.
                UseSelectedOnly = false;
                SelectedTrayIds = null;
            }
        }

        private void Run()
        {
            if (UiDoc == null || SelectedLink == null) return;

            var doc = UiDoc.Document;
            var linkDoc = SelectedLink.GetLinkDocument();
            if (linkDoc == null)
            {
                Notify(L.T("Valitud lingitud mudel ei ole laaditud."), true);
                return;
            }

            var linkToHost = SelectedLink.GetTotalTransform();

            // 1) Host cable trays -> solids
            IEnumerable<Element> trayElems;

            if (UseSelectedOnly && SelectedTrayIds != null && SelectedTrayIds.Count > 0)
            {
                trayElems = SelectedTrayIds
                    .Select(id => doc.GetElement(id))
                    .Where(e => e != null &&
                                (e.IsCategory(BuiltInCategory.OST_CableTray) ||
                                 e.IsCategory(BuiltInCategory.OST_CableTrayFitting)));
            }
            else
            {
                var f = new LogicalOrFilter(
                    new ElementCategoryFilter(BuiltInCategory.OST_CableTray),
                    new ElementCategoryFilter(BuiltInCategory.OST_CableTrayFitting));

                trayElems = new FilteredElementCollector(doc)
                    .WherePasses(f)
                    .WhereElementIsNotElementType()
                    .ToElements();
            }

            var traySolids = new List<(Element Tray, Solid Solid)>();
            foreach (var e in trayElems)
            {
                var s = GetMainSolid(e);
                if (s != null && s.Volume > 1e-9) traySolids.Add((e, s));
            }

            if (traySolids.Count == 0)
            {
                Notify(UseSelectedOnly
                    ? L.T("Valikust ei leitud kaablirenne ega -ühendusi.")
                    : L.T("Selles mudelis ei ole kaablirenne. Avad luuakse selle faili kaablirennidele, mitte lingitud mudeli omadele."), true);
                return;
            }

            // 2) Link walls + structural framing -> solids (transformed to host)
            var hostFilter = new LogicalOrFilter(
                new ElementCategoryFilter(BuiltInCategory.OST_Walls),
                new ElementCategoryFilter(BuiltInCategory.OST_StructuralFraming));

            var hostElements = new FilteredElementCollector(linkDoc)
                .WherePasses(hostFilter)
                .WhereElementIsNotElementType()
                .ToElements()
                .ToList();

            if (hostElements.Count == 0)
            {
                // Fallback for quirky IFC categorization
                hostElements = new FilteredElementCollector(linkDoc)
                    .WhereElementIsNotElementType()
                    .ToElements()
                    .Where(el => el.IsCategory(BuiltInCategory.OST_Walls) ||
                                 el.IsCategory(BuiltInCategory.OST_StructuralFraming))
                    .ToList();
            }

            var hostSolids = new List<(Element Host, Solid Solid)>();
            foreach (var w in hostElements)
            {
                var s = GetMainSolid(w);
                if (s == null || s.Volume <= 1e-9) continue;
                var st = SolidUtils.CreateTransformed(s, linkToHost);
                if (st != null && st.Volume > 1e-9) hostSolids.Add((w, st));
            }

            if (hostSolids.Count == 0)
            {
                Notify(L.T("Lingitud mudelist ei leitud seinu ega talasid. Kontrolli, kas valisid õige mudeli."), true);
                return;
            }

            // 3) Intersect and place
            var newlyPlaced = new List<ElementId>();
            var placed = 0;
            var duplicates = 0;
            var pointsPlaced = new List<XYZ>();
            var isRound = Shape == OpeningShapeKind.Round;
            var count = isRound ? Math.Max(1, RoundCount) : 1;

            using (var t = new Transaction(doc, L.T("RedeliAvad – loo avad")))
            {
                t.Start();

                var symbol = ResolveSymbol(doc);
                if (symbol == null)
                {
                    t.RollBack();
                    Notify(L.T("Ava perekonda ei õnnestunud laadida. Vali oma perekond seadetes."), true);
                    return;
                }
                if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }

                // Existing openings of this family (any type) – cross-run duplicate avoidance.
                var existingPts = GetExistingInstancePoints(doc, symbol);

                foreach (var (tray, traySolid) in traySolids)
                {
                    var trayB = ComputeBoundingBox(traySolid);
                    var trayWidth = GetDoubleParam(tray, "Width");
                    var trayHeight = GetDoubleParam(tray, "Height");
                    var trayWidthMm = double.IsNaN(trayWidth) ? 0.0 : OpeningGeometry.FeetToMm(trayWidth);
                    var trayHeightMm = double.IsNaN(trayHeight) ? 0.0 : OpeningGeometry.FeetToMm(trayHeight);
                    var trayDir = OpeningGeometry.GetDirection(tray, null);
                    var rowOffsets = PlacementSpec.RowOffsetsMm(trayWidthMm, count, isRound ? RoundDiameterMm : 0.0, RoundGapMm);

                    foreach (var (hostElem, hostS) in hostSolids)
                    {
                        var wallB = ComputeBoundingBox(hostS);
                        if (!BboxIntersects(trayB, wallB)) continue;

                        Solid intersect = null;
                        try
                        {
                            intersect = BooleanOperationsUtils.ExecuteBooleanOperation(
                                traySolid, hostS, BooleanOperationsType.Intersect);
                        }
                        catch { /* robustly ignore */ }

                        if (intersect == null || intersect.Volume <= 1e-12) continue;

                        var trayCenter = SafeCentroid(intersect);
                        if (trayCenter == null) continue;

                        // Wall thickness from the intersection (plan thickness).
                        var ibb = ComputeBoundingBox(intersect);
                        double wallThickness = Math.Min(ibb.Max.X - ibb.Min.X, ibb.Max.Y - ibb.Min.Y); // feet

                        for (int i = 0; i < count; i++)
                        {
                            var spec = BuildSpec(i, count, isRound ? rowOffsets[i] : 0.0);
                            var pt = trayCenter + spec.CenterOffset(trayHeightMm, trayDir);

                            if (SkipDuplicates && pointsPlaced.Any(p => p.DistanceTo(pt) <= ProximityTol))
                            {
                                duplicates++;
                                continue;
                            }
                            if (existingPts.Any(p => p.DistanceTo(pt) <= ProximityTol))
                            {
                                duplicates++;
                                continue;
                            }

                            Level level = TryGetElementLevel(doc, tray) ?? TryNearestLevel(doc, pt);

                            var fi = (level != null)
                                ? doc.Create.NewFamilyInstance(pt, symbol, level, StructuralType.NonStructural)
                                : doc.Create.NewFamilyInstance(pt, symbol, StructuralType.NonStructural);

                            PlacementHelpers.SetLevelAndOffset(fi, level ?? TryNearestLevel(doc, pt), pt.Z);
                            TryRotateToTrayDirection(doc, tray, fi, pt);

                            // Width  = tray width  + 2 × width clearance
                            // Depth  = wall thickness + 2 × depth clearance
                            // Height = tray height + clearance above + clearance below
                            double newDepth = wallThickness + 2.0 * ExtDepth;
                            double newWidth, newHeight;
                            if (isRound)
                            {
                                newWidth = newHeight = OpeningGeometry.MmToFeet(spec.DiameterMm);
                            }
                            else
                            {
                                newWidth = (double.IsNaN(trayWidth) ? 0.0 : trayWidth) + 2.0 * ExtWidth;
                                newHeight = OpeningGeometry.MmToFeet(spec.HeightForTrayMm(trayHeightMm));
                                SetDoubleParam(fi, "Width", newWidth);
                                SetDoubleParam(fi, "Height", newHeight);
                            }
                            SetDoubleParam(fi, "Depth", newDepth);

                            // Persist opening ↔ source ↔ host so the Opening Manager can validate/fix it later.
                            try
                            {
                                OpeningLinkStorage.SaveNewLink(doc, fi, tray, hostElem, SelectedLink, pt,
                                    newWidth, newHeight, newDepth, ExtWidth, ExtHeight, ExtDepth, spec);
                            }
                            catch (Exception ex)
                            {
                                OpeningManagerLog.Error("Failed to store opening link for " + fi.Id, ex);
                            }

                            newlyPlaced.Add(fi.Id);
                            existingPts.Add(pt);
                            pointsPlaced.Add(pt);
                            placed++;
                        }
                    }
                }

                if (placed > 0) SettingsToStore?.SaveToDocument(doc);

                t.Commit();

                foreach (var id in newlyPlaced)
                    if (!TempMemory.CreatedIds.Contains(id))
                        TempMemory.CreatedIds.Add(id);
            }

            // Final report
            if (placed == 0)
            {
                Notify(duplicates > 0
                        ? L.F("Uusi avasid ei loodud – {0} kohas on ava juba olemas.", duplicates)
                        : L.T("Ristumisi ei leitud. Kontrolli, kas kaablirennid läbivad valitud mudeli seinu või talasid."), false);
            }
            else
            {
                Notify(duplicates > 0
                        ? L.F("Loodud {0} ava – {1} kohas oli ava juba olemas.", placed, duplicates)
                        : L.F("Loodud {0} ava.", placed), false);
                Placed?.Invoke();
            }
        }

        /// <summary>The custom type from Settings, else the built-in family (loaded on first use).</summary>
        private FamilySymbol ResolveSymbol(Document doc)
        {
            if (Symbol != null && Symbol.IsValidObject) return Symbol;
            return Shape == OpeningShapeKind.Round
                ? BuiltInFamilies.GetRoundSymbol(doc, RoundDiameterMm)
                : BuiltInFamilies.GetRectSymbol(doc);
        }

        private PlacementSpec BuildSpec(int index, int count, double lateralMm)
        {
            var extHmm = OpeningGeometry.FeetToMm(ExtHeight);
            var bottom = Alignment == OpeningAlignment.Bottom;
            return new PlacementSpec
            {
                Shape = Shape,
                Alignment = Alignment,
                TopMm = extHmm,
                BottomMm = bottom ? Math.Max(0.0, BelowMm) : extHmm,
                LateralMm = lateralMm,
                DiameterMm = Shape == OpeningShapeKind.Round ? RoundDiameterMm : 0.0,
                Count = count,
                Index = index
            };
        }

        public string GetName() => "RedeliAvad.PlaceIntersectionsHandler";

        // ---------- helpers ----------
        private static List<XYZ> GetExistingInstancePoints(Document doc, FamilySymbol symbol)
        {
            var pts = new List<XYZ>();
            var col = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(fi => fi.Symbol != null && fi.Symbol.Family != null && symbol.Family != null &&
                             fi.Symbol.Family.Id == symbol.Family.Id);

            foreach (var fi in col)
            {
                var lp = fi.Location as LocationPoint;
                if (lp != null) pts.Add(lp.Point);
            }
            return pts;
        }

        private static Solid GetMainSolid(Element e)
        {
            var opt = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            var geo = e.get_Geometry(opt);
            if (geo == null) return null;

            Solid best = null;
            double maxV = 0.0;

            foreach (var obj in geo)
            {
                if (obj is Solid s && s.Volume > maxV) { best = s; maxV = s.Volume; }
                else if (obj is GeometryInstance gi)
                {
                    var sym = gi.GetInstanceGeometry();
                    if (sym == null) continue;
                    foreach (var g in sym)
                    {
                        if (g is Solid ss && ss.Volume > maxV) { best = ss; maxV = ss.Volume; }
                    }
                }
            }
            return best;
        }
        private static double GetDoubleParam(Element e, string name)
        {
            var p = e.LookupParameter(name);
            if (p == null || p.StorageType != StorageType.Double) return double.NaN;
            try { return p.AsDouble(); } catch { return double.NaN; }
        }

        private static void SetDoubleParam(Element e, string name, double value)
        {
            var p = e.LookupParameter(name);
            if (p == null || p.IsReadOnly || p.StorageType != StorageType.Double) return;
            try { p.Set(value); } catch { /* ignore */ }
        }

        // Replacement for the invalid extension method
        private static BoundingBoxXYZ ComputeBoundingBox(Solid s)
        {
            var bb = new BoundingBoxXYZ
            {
                Min = new XYZ(double.MaxValue, double.MaxValue, double.MaxValue),
                Max = new XYZ(double.MinValue, double.MinValue, double.MinValue)
            };

            foreach (Face f in s.Faces)
            {
                var mesh = f.Triangulate();
                var n = mesh.Vertices.Count;
                for (int i = 0; i < n; i++)
                {
                    var v = mesh.Vertices[i];
                    bb.Min = new XYZ(
                        Math.Min(bb.Min.X, v.X),
                        Math.Min(bb.Min.Y, v.Y),
                        Math.Min(bb.Min.Z, v.Z));
                    bb.Max = new XYZ(
                        Math.Max(bb.Max.X, v.X),
                        Math.Max(bb.Max.Y, v.Y),
                        Math.Max(bb.Max.Z, v.Z));
                }
            }
            return bb;
        }

        private static bool BboxIntersects(BoundingBoxXYZ a, BoundingBoxXYZ b)
        {
            return !(a.Max.X < b.Min.X || a.Min.X > b.Max.X ||
                     a.Max.Y < b.Min.Y || a.Min.Y > b.Max.Y ||
                     a.Max.Z < b.Min.Z || a.Min.Z > b.Max.Z);
        }

        private static XYZ SafeCentroid(Solid s)
        {
            try { return s.ComputeCentroid(); }
            catch { /* fall back to average of mesh verts */ }

            var pts = new List<XYZ>();
            foreach (Face f in s.Faces)
            {
                var m = f.Triangulate();
                var n = m.Vertices.Count;
                for (int i = 0; i < n; i++) pts.Add(m.Vertices[i]);
            }
            if (pts.Count == 0) return null;
            var x = pts.Average(p => p.X);
            var y = pts.Average(p => p.Y);
            var z = pts.Average(p => p.Z);
            return new XYZ(x, y, z);
        }

        private static Level TryGetElementLevel(Document doc, Element e)
        {
            var p = e.get_Parameter(BuiltInParameter.SCHEDULE_LEVEL_PARAM) ??
                    e.get_Parameter(BuiltInParameter.LEVEL_PARAM) ??
                    e.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);

            if (p != null && p.AsElementId() != ElementId.InvalidElementId)
                return doc.GetElement(p.AsElementId()) as Level;

            return null;
        }

        private static Level TryNearestLevel(Document doc, XYZ pt)
        {
            Level best = null; double dMin = double.MaxValue;
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>();
            foreach (var lv in levels)
            {
                var d = Math.Abs(lv.Elevation - pt.Z);
                if (d < dMin) { dMin = d; best = lv; }
            }
            return best;
        }

        private static void TryRotateToTrayDirection(Document doc, Element tray, FamilyInstance fi, XYZ pivot)
        {
            var lc = tray.Location as LocationCurve;
            if (lc == null) return;

            var dir = (lc.Curve.GetEndPoint(1) - lc.Curve.GetEndPoint(0));
            if (dir.GetLength() < 1e-9) return;

            var angle = Math.Atan2(dir.Y, dir.X); // align to tray plan direction
            var axis = Line.CreateBound(pivot, pivot + XYZ.BasisZ);

            try { ElementTransformUtils.RotateElement(doc, fi.Id, axis, angle); } catch { }
        }
    }
}
