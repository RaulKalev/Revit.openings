using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;

namespace RedeliAvad
{
    /// <summary>
    /// Red in-canvas markers where deleted openings stood (Revit temporary graphics: drawn in one view,
    /// never saved in the model, gone when cleared or when Revit closes). One marker set per document;
    /// showing a new set replaces the old one.
    /// </summary>
    internal static class PlanMarkers
    {
        private const string ImageResource = "MissingOpening.bmp";
        private static readonly Dictionary<string, List<int>> Shown = new Dictionary<string, List<int>>();
        private static string _imagePath;

        /// <summary>Marks the points in the view; returns how many markers were added.</summary>
        public static int Show(Document doc, View view, IEnumerable<XYZ> points)
        {
            Clear(doc);
            var image = ImagePath();
            if (image == null || view == null) return 0;

            var manager = TemporaryGraphicsManager.GetTemporaryGraphicsManager(doc);
            var indices = new List<int>();
            foreach (var p in points)
            {
                try { indices.Add(manager.AddControl(new InCanvasControlData(image, p), view.Id)); }
                catch (Exception ex) { OpeningManagerLog.Error("Adding plan marker failed", ex); }
            }
            Shown[Key(doc)] = indices;
            return indices.Count;
        }

        public static bool HasMarkers(Document doc)
        {
            List<int> list;
            return doc != null && Shown.TryGetValue(Key(doc), out list) && list.Count > 0;
        }

        public static void Clear(Document doc)
        {
            if (doc == null) return;
            List<int> list;
            if (!Shown.TryGetValue(Key(doc), out list)) return;
            Shown.Remove(Key(doc));
            try
            {
                var manager = TemporaryGraphicsManager.GetTemporaryGraphicsManager(doc);
                foreach (var i in list)
                {
                    try { manager.RemoveControl(i); } catch { }
                }
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Clearing plan markers failed", ex);
            }
        }

        private static string Key(Document doc) => doc.GetHashCode().ToString() + "|" + (doc.PathName ?? doc.Title);

        /// <summary>The marker image (24-bit BMP; RGB 0,128,128 is drawn transparent) extracted to %TEMP%.</summary>
        private static string ImagePath()
        {
            if (_imagePath != null && File.Exists(_imagePath)) return _imagePath;
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(ImageResource, StringComparison.OrdinalIgnoreCase));
                if (name == null) return null;
                var dir = Path.Combine(Path.GetTempPath(), "RedeliAvad");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, ImageResource);
                using (var src = asm.GetManifestResourceStream(name))
                using (var dst = File.Create(path))
                    src.CopyTo(dst);
                _imagePath = path;
                return path;
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Extracting marker image failed", ex);
                return null;
            }
        }
    }
}
