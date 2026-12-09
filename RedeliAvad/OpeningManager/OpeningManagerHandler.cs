using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace RedeliAvad
{
    public enum OpeningManagerRequest
    {
        None,
        Refresh,
        GoTo,
        SelectOpening,
        SelectSource,
        HighlightPair,
        FixItems,
        MarkAllowed,
        ClearAllowed,
        Unlink,
        DeleteOpening,
        ShowOnPlan,
        ClearPlanMarkers,
        Resize
    }

    /// <summary>New sizes for placed openings (null = keep each opening's current value).</summary>
    public class OpeningResizePayload
    {
        public double? ClearanceWidthMm { get; set; }
        public double? ClearanceHeightMm { get; set; }
        public double? ClearanceDepthMm { get; set; }
        /// <summary>Round rows only: new diameter / number of openings / gap when they don't fit the tray.</summary>
        public double? DiameterMm { get; set; }
        public int? Count { get; set; }
        public double GapMm { get; set; }
        /// <summary>New shape / position on the tray (null = keep). BelowMm: how far a bottom-aligned opening reaches below the tray.</summary>
        public OpeningShapeKind? Shape { get; set; }
        public OpeningAlignment? Alignment { get; set; }
        public double? BelowMm { get; set; }
    }

    /// <summary>Everything a Fix/Recreate operation needs, captured on the UI thread.</summary>
    public class OpeningFixPayload
    {
        public string OpeningUniqueId { get; set; }
        public bool Recreate { get; set; }
        public string FamilyName { get; set; }
        public string TypeName { get; set; }
        public string SourceUniqueId { get; set; }
        public string SourceLinkUniqueId { get; set; }
        public string HostUniqueId { get; set; }
        public string HostLinkUniqueId { get; set; }
        public XYZ TargetCenter { get; set; }
        public double TargetWidthMm { get; set; }   // <= 0 → leave unchanged
        public double TargetHeightMm { get; set; }  // <= 0 → leave unchanged
        public double TargetDepthMm { get; set; }   // <= 0 → leave unchanged
        public double ClearanceWidthMm { get; set; }
        public double ClearanceHeightMm { get; set; }
        public double ClearanceDepthMm { get; set; }
        /// <summary>Placement spec text of the opening (keeps alignment and row position on recreation).</summary>
        public string Placement { get; set; }
    }

    /// <summary>
    /// Single external event handler for all Opening Manager operations that touch the Revit
    /// model (modeless-safe: the WPF window only sets the request fields and raises the event).
    /// Results are pushed back through the callbacks, which the window marshals to its dispatcher.
    /// </summary>
    public class OpeningManagerHandler : IExternalEventHandler
    {
        public UIDocument UiDoc { get; set; }
        public OpeningManagerRequest Request { get; set; } = OpeningManagerRequest.None;

        /// <summary>Row the request refers to (navigation / allow / unlink / delete).</summary>
        public OpeningManagerItem TargetItem { get; set; }
        /// <summary>Rows for bulk allow / unlink / delete; when set, wins over <see cref="TargetItem"/>.</summary>
        public List<OpeningManagerItem> TargetItems { get; set; }
        /// <summary>Rows to mark on the plan (missing openings).</summary>
        public List<OpeningManagerItem> MarkerItems { get; set; }
        /// <summary>Fix payloads (one or many rows).</summary>
        public List<OpeningFixPayload> FixPayloads { get; set; }
        public string AllowReason { get; set; }
        public OpeningResizePayload ResizePayload { get; set; }

        /// <summary>Called with the fresh row list after any model-changing request.</summary>
        public Action<List<OpeningManagerItem>> ItemsReady { get; set; }
        /// <summary>Called with a user-facing message (text, isError).</summary>
        public Action<string, bool> Message { get; set; }

        private const string FocusViewName = "RedeliAvad Focus";
        private static readonly double NavPaddingFt = OpeningGeometry.MmToFeet(400);

        public string GetName() => "RedeliAvad.OpeningManagerHandler";

        public void Execute(UIApplication app)
        {
            var request = Request;
            Request = OpeningManagerRequest.None;

            var uiDoc = UiDoc ?? app.ActiveUIDocument;
            var doc = uiDoc != null ? uiDoc.Document : null;
            if (doc == null) return;

            var targets = TargetItems != null && TargetItems.Count > 0
                ? TargetItems
                : (TargetItem != null ? new List<OpeningManagerItem> { TargetItem } : new List<OpeningManagerItem>());
            TargetItems = null;

            try
            {
                switch (request)
                {
                    case OpeningManagerRequest.Refresh:
                        DoRefresh(doc);
                        break;
                    case OpeningManagerRequest.GoTo:
                        DoNavigate(uiDoc, doc, TargetItem, true, true, false);
                        break;
                    case OpeningManagerRequest.SelectOpening:
                        DoSelectOpening(uiDoc, doc, TargetItem);
                        break;
                    case OpeningManagerRequest.SelectSource:
                        DoSelectSource(uiDoc, doc, TargetItem);
                        break;
                    case OpeningManagerRequest.HighlightPair:
                        DoNavigate(uiDoc, doc, TargetItem, true, true, true);
                        break;
                    case OpeningManagerRequest.FixItems:
                        DoFix(doc, FixPayloads);
                        break;
                    case OpeningManagerRequest.MarkAllowed:
                        DoSetAllowed(doc, targets, true, AllowReason);
                        break;
                    case OpeningManagerRequest.ClearAllowed:
                        DoSetAllowed(doc, targets, false, null);
                        break;
                    case OpeningManagerRequest.Unlink:
                        DoUnlink(doc, targets);
                        break;
                    case OpeningManagerRequest.DeleteOpening:
                        DoDelete(doc, targets);
                        break;
                    case OpeningManagerRequest.ShowOnPlan:
                        DoShowOnPlan(uiDoc, doc, MarkerItems, TargetItem);
                        break;
                    case OpeningManagerRequest.ClearPlanMarkers:
                        PlanMarkers.Clear(doc);
                        break;
                    case OpeningManagerRequest.Resize:
                        DoResize(doc, targets, ResizePayload);
                        break;
                }
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("OpeningManagerHandler." + request + " failed", ex);
                Notify(L.T("Toiming ebaõnnestus: ") + ex.Message, true);
            }
        }

        // ------------------------------------------------------------------
        // Refresh / validation
        // ------------------------------------------------------------------

        private void DoRefresh(Document doc)
        {
            List<OpeningManagerItem> items;
            using (var t = new Transaction(doc, L.T("Avade haldur – valideerimine")))
            {
                t.Start();
                items = OpeningValidationService.ValidateAll(doc);
                t.Commit();
            }
            OpeningManagerLog.Info("Validated " + items.Count + " opening(s).");
            ItemsReady?.Invoke(items);
        }

        // ------------------------------------------------------------------
        // Navigation / selection
        // ------------------------------------------------------------------

        private void DoNavigate(UIDocument uiDoc, Document doc, OpeningManagerItem item,
            bool selectOpening, bool zoom, bool includeSourceAndHost)
        {
            if (item == null) return;

            var opening = string.IsNullOrEmpty(item.OpeningUniqueId) ? null : doc.GetElement(item.OpeningUniqueId);

            // Combined box: opening + (optionally) source and host.
            BoundingBoxXYZ box = null;
            if (opening != null) box = OpeningGeometry.GetElementBox(opening, null);

            if (includeSourceAndHost || box == null)
            {
                Transform st, ht; string e1, e2;
                var source = OpeningValidationService.ResolveElement(doc, item.SourceUniqueId, item.SourceLinkUniqueId, out st, out e1);
                var host = OpeningValidationService.ResolveElement(doc, item.HostUniqueId, item.HostLinkUniqueId, out ht, out e2);
                if (includeSourceAndHost && source != null) box = OpeningGeometry.UnionBox(box, OpeningGeometry.GetElementBox(source, st));
                if (includeSourceAndHost && host != null) box = OpeningGeometry.UnionBox(box, OpeningGeometry.GetElementBox(host, ht));
                if (box == null && source != null) box = OpeningGeometry.GetElementBox(source, st);
            }

            if (box == null)
            {
                // Missing opening: fall back to the expected/last-known center.
                var c = item.ExpectedCenter ?? item.CurrentCenter;
                if (c == null)
                {
                    Notify(L.T("Asukohta ei õnnestunud määrata – element ja salvestatud keskpunkt puuduvad."), true);
                    return;
                }
                var half = OpeningGeometry.MmToFeet(500);
                box = new BoundingBoxXYZ
                {
                    Min = new XYZ(c.X - half, c.Y - half, c.Z - half),
                    Max = new XYZ(c.X + half, c.Y + half, c.Z + half)
                };
            }

            var view = EnsureFocus3DView(doc);
            if (view == null) return;

            using (var t = new Transaction(doc, L.T("Avade haldur – fookus")))
            {
                t.Start();
                var padded = new BoundingBoxXYZ
                {
                    Min = new XYZ(box.Min.X - NavPaddingFt, box.Min.Y - NavPaddingFt, box.Min.Z - NavPaddingFt),
                    Max = new XYZ(box.Max.X + NavPaddingFt, box.Max.Y + NavPaddingFt, box.Max.Z + NavPaddingFt)
                };
                view.IsSectionBoxActive = true;
                view.SetSectionBox(padded);
                t.Commit();
            }

            uiDoc.ActiveView = view;

            // Select what lives in the host document (linked elements cannot be put into the selection).
            var ids = new List<ElementId>();
            if (selectOpening && opening != null) ids.Add(opening.Id);
            if (includeSourceAndHost && string.IsNullOrEmpty(item.SourceLinkUniqueId) &&
                item.SourceElementId != null && item.SourceElementId != ElementId.InvalidElementId &&
                doc.GetElement(item.SourceElementId) != null)
                ids.Add(item.SourceElementId);

            try { uiDoc.Selection.SetElementIds(ids); } catch { }

            if (zoom)
            {
                if (ids.Count > 0)
                {
                    try { uiDoc.ShowElements(ids); } catch { }
                }
                else
                {
                    // Nothing selectable (e.g. missing opening) — zoom the UI view to the box.
                    try
                    {
                        var uiView = uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
                        if (uiView != null) uiView.ZoomAndCenterRectangle(box.Min, box.Max);
                    }
                    catch { }
                }
            }

            if (opening == null && item.Status == OpeningStatus.MissingOpening)
                Notify(L.T("Ava on kustutatud – näitan viimast teadaolevat asukohta."), false);
        }

        private void DoSelectOpening(UIDocument uiDoc, Document doc, OpeningManagerItem item)
        {
            if (item == null) return;
            var opening = string.IsNullOrEmpty(item.OpeningUniqueId) ? null : doc.GetElement(item.OpeningUniqueId);
            if (opening == null)
            {
                Notify(L.T("Ava elementi ei leitud (kustutatud?)."), true);
                return;
            }
            try
            {
                uiDoc.Selection.SetElementIds(new List<ElementId> { opening.Id });
                uiDoc.ShowElements(opening.Id);
            }
            catch (Exception ex) { OpeningManagerLog.Error("SelectOpening failed", ex); }
        }

        private void DoSelectSource(UIDocument uiDoc, Document doc, OpeningManagerItem item)
        {
            if (item == null) return;

            Transform st; string err;
            var source = OpeningValidationService.ResolveElement(doc, item.SourceUniqueId, item.SourceLinkUniqueId, out st, out err);
            if (source == null)
            {
                Notify(L.T("Allika elementi ei leitud: ") + err, true);
                return;
            }

            if (string.IsNullOrEmpty(item.SourceLinkUniqueId))
            {
                try
                {
                    uiDoc.Selection.SetElementIds(new List<ElementId> { source.Id });
                    uiDoc.ShowElements(source.Id);
                }
                catch (Exception ex) { OpeningManagerLog.Error("SelectSource failed", ex); }
            }
            else
            {
                // Linked element: cannot be added to the selection — zoom to its transformed box instead.
                var box = OpeningGeometry.GetElementBox(source, st);
                if (box == null)
                {
                    Notify(L.T("Lingitud allika asukohta ei õnnestunud arvutada."), true);
                    return;
                }
                var view = EnsureFocus3DView(doc);
                if (view == null) return;
                using (var t = new Transaction(doc, L.T("Avade haldur – fookus")))
                {
                    t.Start();
                    view.IsSectionBoxActive = true;
                    view.SetSectionBox(new BoundingBoxXYZ
                    {
                        Min = new XYZ(box.Min.X - NavPaddingFt, box.Min.Y - NavPaddingFt, box.Min.Z - NavPaddingFt),
                        Max = new XYZ(box.Max.X + NavPaddingFt, box.Max.Y + NavPaddingFt, box.Max.Z + NavPaddingFt)
                    });
                    t.Commit();
                }
                uiDoc.ActiveView = view;
                try
                {
                    var uiView = uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
                    if (uiView != null) uiView.ZoomAndCenterRectangle(box.Min, box.Max);
                }
                catch { }
                Notify(L.T("Allikas asub lingitud mudelis – valik pole võimalik, näitan asukohta."), false);
            }
        }

        // ------------------------------------------------------------------
        // Fix / recreate
        // ------------------------------------------------------------------

        private void DoFix(Document doc, List<OpeningFixPayload> payloads)
        {
            if (payloads == null || payloads.Count == 0) return;

            int fixedCount = 0, recreated = 0, failed = 0;

            using (var t = new Transaction(doc, L.T("Avade haldur – paranda avad")))
            {
                t.Start();

                foreach (var p in payloads)
                {
                    try
                    {
                        var opening = string.IsNullOrEmpty(p.OpeningUniqueId) ? null : doc.GetElement(p.OpeningUniqueId) as FamilyInstance;
                        if (opening != null)
                        {
                            if (FixExistingOpening(doc, opening, p)) fixedCount++;
                            else failed++;
                        }
                        else if (p.Recreate)
                        {
                            if (RecreateOpening(doc, p)) recreated++;
                            else failed++;
                        }
                        else failed++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        OpeningManagerLog.Error("Fix failed for " + p.OpeningUniqueId, ex);
                    }
                }

                t.Commit();
            }

            var msg = L.F("Parandatud: {0}", fixedCount) +
                      (recreated > 0 ? L.F(", taasloodud: {0}", recreated) : "") +
                      (failed > 0 ? L.F(", ebaõnnestus: {0}", failed) : "") + ".";
            OpeningManagerLog.Info(msg);
            Notify(msg, failed > 0);

            DoRefresh(doc);
        }

        private bool FixExistingOpening(Document doc, FamilyInstance opening, OpeningFixPayload p)
        {
            var rec = OpeningLinkStorage.TryReadLink(opening);
            if (rec == null) return false;

            // 1) Move to the expected penetration point.
            var lp = opening.Location as LocationPoint;
            if (p.TargetCenter != null && lp != null)
            {
                var delta = p.TargetCenter - lp.Point;
                if (delta.GetLength() > 1e-9)
                    ElementTransformUtils.MoveElement(doc, opening.Id, delta);
            }

            // 2) Resize to source size + clearance.
            if (p.TargetWidthMm > 0.1)
                OpeningGeometry.SetDoubleParam(opening, "Width", OpeningGeometry.MmToFeet(p.TargetWidthMm));
            if (p.TargetHeightMm > 0.1)
                OpeningGeometry.SetDoubleParam(opening, "Height", OpeningGeometry.MmToFeet(p.TargetHeightMm));
            if (p.TargetDepthMm > 0.1)
                OpeningGeometry.SetDoubleParam(opening, "Depth", OpeningGeometry.MmToFeet(p.TargetDepthMm));

            // 3) Refresh the stored snapshot: post-fix state becomes the new baseline.
            Transform st, ht; string e1, e2;
            var source = OpeningValidationService.ResolveElement(doc, rec.SourceElementUniqueId, rec.SourceLinkInstanceUniqueId, out st, out e1);
            var host = OpeningValidationService.ResolveElement(doc, rec.HostElementUniqueId, rec.HostLinkInstanceUniqueId, out ht, out e2);

            var lpNow = opening.Location as LocationPoint;
            rec.OpeningCenterXyz = OpeningGeometry.XyzToString(lpNow != null ? lpNow.Point : p.TargetCenter);
            if (p.TargetWidthMm > 0.1) rec.OpeningWidthMm = p.TargetWidthMm;
            if (p.TargetHeightMm > 0.1) rec.OpeningHeightMm = p.TargetHeightMm;
            if (p.TargetDepthMm > 0.1) rec.OpeningDepthMm = p.TargetDepthMm;
            if (source != null)
            {
                rec.SourceCenterXyz = OpeningGeometry.XyzToString(OpeningGeometry.GetLocationPoint(source, st));
                rec.SourceDirectionXyz = OpeningGeometry.XyzToString(OpeningGeometry.GetDirection(source, st));
                rec.LastKnownSourceGeometryHash = OpeningGeometry.ComputeElementSignature(source, st);
            }
            if (host != null)
                rec.LastKnownHostGeometryHash = OpeningGeometry.ComputeElementSignature(host, ht);
            rec.LastKnownOpeningGeometryHash = OpeningGeometry.ComputeOpeningSignature(opening);
            rec.Status = OpeningStatus.Aligned.ToString();
            rec.OffsetMm = 0.0;
            rec.LastValidatedUtc = DateTime.UtcNow.ToString("o");
            OpeningLinkStorage.SaveLink(opening, rec);
            return true;
        }

        private bool RecreateOpening(Document doc, OpeningFixPayload p)
        {
            if (p.TargetCenter == null) return false;

            var symbol = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family != null &&
                    string.Equals(s.Family.Name, p.FamilyName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Name, p.TypeName, StringComparison.OrdinalIgnoreCase));

            if (symbol == null)
            {
                Notify(L.F("Perekonda \"{0} : {1}\" ei leitud – ava ei saa taasluua.", p.FamilyName, p.TypeName), true);
                return false;
            }

            Transform st, ht; string e1, e2;
            var source = OpeningValidationService.ResolveElement(doc, p.SourceUniqueId, p.SourceLinkUniqueId, out st, out e1);
            var host = OpeningValidationService.ResolveElement(doc, p.HostUniqueId, p.HostLinkUniqueId, out ht, out e2);
            if (source == null || host == null)
            {
                Notify(L.F("Ava taasloomiseks on vaja nii allikat kui alust ({0}).", source == null ? e1 : e2), true);
                return false;
            }

            if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }

            var level = PlacementHelpers.FindNearestLevel(doc, p.TargetCenter.Z);
            var fi = level != null
                ? doc.Create.NewFamilyInstance(p.TargetCenter, symbol, level, StructuralType.NonStructural)
                : doc.Create.NewFamilyInstance(p.TargetCenter, symbol, StructuralType.NonStructural);

            PlacementHelpers.SetLevelAndOffset(fi, level, p.TargetCenter.Z);

            // Orient along the source run direction (plan angle), like the original placement.
            var dir = OpeningGeometry.GetDirection(source, st);
            if (dir != null && Math.Abs(dir.Z) < 0.99)
            {
                var angle = Math.Atan2(dir.Y, dir.X);
                var axis = Line.CreateBound(p.TargetCenter, p.TargetCenter + XYZ.BasisZ);
                try { ElementTransformUtils.RotateElement(doc, fi.Id, axis, angle); } catch { }
            }

            var spec = PlacementSpec.TryParse(p.Placement);
            var wFt = OpeningGeometry.MmToFeet(p.TargetWidthMm > 0.1 ? p.TargetWidthMm : 100);
            var hFt = OpeningGeometry.MmToFeet(p.TargetHeightMm > 0.1 ? p.TargetHeightMm : 100);
            var dFt = OpeningGeometry.MmToFeet(p.TargetDepthMm > 0.1 ? p.TargetDepthMm : 100);
            if (spec != null && spec.IsRound)
            {
                // Round openings take their size from the type (Diameeter).
                wFt = hFt = OpeningGeometry.MmToFeet(spec.DiameterMm);
            }
            else
            {
                OpeningGeometry.SetDoubleParam(fi, "Width", wFt);
                OpeningGeometry.SetDoubleParam(fi, "Height", hFt);
            }
            OpeningGeometry.SetDoubleParam(fi, "Depth", dFt);

            // Old index entry out, fresh record + entry in.
            OpeningLinkStorage.RemoveIndexEntry(doc, p.OpeningUniqueId);
            var hostLink = string.IsNullOrEmpty(p.HostLinkUniqueId) ? null : doc.GetElement(p.HostLinkUniqueId) as RevitLinkInstance;
            OpeningLinkStorage.SaveNewLink(doc, fi, source, host, hostLink, p.TargetCenter,
                wFt, hFt, dFt,
                OpeningGeometry.MmToFeet(p.ClearanceWidthMm),
                OpeningGeometry.MmToFeet(p.ClearanceHeightMm),
                OpeningGeometry.MmToFeet(p.ClearanceDepthMm),
                spec);

            if (!TempMemory.CreatedIds.Contains(fi.Id))
                TempMemory.CreatedIds.Add(fi.Id);
            return true;
        }

        // ------------------------------------------------------------------
        // Resize (#3.3): change clearances, or a round row's diameter / count
        // ------------------------------------------------------------------

        private void DoResize(Document doc, List<OpeningManagerItem> items, OpeningResizePayload r)
        {
            if (r == null || items == null || items.Count == 0) return;

            int changed = 0, failed = 0, skipped = 0;

            // One group per tray × wall crossing: a round row is rebuilt as a whole.
            var groups = items
                .Where(i => !string.IsNullOrEmpty(i.SourceUniqueId) && !string.IsNullOrEmpty(i.HostUniqueId))
                .GroupBy(i => string.Join("|", i.SourceLinkUniqueId ?? "", i.SourceUniqueId, i.HostLinkUniqueId ?? "", i.HostUniqueId))
                .ToList();

            using (var t = new Transaction(doc, L.T("Avade haldur – muuda suurust")))
            {
                t.Start();
                foreach (var g in groups)
                {
                    var live = g.Select(i => new { Item = i, Fi = string.IsNullOrEmpty(i.OpeningUniqueId) ? null : doc.GetElement(i.OpeningUniqueId) as FamilyInstance })
                                .Where(x => x.Fi != null)
                                .Select(x => new { x.Item, x.Fi, Rec = OpeningLinkStorage.TryReadLink(x.Fi) })
                                .Where(x => x.Rec != null)
                                .ToList();
                    if (live.Count == 0) { skipped += g.Count(); continue; }

                    var first = live[0];
                    Transform st, ht; string e1, e2;
                    var source = OpeningValidationService.ResolveElement(doc, first.Rec.SourceElementUniqueId, first.Rec.SourceLinkInstanceUniqueId, out st, out e1);
                    var host = OpeningValidationService.ResolveElement(doc, first.Rec.HostElementUniqueId, first.Rec.HostLinkInstanceUniqueId, out ht, out e2);
                    if (source == null || host == null) { failed += live.Count; continue; }

                    double srcW, srcH;
                    OpeningValidationService.GetSourceSizesMm(source, out srcW, out srcH);
                    if (double.IsNaN(srcW)) srcW = 0; if (double.IsNaN(srcH)) srcH = 0;
                    var dir = OpeningGeometry.GetDirection(source, st);
                    var spec0 = PlacementSpec.TryParse(first.Rec.Notes);

                    try
                    {
                        var wasRound = spec0 != null && spec0.IsRound;
                        var toRound = r.Shape.HasValue ? r.Shape.Value == OpeningShapeKind.Round : wasRound;
                        if (wasRound || toRound)
                        {
                            if (RebuildRow(doc, g.ToList(), live.Select(x => x.Fi).ToList(), first.Rec, spec0, source, st, host, ht, srcW, srcH, dir, r))
                                changed += live.Count;
                            else failed += live.Count;
                        }
                        else
                        {
                            foreach (var x in live)
                            {
                                if (ResizeRectOpening(doc, x.Fi, x.Rec, PlacementSpec.TryParse(x.Rec.Notes), source, st, host, ht, srcW, srcH, dir, r))
                                    changed++;
                                else failed++;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failed += live.Count;
                        OpeningManagerLog.Error("Resize failed", ex);
                    }
                }
                t.Commit();
            }

            var msg = L.F("Muudetud: {0}", changed) +
                      (failed > 0 ? L.F(", ebaõnnestus: {0}", failed) : "") +
                      (skipped > 0 ? L.F(", vahele jäetud (kustutatud): {0}", skipped) : "") + ".";
            OpeningManagerLog.Info(msg);
            Notify(msg, failed > 0);
            DoRefresh(doc);
        }

        /// <summary>Rectangular opening: new clearances → new size and (bottom alignment) new centre, changed in place.</summary>
        private bool ResizeRectOpening(Document doc, FamilyInstance fi, OpeningLinkRecord rec, PlacementSpec spec,
            Element source, Transform st, Element host, Transform ht, double srcW, double srcH, XYZ dir, OpeningResizePayload r)
        {
            var clrW = r.ClearanceWidthMm ?? rec.ClearanceMm;
            var clrH = r.ClearanceHeightMm ?? rec.ClearanceHeightMm;
            var clrD = r.ClearanceDepthMm ?? rec.ClearanceDepthMm;

            if (spec == null) spec = new PlacementSpec { Shape = OpeningShapeKind.Rectangular, Alignment = OpeningAlignment.Center, BottomMm = rec.ClearanceHeightMm };
            var wasBottom = spec.Alignment == OpeningAlignment.Bottom;
            if (r.Alignment.HasValue) spec.Alignment = r.Alignment.Value;
            spec.TopMm = clrH;
            spec.BottomMm = spec.Alignment == OpeningAlignment.Center
                ? clrH
                : Math.Max(0.0, r.BelowMm ?? (wasBottom ? spec.BottomMm : 0.0));

            var center = OpeningValidationService.ExpectedCenter(source, st, host, ht, spec, srcH, dir);
            var depthNow = rec.OpeningDepthMm > 0.1 ? rec.OpeningDepthMm : OpeningGeometry.FeetToMm(GetParamFt(fi, "Depth"));
            // Depth = wall thickness + clearance on both faces: swap the old clearance for the new one.
            var depthMm = Math.Max(1.0, depthNow - 2.0 * rec.ClearanceDepthMm + 2.0 * clrD);

            rec.ClearanceMm = clrW;
            rec.ClearanceHeightMm = clrH;
            rec.ClearanceDepthMm = clrD;
            rec.Notes = spec.ToString();
            OpeningLinkStorage.SaveLink(fi, rec);

            var ok = FixExistingOpening(doc, fi, new OpeningFixPayload
            {
                OpeningUniqueId = fi.UniqueId,
                TargetCenter = center,
                TargetWidthMm = srcW + 2.0 * clrW,
                TargetHeightMm = OpeningValidationService.ExpectedHeightMm(srcH, spec, clrH),
                TargetDepthMm = depthMm
            });
            UpdateIndexFromRecord(doc, fi);
            return ok;
        }

        private static double GetParamFt(Element e, string name)
        {
            var p = e.LookupParameter(name);
            return p != null && p.StorageType == StorageType.Double ? p.AsDouble() : 0.0;
        }

        /// <summary>
        /// Rebuilds the openings of one crossing: used for round rows (new diameter / count) and for shape changes
        /// (rectangle ↔ round). The old openings are deleted and the new ones placed and linked like at creation.
        /// </summary>
        private bool RebuildRow(Document doc, List<OpeningManagerItem> groupItems, List<FamilyInstance> live, OpeningLinkRecord rec,
            PlacementSpec spec0, Element source, Transform st, Element host, Transform ht, double srcW, double srcH, XYZ dir,
            OpeningResizePayload r)
        {
            var wasRound = spec0 != null && spec0.IsRound;
            var shape = r.Shape ?? (wasRound ? OpeningShapeKind.Round : OpeningShapeKind.Rectangular);
            var round = shape == OpeningShapeKind.Round;
            var alignment = r.Alignment ?? (spec0 != null ? spec0.Alignment : OpeningAlignment.Center);
            var wasBottom = spec0 != null && spec0.Alignment == OpeningAlignment.Bottom;

            var clrW = r.ClearanceWidthMm ?? rec.ClearanceMm;
            var clrH = r.ClearanceHeightMm ?? rec.ClearanceHeightMm;
            var clrD = r.ClearanceDepthMm ?? rec.ClearanceDepthMm;
            var below = Math.Max(0.0, r.BelowMm ?? (wasBottom && spec0 != null ? spec0.BottomMm : 0.0));
            var d = r.DiameterMm ?? (wasRound ? spec0.DiameterMm : 110.0);
            var n = round ? Math.Max(1, r.Count ?? (wasRound ? spec0.Count : 1)) : 1;

            var wallMm = (rec.OpeningDepthMm > 0.1 ? rec.OpeningDepthMm : OpeningGeometry.FeetToMm(GetParamFt(live[0], "Depth"))) - 2.0 * rec.ClearanceDepthMm;
            var depthMm = Math.Max(1.0, wallMm + 2.0 * clrD);

            FamilySymbol symbol;
            if (round) symbol = BuiltInFamilies.GetRoundSymbol(doc, d);
            else if (!wasRound && live[0].Symbol != null) symbol = live[0].Symbol; // keep the user's own rectangular family
            else symbol = BuiltInFamilies.GetRectSymbol(doc);
            if (symbol == null)
            {
                Notify(L.T("Ava perekonda ei õnnestunud laadida. Vali oma perekond seadetes."), true);
                return false;
            }
            if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }

            // Old openings out (live ones and the index entries of deleted ones of this crossing).
            foreach (var it in groupItems) OpeningLinkStorage.RemoveIndexEntry(doc, it.OpeningUniqueId);
            foreach (var fi in live)
            {
                TempMemory.CreatedIds.Remove(fi.Id);
                doc.Delete(fi.Id);
            }

            var hostLink = string.IsNullOrEmpty(rec.HostLinkInstanceUniqueId) ? null : doc.GetElement(rec.HostLinkInstanceUniqueId) as RevitLinkInstance;
            var offsets = round ? PlacementSpec.RowOffsetsMm(srcW, n, d, r.GapMm) : new List<double> { 0.0 };
            for (int i = 0; i < n; i++)
            {
                var spec = new PlacementSpec
                {
                    Shape = shape,
                    Alignment = alignment,
                    TopMm = clrH,
                    BottomMm = alignment == OpeningAlignment.Bottom ? below : clrH,
                    DiameterMm = round ? d : 0.0,
                    Count = n,
                    Index = i,
                    LateralMm = offsets[i]
                };
                var center = OpeningValidationService.ExpectedCenter(source, st, host, ht, spec, srcH, dir);
                if (center == null) return false;
                var w = round ? d : srcW + 2.0 * clrW;
                var h = round ? d : OpeningValidationService.ExpectedHeightMm(srcH, spec, clrH);
                CreateManagedOpening(doc, symbol, source, st, host, hostLink, center, spec, w, h, depthMm, clrW, clrH, clrD);
            }
            return true;
        }

        /// <summary>Places one opening, orients it along the source and links it (used by recreate and resize).</summary>
        private FamilyInstance CreateManagedOpening(Document doc, FamilySymbol symbol, Element source, Transform st, Element host,
            RevitLinkInstance hostLink, XYZ center, PlacementSpec spec, double widthMm, double heightMm, double depthMm,
            double clrWmm, double clrHmm, double clrDmm)
        {
            var level = PlacementHelpers.FindNearestLevel(doc, center.Z);
            var fi = level != null
                ? doc.Create.NewFamilyInstance(center, symbol, level, StructuralType.NonStructural)
                : doc.Create.NewFamilyInstance(center, symbol, StructuralType.NonStructural);
            PlacementHelpers.SetLevelAndOffset(fi, level, center.Z);

            var dir = OpeningGeometry.GetDirection(source, st);
            if (dir != null && Math.Abs(dir.Z) < 0.99)
            {
                var angle = Math.Atan2(dir.Y, dir.X);
                var axis = Line.CreateBound(center, center + XYZ.BasisZ);
                try { ElementTransformUtils.RotateElement(doc, fi.Id, axis, angle); } catch { }
            }

            var wFt = OpeningGeometry.MmToFeet(widthMm);
            var hFt = OpeningGeometry.MmToFeet(heightMm);
            var dFt = OpeningGeometry.MmToFeet(depthMm);
            if (spec == null || !spec.IsRound)
            {
                OpeningGeometry.SetDoubleParam(fi, "Width", wFt);
                OpeningGeometry.SetDoubleParam(fi, "Height", hFt);
            }
            OpeningGeometry.SetDoubleParam(fi, "Depth", dFt);

            OpeningLinkStorage.SaveNewLink(doc, fi, source, host, hostLink, center, wFt, hFt, dFt,
                OpeningGeometry.MmToFeet(clrWmm), OpeningGeometry.MmToFeet(clrHmm), OpeningGeometry.MmToFeet(clrDmm), spec);

            if (!TempMemory.CreatedIds.Contains(fi.Id)) TempMemory.CreatedIds.Add(fi.Id);
            return fi;
        }

        /// <summary>Keeps the index entry (used for deleted-opening detection) in step with the opening's record.</summary>
        private static void UpdateIndexFromRecord(Document doc, FamilyInstance fi)
        {
            var rec = OpeningLinkStorage.TryReadLink(fi);
            if (rec == null) return;
            var entry = OpeningLinkStorage.ReadIndexEntries(doc).FirstOrDefault(e => e.OpeningUniqueId == fi.UniqueId);
            if (entry == null) return;
            entry.CenterXyz = rec.OpeningCenterXyz;
            entry.WidthMm = rec.OpeningWidthMm;
            entry.HeightMm = rec.OpeningHeightMm;
            entry.DepthMm = rec.OpeningDepthMm;
            entry.ClearanceMm = rec.ClearanceMm;
            entry.ClearanceHeightMm = rec.ClearanceHeightMm;
            entry.ClearanceDepthMm = rec.ClearanceDepthMm;
            entry.Placement = rec.Notes ?? "";
            OpeningLinkStorage.AddOrUpdateIndexEntry(doc, entry);
        }

        // ------------------------------------------------------------------
        // Allowed exception / unlink / delete
        // ------------------------------------------------------------------

        private void DoSetAllowed(Document doc, List<OpeningManagerItem> items, bool allowed, string reason)
        {
            if (items == null || items.Count == 0) return;
            int changed = 0, skipped = 0;

            using (var t = new Transaction(doc, allowed ? L.T("Avade haldur – märgi lubatuks") : L.T("Avade haldur – eemalda lubatud märge")))
            {
                t.Start();
                foreach (var item in items)
                {
                    var opening = string.IsNullOrEmpty(item.OpeningUniqueId) ? null : doc.GetElement(item.OpeningUniqueId);
                    var rec = opening != null ? OpeningLinkStorage.TryReadLink(opening) : null;
                    if (rec == null) { skipped++; continue; }

                    rec.IsAllowedException = allowed;
                    rec.AllowedBy = allowed ? Environment.UserName : "";
                    rec.AllowedUtc = allowed ? DateTime.UtcNow.ToString("o") : "";
                    rec.AllowedReason = allowed ? (reason ?? "") : "";
                    OpeningLinkStorage.SaveLink(opening, rec);
                    changed++;
                }
                t.Commit();
            }

            OpeningManagerLog.Info((allowed ? "Allowed " : "Cleared allowed for ") + changed + " opening(s)");
            if (skipped > 0)
                Notify(L.F("{0} rida jäeti vahele – kustutatud ava ei saa lubatuks märkida.", skipped), true);
            DoRefresh(doc);
        }

        private void DoUnlink(Document doc, List<OpeningManagerItem> items)
        {
            if (items == null || items.Count == 0) return;
            using (var t = new Transaction(doc, L.T("Avade haldur – eemalda seos")))
            {
                t.Start();
                foreach (var item in items)
                {
                    var opening = string.IsNullOrEmpty(item.OpeningUniqueId) ? null : doc.GetElement(item.OpeningUniqueId);
                    if (opening != null) OpeningLinkStorage.RemoveLink(opening);
                    OpeningLinkStorage.RemoveIndexEntry(doc, item.OpeningUniqueId);
                }
                t.Commit();
            }
            OpeningManagerLog.Info("Unlinked " + items.Count + " opening(s)");
            DoRefresh(doc);
        }

        private void DoDelete(Document doc, List<OpeningManagerItem> items)
        {
            if (items == null || items.Count == 0) return;
            using (var t = new Transaction(doc, L.T("Avade haldur – kustuta avad")))
            {
                t.Start();
                foreach (var item in items)
                {
                    var opening = string.IsNullOrEmpty(item.OpeningUniqueId) ? null : doc.GetElement(item.OpeningUniqueId);
                    if (opening != null)
                    {
                        TempMemory.CreatedIds.Remove(opening.Id);
                        doc.Delete(opening.Id);
                    }
                    OpeningLinkStorage.RemoveIndexEntry(doc, item.OpeningUniqueId);
                }
                t.Commit();
            }
            OpeningManagerLog.Info("Deleted " + items.Count + " opening(s)");
            DoRefresh(doc);
        }

        // ------------------------------------------------------------------
        // Missing openings on the plan
        // ------------------------------------------------------------------

        /// <summary>
        /// Puts a red marker on a floor plan at every missing opening. With a focus row, opens a plan of that
        /// opening's level and zooms to it; otherwise marks the active plan (or opens one for the first row).
        /// </summary>
        private void DoShowOnPlan(UIDocument uiDoc, Document doc, List<OpeningManagerItem> items, OpeningManagerItem focus)
        {
            var spots = (items ?? new List<OpeningManagerItem>())
                .Select(MarkerPoint)
                .Where(p => p != null)
                .ToList();
            var focusPoint = focus != null ? MarkerPoint(focus) : null;
            if (focusPoint != null && !spots.Any(p => p.IsAlmostEqualTo(focusPoint))) spots.Add(focusPoint);

            if (spots.Count == 0)
            {
                Notify(L.T("Puuduvaid avasid pole – plaanile pole midagi märkida."), false);
                return;
            }

            var anchor = focusPoint ?? spots[0];
            var plan = uiDoc.ActiveView as ViewPlan;
            if (focusPoint != null || plan == null || plan.ViewType != ViewType.FloorPlan)
                plan = FindPlanFor(doc, anchor.Z) ?? plan;
            if (plan == null)
            {
                Notify(L.T("Korruse plaanivaadet ei leitud."), true);
                return;
            }

            if (uiDoc.ActiveView == null || uiDoc.ActiveView.Id != plan.Id)
                uiDoc.ActiveView = plan;

            var shown = PlanMarkers.Show(doc, plan, spots);

            if (focusPoint != null)
            {
                try
                {
                    var uiView = uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == plan.Id);
                    var r = OpeningGeometry.MmToFeet(2500);
                    if (uiView != null)
                        uiView.ZoomAndCenterRectangle(new XYZ(focusPoint.X - r, focusPoint.Y - r, focusPoint.Z),
                                                      new XYZ(focusPoint.X + r, focusPoint.Y + r, focusPoint.Z));
                }
                catch { }
            }

            Notify(shown > 0
                ? L.F("Plaanile „{0}“ märgiti {1} puuduvat ava.", plan.Name, shown)
                : L.T("Markereid ei õnnestunud kuvada."), shown == 0);
        }

        private static XYZ MarkerPoint(OpeningManagerItem item) =>
            item?.LastKnownCenter ?? item?.ExpectedCenter ?? item?.CurrentCenter;

        /// <summary>A floor plan of the level at or just below the given elevation.</summary>
        private static ViewPlan FindPlanFor(Document doc, double z)
        {
            var plans = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null)
                .ToList();
            if (plans.Count == 0) return null;

            var below = plans.Where(v => v.GenLevel.Elevation <= z + 1e-6).ToList();
            var pool = below.Count > 0 ? below : plans;
            var bestElevation = below.Count > 0
                ? pool.Max(v => v.GenLevel.Elevation)
                : pool.Min(v => v.GenLevel.Elevation);
            return pool.Where(v => Math.Abs(v.GenLevel.Elevation - bestElevation) < 1e-6)
                       .OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
                       .FirstOrDefault();
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private View3D EnsureFocus3DView(Document doc)
        {
            var existing = new FilteredElementCollector(doc)
                .OfClass(typeof(View3D))
                .Cast<View3D>()
                .FirstOrDefault(v => !v.IsTemplate && v.Name.Equals(FocusViewName, StringComparison.OrdinalIgnoreCase));

            if (existing != null) return existing;

            try
            {
                using (var t = new Transaction(doc, "RedeliAvad – Create Focus View"))
                {
                    t.Start();
                    var vft = new FilteredElementCollector(doc)
                        .OfClass(typeof(ViewFamilyType))
                        .Cast<ViewFamilyType>()
                        .FirstOrDefault(x => x.ViewFamily == ViewFamily.ThreeDimensional);

                    if (vft == null)
                    {
                        t.RollBack();
                        Notify(L.T("3D-vaate tüüpi ei leitud."), true);
                        return null;
                    }

                    var v3d = View3D.CreateIsometric(doc, vft.Id);
                    v3d.Name = FocusViewName;
                    v3d.DisplayStyle = DisplayStyle.Shading;
                    v3d.DetailLevel = ViewDetailLevel.Medium;
                    v3d.IsSectionBoxActive = true;
                    t.Commit();
                    return v3d;
                }
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("EnsureFocus3DView failed", ex);
                return null;
            }
        }

        private void Notify(string text, bool isError)
        {
            var cb = Message;
            if (cb != null) cb(text, isError);
        }
    }
}
