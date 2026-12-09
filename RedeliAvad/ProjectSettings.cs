using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json;

namespace RedeliAvad
{
    /// <summary>Opening shape chosen in the window.</summary>
    public enum OpeningShapeKind
    {
        Rectangular,
        Round
    }

    /// <summary>Vertical alignment of an opening on its cable tray.</summary>
    public enum OpeningAlignment
    {
        /// <summary>Opening bottom flush with the tray bottom (optionally lowered by a clearance).</summary>
        Bottom,
        /// <summary>Opening centred on the tray (the height clearance is added above and below).</summary>
        Center
    }

    /// <summary>
    /// Settings that belong to one Revit project: which linked model, which opening shape, alignment and sizes.
    ///
    /// Where they live:
    ///  - On this computer: C:\ProgramData\RK Tools\RedeliAvad\projects.json, keyed by the project file
    ///    (central model path for workshared models). Written whenever the user changes something.
    ///  - In the project itself: a DataStorage element (Extensible Storage). Written only inside the
    ///    placement transaction, so saving settings never adds an undo step of its own; colleagues who open
    ///    the project after a run start from the same settings.
    /// Reading prefers this computer's copy (the user's latest choice), then the project's.
    /// </summary>
    public class ProjectSettings
    {
        public string LinkUniqueId { get; set; }
        public string LinkName { get; set; }

        public OpeningShapeKind Shape { get; set; } = OpeningShapeKind.Rectangular;

        /// <summary>Linked elements that get openings. Older settings have none of these: all on.</summary>
        public bool HostWalls { get; set; } = true;
        public bool HostBeams { get; set; } = true;
        public bool HostFloors { get; set; } = true;
        public bool HostOther { get; set; } = true;

        [JsonIgnore]
        public HostKinds Hosts =>
            (HostWalls ? HostKinds.Walls : HostKinds.None) |
            (HostBeams ? HostKinds.Beams : HostKinds.None) |
            (HostFloors ? HostKinds.Floors : HostKinds.None) |
            (HostOther ? HostKinds.Other : HostKinds.None);

        /// <summary>Use the family chosen in Settings instead of the built-in Ava / Ava_Umar.</summary>
        public bool UseCustomFamily { get; set; }
        public string CustomFamilyName { get; set; }
        public string CustomTypeName { get; set; }

        public OpeningAlignment Alignment { get; set; } = OpeningAlignment.Bottom;
        /// <summary>Bottom alignment: also leave room below the tray.</summary>
        public bool AddBelow { get; set; }
        public double BelowMm { get; set; } = 50;

        public double ExtWidthMm { get; set; } = 50;
        public double ExtDepthMm { get; set; } = 50;
        public double ExtHeightMm { get; set; } = 50;

        public double RoundDiameterMm { get; set; } = 110;
        public ProjectSettings Clone() => (ProjectSettings)MemberwiseClone();

        public int RoundCount { get; set; } = 1;
        /// <summary>Keep a gap between round openings that don't fit the tray width (off = touching).</summary>
        public bool RoundGap { get; set; }
        public double RoundGapMm { get; set; } = 10;

        // ------------------------------------------------------------------ storage

        private const string LocalFilePath = @"C:\ProgramData\RK Tools\RedeliAvad\projects.json";
        private static readonly Guid SchemaGuid = new Guid("5E0B7C1A-2D94-4F6B-8A3E-91C4D07F2B6E");
        private const string SchemaName = "RKToolsRedeliAvadSettings";
        private const string FieldJson = "Json";

        /// <summary>Identifies the project across sessions: central path, else file path, else title.</summary>
        public static string KeyFor(Document doc)
        {
            if (doc == null) return "";
            try
            {
                if (doc.IsWorkshared)
                {
                    var central = doc.GetWorksharingCentralModelPath();
                    if (central != null)
                    {
                        var p = ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
                        if (!string.IsNullOrWhiteSpace(p)) return p.Trim().ToLowerInvariant();
                    }
                }
            }
            catch { }
            if (!string.IsNullOrWhiteSpace(doc.PathName)) return doc.PathName.Trim().ToLowerInvariant();
            return (doc.Title ?? "").Trim().ToLowerInvariant();
        }

