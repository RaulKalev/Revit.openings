using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;

namespace RedeliAvad
{
    /// <summary>
    /// How an opening sits on its cable tray, relative to the tray's centre at the wall:
    /// vertical clearances above/below the tray, and for round openings the diameter and the sideways offset
    /// of this circle within its row. Stored with each opening (link record Notes field, index entry) so the
    /// Opening Manager validates and recreates openings exactly as they were placed.
    ///
    /// Serialized as "v1;shape=round;align=bottom;top=50;bot=0;lat=-75;d=110;n=3;i=0" (millimetres).
    /// Openings placed by older versions have no spec: they are centred, with the height clearance on both sides.
    /// </summary>
    public class PlacementSpec
    {
        private const string Prefix = "v1;";

        public OpeningShapeKind Shape { get; set; } = OpeningShapeKind.Rectangular;
        public OpeningAlignment Alignment { get; set; } = OpeningAlignment.Center;
        /// <summary>Clearance above the tray top (rectangular openings).</summary>
        public double TopMm { get; set; }
        /// <summary>Clearance below the tray bottom.</summary>
        public double BottomMm { get; set; }
        /// <summary>Sideways offset of the opening centre from the tray centre line (round rows).</summary>
        public double LateralMm { get; set; }
        public double DiameterMm { get; set; }
        public int Count { get; set; } = 1;
        public int Index { get; set; }
        /// <summary>
        /// The tray goes up/down through a slab: the opening is centred on the tray (no bottom alignment) and its
        /// row runs across the tray width. Serialized as ";ax=v" (absent = horizontal, as in older versions).
        /// </summary>
        public bool Vertical { get; set; }

        public bool IsRound => Shape == OpeningShapeKind.Round;

        /// <summary>Opening height for a tray of the given height.</summary>
        public double HeightForTrayMm(double trayHeightMm) =>
            IsRound ? DiameterMm : trayHeightMm + TopMm + BottomMm;

        /// <summary>
        /// Offset of the opening centre from the tray centre at the wall, in host coordinates.
        /// trayDirection may be null (fittings): the sideways offset is then skipped.
        /// Vertical openings: no height offset, and the row runs along <paramref name="widthDirection"/>.
        /// </summary>
        public XYZ CenterOffset(double trayHeightMm, XYZ trayDirection, XYZ widthDirection = null)
        {
            if (Vertical)
            {
                var w = widthDirection != null ? new XYZ(widthDirection.X, widthDirection.Y, 0) : null;
                if (w == null || w.GetLength() < 1e-6 || Math.Abs(LateralMm) < 1e-6) return XYZ.Zero;
                return w.Normalize() * OpeningGeometry.MmToFeet(LateralMm);
            }

            double dzMm;
            if (IsRound)
            {
                dzMm = Alignment == OpeningAlignment.Bottom
                    ? -trayHeightMm / 2.0 - BottomMm + DiameterMm / 2.0
                    : 0.0;
            }
            else
            {
                dzMm = Alignment == OpeningAlignment.Bottom ? (TopMm - BottomMm) / 2.0 : 0.0;
            }

            var offset = new XYZ(0, 0, OpeningGeometry.MmToFeet(dzMm));
            var side = SideVector(trayDirection);
            if (side != null && Math.Abs(LateralMm) > 1e-6)
                offset += side * OpeningGeometry.MmToFeet(LateralMm);
            return offset;
        }

        /// <summary>Horizontal unit vector across the tray (left of its direction); null if unknown or vertical.</summary>
        public static XYZ SideVector(XYZ trayDirection)
        {
            if (trayDirection == null) return null;
            var flat = new XYZ(trayDirection.X, trayDirection.Y, 0);
            if (flat.GetLength() < 1e-6) return null;
            flat = flat.Normalize();
            return new XYZ(-flat.Y, flat.X, 0);
        }

        /// <summary>Evenly spaced centre offsets of n circles across a tray of the given width.</summary>
        /// <summary>
        /// Lateral offsets (mm, from the tray centre line) of <paramref name="count"/> round openings.
        /// They are spread evenly over the tray width; when they don't fit, they sit side by side
        /// (<paramref name="gapMm"/> apart, 0 = touching) and the row grows past the tray edges, still centred.
        /// </summary>
        public static IList<double> RowOffsetsMm(double trayWidthMm, int count, double diameterMm = 0.0, double gapMm = 0.0)
        {
            var n = Math.Max(1, count);
            var w = trayWidthMm > 0.1 ? trayWidthMm : 0.0;
            var pitch = w / n;
            if (diameterMm > 0.1) pitch = Math.Max(pitch, diameterMm + Math.Max(0.0, gapMm));
            return Enumerable.Range(0, n).Select(i => (i - (n - 1) / 2.0) * pitch).ToList();
        }

        // ------------------------------------------------------------------ serialization

        public override string ToString()
        {
            var c = CultureInfo.InvariantCulture;
            return Prefix +
                   "shape=" + (IsRound ? "round" : "rect") +
                   ";align=" + (Alignment == OpeningAlignment.Bottom ? "bottom" : "center") +
                   ";top=" + TopMm.ToString("0.###", c) +
                   ";bot=" + BottomMm.ToString("0.###", c) +
                   ";lat=" + LateralMm.ToString("0.###", c) +
                   ";d=" + DiameterMm.ToString("0.###", c) +
                   ";n=" + Count.ToString(c) +
                   ";i=" + Index.ToString(c) +
                   (Vertical ? ";ax=v" : "");
        }

        /// <summary>Null when the text is empty or not a spec (openings from older versions).</summary>
        public static PlacementSpec TryParse(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            try
            {
                var spec = new PlacementSpec();
                var c = CultureInfo.InvariantCulture;
                foreach (var part in text.Substring(Prefix.Length).Split(';'))
                {
                    var kv = part.Split(new[] { '=' }, 2);
                    if (kv.Length != 2) continue;
                    var v = kv[1];
                    double d;
                    int n;
                    switch (kv[0])
                    {
                        case "shape": spec.Shape = v == "round" ? OpeningShapeKind.Round : OpeningShapeKind.Rectangular; break;
                        case "align": spec.Alignment = v == "bottom" ? OpeningAlignment.Bottom : OpeningAlignment.Center; break;
                        case "top": if (double.TryParse(v, NumberStyles.Float, c, out d)) spec.TopMm = d; break;
                        case "bot": if (double.TryParse(v, NumberStyles.Float, c, out d)) spec.BottomMm = d; break;
                        case "lat": if (double.TryParse(v, NumberStyles.Float, c, out d)) spec.LateralMm = d; break;
                        case "d": if (double.TryParse(v, NumberStyles.Float, c, out d)) spec.DiameterMm = d; break;
                        case "n": if (int.TryParse(v, NumberStyles.Integer, c, out n)) spec.Count = n; break;
                        case "i": if (int.TryParse(v, NumberStyles.Integer, c, out n)) spec.Index = n; break;
                        case "ax": spec.Vertical = v == "v"; break;
                    }
                }
                return spec;
            }
            catch
            {
                return null;
            }
        }
    }
}
