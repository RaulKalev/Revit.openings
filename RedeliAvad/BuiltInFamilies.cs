using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;

namespace RedeliAvad
{
    /// <summary>
    /// The opening families that ship inside the plugin (EULE library, Revit 2024 files, upgraded on load):
    ///  - "Ava"      – rectangular opening; instance parameters Width, Height, Depth; origin at the centre.
    ///  - "Ava_Umar" – round opening; type parameter "Diameeter", instance Depth; horizontal types have
    ///                 "Horisontaalne" = Yes. One type per diameter.
    /// A family already in the project is used as it is (the project's version wins); otherwise the embedded
    /// file is loaded the first time it is needed. All methods need an open transaction.
    /// </summary>
    internal static class BuiltInFamilies
    {
        public const string RectFamilyName = "Ava";
        public const string RoundFamilyName = "Ava_Umar";
        private const string DiameterParam = "Diameeter";
        private const string HorizontalParam = "Horisontaalne";
        private const string VerticalParam = "Vertikaalne";

        /// <summary>The rectangular opening type (first type of "Ava").</summary>
        public static FamilySymbol GetRectSymbol(Document doc)
        {
            var family = EnsureFamily(doc, RectFamilyName);
            if (family == null) return null;
            return family.GetFamilySymbolIds()
                .Select(id => doc.GetElement(id) as FamilySymbol)
                .Where(s => s != null)
                .OrderBy(s => s.Name.Equals("Ava_Auto", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => s.Name)
                .FirstOrDefault();
        }

        /// <summary>
        /// A round opening type with the given diameter, horizontal (through walls) or vertical (through slabs);
        /// created when missing by copying a type of the same direction and setting Diameeter and the
        /// Horisontaalne / Vertikaalne switches.
        /// </summary>
        public static FamilySymbol GetRoundSymbol(Document doc, double diameterMm, bool vertical = false)
        {
            var family = EnsureFamily(doc, RoundFamilyName);
            if (family == null) return null;

            var symbols = family.GetFamilySymbolIds()
                .Select(id => doc.GetElement(id) as FamilySymbol)
                .Where(s => s != null)
                .ToList();

            var sameDirection = symbols.Where(s => vertical ? IsVertical(s) : IsHorizontal(s)).ToList();
            var match = sameDirection.FirstOrDefault(s => Math.Abs(DiameterMm(s) - diameterMm) < 0.5);
            if (match != null) return match;

            var template = sameDirection.FirstOrDefault(s => s.Name.Equals("Ava betooni", StringComparison.OrdinalIgnoreCase))
                           ?? sameDirection.FirstOrDefault()
                           ?? symbols.FirstOrDefault();
            if (template == null) return null;

            var name = UniqueTypeName(symbols, "Ø" + diameterMm.ToString("0") + (vertical ? " V" : ""));
            var created = template.Duplicate(name) as FamilySymbol;
            if (created == null) return null;

            created.LookupParameter(DiameterParam)?.Set(OpeningGeometry.MmToFeet(diameterMm));
            created.LookupParameter(HorizontalParam)?.Set(vertical ? 0 : 1);
            created.LookupParameter(VerticalParam)?.Set(vertical ? 1 : 0);
            return created;
        }

        public static bool IsBuiltInFamily(string familyName) =>
            string.Equals(familyName, RectFamilyName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(familyName, RoundFamilyName, StringComparison.OrdinalIgnoreCase);

        public static double DiameterMm(FamilySymbol s)
        {
            var p = s?.LookupParameter(DiameterParam);
            return p != null && p.StorageType == StorageType.Double ? OpeningGeometry.FeetToMm(p.AsDouble()) : 0.0;
        }

        private static bool IsHorizontal(FamilySymbol s)
        {
            var p = s.LookupParameter(HorizontalParam);
            return p == null || p.AsInteger() == 1;
        }

        private static bool IsVertical(FamilySymbol s)
        {
            var v = s.LookupParameter(VerticalParam);
            if (v != null) return v.AsInteger() == 1;
            var h = s.LookupParameter(HorizontalParam);
            return h != null && h.AsInteger() == 0;
        }

        private static string UniqueTypeName(System.Collections.Generic.IEnumerable<FamilySymbol> existing, string baseName)
        {
            var names = existing.Select(s => s.Name).ToList();
            var name = baseName;
            for (int i = 2; names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)); i++)
                name = baseName + " (" + i + ")";
            return name;
        }

        private static Family FindFamily(Document doc, string name) =>
            new FilteredElementCollector(doc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        private static Family EnsureFamily(Document doc, string name)
        {
            var family = FindFamily(doc, name);
            if (family != null) return family;

            var path = ExtractToTemp(name + ".rfa");
            if (path == null) return null;

            Family loaded;
            if (doc.LoadFamily(path, new KeepProjectVersion(), out loaded) && loaded != null)
            {
                OpeningManagerLog.Info("Loaded built-in family " + name);
                return loaded;
            }
            // LoadFamily returns false when a family of that name exists already.
            return FindFamily(doc, name);
        }

        private static string ExtractToTemp(string fileName)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var resource = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(".Families." + fileName, StringComparison.OrdinalIgnoreCase));
                if (resource == null)
                {
                    OpeningManagerLog.Error("Embedded family not found: " + fileName, null);
                    return null;
                }

                var dir = Path.Combine(Path.GetTempPath(), "RedeliAvad");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, fileName);
                using (var src = asm.GetManifestResourceStream(resource))
                using (var dst = File.Create(path))
                    src.CopyTo(dst);
                return path;
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Extracting family " + fileName + " failed", ex);
                return null;
            }
        }

        /// <summary>Never overwrite a family the project already has.</summary>
        private sealed class KeepProjectVersion : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;
                return false;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Project;
                overwriteParameterValues = false;
                return false;
            }
        }
    }
}