        /// <summary>This computer's copy, else the project's copy, else null (first use).</summary>
        public static ProjectSettings Load(Document doc)
        {
            var local = LoadLocal(KeyFor(doc));
            if (local != null) return local;
            return LoadFromDocument(doc);
        }

        public void SaveLocal(Document doc)
        {
            try
            {
                var key = KeyFor(doc);
                if (string.IsNullOrEmpty(key)) return;
                var all = ReadLocalFile();
                all[key] = this;
                Directory.CreateDirectory(Path.GetDirectoryName(LocalFilePath));
                File.WriteAllText(LocalFilePath, JsonConvert.SerializeObject(all, Formatting.Indented));
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Saving project settings failed", ex);
            }
        }

        /// <summary>Writes the settings into the project. Caller must have an open transaction.</summary>
        public void SaveToDocument(Document doc)
        {
            if (doc == null || doc.IsReadOnly) return;
            try
            {
                var schema = GetSchema();
                var ds = FindStorage(doc, schema) ?? DataStorage.Create(doc);
                var entity = new Entity(schema);
                entity.Set(FieldJson, JsonConvert.SerializeObject(this));
                ds.SetEntity(entity);
            }
            catch (Exception ex)
            {
                // Never let settings break a placement run (e.g. element borrowed by a colleague).
                OpeningManagerLog.Error("Saving project settings into the model failed", ex);
            }
        }

        private static ProjectSettings LoadLocal(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            ProjectSettings s;
            return ReadLocalFile().TryGetValue(key, out s) ? s : null;
        }

        private static Dictionary<string, ProjectSettings> ReadLocalFile()
        {
            try
            {
                if (File.Exists(LocalFilePath))
                {
                    var all = JsonConvert.DeserializeObject<Dictionary<string, ProjectSettings>>(File.ReadAllText(LocalFilePath));
                    if (all != null) return new Dictionary<string, ProjectSettings>(all, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Reading project settings failed", ex);
            }
            return new Dictionary<string, ProjectSettings>(StringComparer.OrdinalIgnoreCase);
        }

        private static ProjectSettings LoadFromDocument(Document doc)
        {
            if (doc == null) return null;
            try
            {
                var schema = Schema.Lookup(SchemaGuid);
                if (schema == null) return null; // never written in this session or this project
                var ds = FindStorage(doc, schema);
                if (ds == null) return null;
                var json = ds.GetEntity(schema).Get<string>(FieldJson);
                return string.IsNullOrEmpty(json) ? null : JsonConvert.DeserializeObject<ProjectSettings>(json);
            }
            catch (Exception ex)
            {
                OpeningManagerLog.Error("Reading project settings from the model failed", ex);
                return null;
            }
        }

        private static Schema GetSchema()
        {
            var schema = Schema.Lookup(SchemaGuid);
            if (schema != null) return schema;

            var sb = new SchemaBuilder(SchemaGuid);
            sb.SetSchemaName(SchemaName);
            sb.SetVendorId("RKTL");
            sb.SetReadAccessLevel(AccessLevel.Public);
            sb.SetWriteAccessLevel(AccessLevel.Public);
            sb.SetDocumentation("RK Tools RedeliAvad: per-project window settings (JSON).");
            sb.AddSimpleField(FieldJson, typeof(string));
            return sb.Finish();
        }

        private static DataStorage FindStorage(Document doc, Schema schema)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(DataStorage))
                .Cast<DataStorage>()
                .FirstOrDefault(ds =>
                {
                    try { var e = ds.GetEntity(schema); return e != null && e.IsValid(); }
                    catch { return false; }
                });
        }
    }
}
