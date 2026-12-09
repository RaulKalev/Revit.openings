using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RedeliAvad
{
    /// <summary>Which kinds of linked-model elements openings are cut into.</summary>
    [Flags]
    public enum HostKinds
    {
        None = 0,
        /// <summary>Walls.</summary>
        Walls = 1,
        /// <summary>Structural framing (beams).</summary>
        Beams = 2,
        /// <summary>Floors, roofs and foundation slabs: vertical trays through slabs.</summary>
        Floors = 4,
        /// <summary>Generic models and other elements from wrongly exported models (e.g. IFC proxies).</summary>
        Other = 8,
        All = Walls | Beams | Floors | Other
    }

    /// <summary>
    /// Categories behind each <see cref="HostKinds"/> value, and the checks that keep the extra categories
    /// accurate: wrongly exported models put walls and slabs into Generic Models, Floors or Roofs, so those are
    /// accepted only where a tray really passes through a plate-like element (see OpeningGeometry.ComputePenetration).
    /// </summary>
    internal static class HostCategories
    {
        private static readonly BuiltInCategory[] WallCats = { BuiltInCategory.OST_Walls };
        private static readonly BuiltInCategory[] BeamCats = { BuiltInCategory.OST_StructuralFraming };
        private static readonly BuiltInCategory[] FloorCats =
        {
            BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_StructuralFoundation
        };
        private static readonly BuiltInCategory[] OtherCats =
        {
            BuiltInCategory.OST_GenericModel
        };

        /// <summary>Thickest element still treated as a wall or slab when it comes from a non-wall category.</summary>
        public const double MaxPlateThicknessMm = 1500.0;

        public static IList<BuiltInCategory> Categories(HostKinds kinds)
        {
            var list = new List<BuiltInCategory>();
            if ((kinds & HostKinds.Walls) != 0) list.AddRange(WallCats);
            if ((kinds & HostKinds.Beams) != 0) list.AddRange(BeamCats);
            if ((kinds & HostKinds.Floors) != 0) list.AddRange(FloorCats);
            if ((kinds & HostKinds.Other) != 0) list.AddRange(OtherCats);
            return list;
        }

        /// <summary>Category filter for the chosen kinds; null when nothing is chosen.</summary>
        public static ElementFilter Filter(HostKinds kinds)
        {
            var cats = Categories(kinds);
            if (cats.Count == 0) return null;
            if (cats.Count == 1) return new ElementCategoryFilter(cats[0]);
            return new LogicalOrFilter(cats.Select(c => (ElementFilter)new ElementCategoryFilter(c)).ToList());
        }

        private static bool IsAny(Element e, BuiltInCategory[] cats) =>
            e != null && cats.Any(c => e.IsCategory(c));

        /// <summary>Native walls and beams: horizontal trays through them keep the original, proven behaviour.</summary>
        public static bool IsWallOrBeam(Element e) => IsAny(e, WallCats) || IsAny(e, BeamCats);

        public static bool IsFloorLike(Element e) => IsAny(e, FloorCats);

        /// <summary>
        /// Elements of the "other" categories that are openings, sleeves or voids themselves (a structural model
        /// often carries its own provision-for-void families as Generic Models). Never cut an opening into those.
        /// </summary>
        public static bool LooksLikeOpening(Element e)
        {
            if (e == null) return false;
            string family = "", type = "";
            try
            {
                var fi = e as FamilyInstance;
                if (fi?.Symbol != null)
                {
                    family = fi.Symbol.Family?.Name ?? "";
                    type = fi.Symbol.Name ?? "";
                }
                else
                {
                    var t = e.Document.GetElement(e.GetTypeId()) as ElementType;
                    family = t?.FamilyName ?? "";
                    type = t?.Name ?? "";
                }
            }
            catch { }
            if (BuiltInFamilies.IsBuiltInFamily(family)) return true;

            var text = (family + " " + type + " " + (e.Name ?? "")).ToLowerInvariant();
            return OpeningWords.Any(w => text.Contains(w));
        }

        private static readonly string[] OpeningWords =
        {
            "opening", "void", "sleeve", "provision", "penetration", "hole",
            "avaus", "läbiviik", "labiviik", "hülss", "hulss", "süvend"
        };

        /// <summary>True when the host needs the stricter "really passes through a plate" checks.</summary>
        public static bool NeedsPlateCheck(Element host) => !IsWallOrBeam(host);
    }
}
