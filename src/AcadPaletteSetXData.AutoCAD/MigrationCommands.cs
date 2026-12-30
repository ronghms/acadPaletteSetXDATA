using System;
using System.Collections.Generic;
using System.Linq;
using AcadPaletteSetXData.Core;
#if NANOCAD
using HostMgd.ApplicationServices;
using Teigha.DatabaseServices;
using HostMgd.EditorInput;
using Teigha.Runtime;
using AcApplication = HostMgd.ApplicationServices.Application;
#else
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcApplication = Autodesk.AutoCAD.ApplicationServices.Core.Application;
#endif
using static AcadPaletteSetXData.AutoCAD.SchemaCommands;

[assembly: CommandClass(typeof(AcadPaletteSetXData.AutoCAD.MigrationCommands))]

namespace AcadPaletteSetXData.AutoCAD;

/// <summary>
/// <c>VELEC_MIGRATE</c> and <c>VELEC_CHECK</c> (TZXDATA stage 9). Both read the whole drawing (model space, layouts
/// and blocks) or the pickfirst set, print the report and change the drawing only after confirmation, in one
/// transaction and one Undo step (TZXDATA П14).
/// </summary>
public static class MigrationCommands
{
    /// <summary>Reports longer than this open the text window.</summary>
    private const int TextScreenLines = 24;

    /// <summary>
    /// Converts <c>ESMT_LEP_v1.0</c>, v1 strings of <c>BobrovXDATA</c>, XML <c>VisualTreeString</c> and the earlier
    /// <c>SMARTLINE</c> to XDATA v2 by the <c>migration</c> table of the schema and renames Ids by its <c>rename</c>
    /// (TZXDATA П3). Source data is removed only with «Удалить».
    /// </summary>
    [CommandMethod("VELEC_MIGRATE", CommandFlags.Modal | CommandFlags.UsePickSet | CommandFlags.Redraw)]
    public static void Migrate()
    {
        var document = AcApplication.DocumentManager.MdiActiveDocument;
        if (document == null) return;
        var editor = document.Editor;
        try
        {
            var values = AutoCadSchemaCaches.ValuesFor(document);
            var schema = values.Schema;
            if (schema.Schema is null)
            {
                editor.WriteMessage("\n图纸中没有参数架构（字典 {0}）；请执行 VELEC_SCHEMA_IMPORT。\n", DrawingNames.NodRoot);
                return;
            }
            var scan = ScanDrawing(document);
            var choice = Keyword(editor, "\n原始数据", "Keep", ("Keep", "保存"), ("Remove", "删除"));
            if (choice is null) return;
            var migration = new SchemaMigration(schema, choice == "Remove");
            var results = scan.Writable.Select(item => migration.Migrate(item.Snapshot)).ToArray();
            var lines = SchemaMigration.Report(results, migration.RemoveSources).ToList();
            AddLocked(lines, scan, scan.Locked.Where(item => SchemaMigration.FindSources(item.Snapshot).Count != 0 || HasRenames(migration, item.Snapshot, schema)));
            Show(editor, lines);
            var changed = results.Where(result => result.Changed).Select(result => result.Handle).ToArray();
            if (changed.Length == 0) { editor.WriteMessage("\n没有需要迁移的内容；图纸未修改。\n"); return; }
            if (Keyword(editor, "\n是否执行迁移？", "No", ("Yes", "是"), ("No", "否")) != "Yes") return;
            var written = Write(document, values, scan, changed, ("VELEC_MIGRATE", "XDATA 迁移"), before => migration.Migrate(before).After);
            editor.WriteMessage("\n已迁移 {0} 个对象。输入 U 可一次撤销。\n", written);
        }
        catch (System.Exception error) { editor.WriteMessage("\n迁移失败：{0}\n", error.Message); }
    }

    /// <summary>
    /// Checks duplicates of <c>DEVICE_ID</c>, data outside the schema, <c>Enum</c> keys, the limits of 255 bytes per string
    /// and 16 KB per object and the <c>Persist</c> results; then offers new GUIDs for the copies and the recalculation.
    /// </summary>
    [CommandMethod("VELEC_CHECK", CommandFlags.Modal | CommandFlags.UsePickSet | CommandFlags.Redraw)]
    public static void Check()
    {
        var document = AcApplication.DocumentManager.MdiActiveDocument;
        if (document == null) return;
        var editor = document.Editor;
        try
        {
            var values = AutoCadSchemaCaches.ValuesFor(document);
            var schema = values.Schema;
            if (schema.Schema is null)
                editor.WriteMessage("\n图纸中没有参数架构（字典 {0}）：将检查重复项 {1}、限制及旧格式。",
                    DrawingNames.NodRoot, XDataV2.DeviceIdKey);
            foreach (var issue in schema.Read.Issues) editor.WriteMessage("\n架构：{0}", issue);
            var scan = ScanDrawing(document);
            var check = new DrawingCheck(schema);
            var report = check.Run(scan.All.Select(item => item.Snapshot).ToArray());
            var lines = report.Lines().ToList();
            var fixable = report.Targets(DrawingFix.All);
            AddLocked(lines, scan, scan.Locked.Where(item => fixable.Contains(item.Snapshot.Handle, StringComparer.OrdinalIgnoreCase)));
            Show(editor, lines);
            if (fixable.Count == 0) return;
            var choice = Keyword(editor, "\n修正", "No", ("Duplicates", "重复项"), ("Persist", "Persist"), ("All", "全部"), ("No", "否"));
            var fix = choice switch { "Duplicates" => DrawingFix.Duplicates, "Persist" => DrawingFix.Persist, "All" => DrawingFix.All, _ => DrawingFix.None };
            var locked = new HashSet<string>(scan.Locked.Select(item => item.Snapshot.Handle), StringComparer.OrdinalIgnoreCase);
            var targets = report.Targets(fix).Where(handle => !locked.Contains(handle)).ToArray();
            if (targets.Length == 0) { editor.WriteMessage("\n图纸未修改。\n"); return; }
            var written = Write(document, values, scan, targets, ("VELEC_CHECK", "XDATA 检查"), before => check.Fix(before, report, fix));
            foreach (var error in check.FixErrors) editor.WriteMessage("\n  × {0}", error);
            editor.WriteMessage("\n已修正 {0} 个对象。输入 U 可一次撤销。\n", written);
        }
        catch (System.Exception error) { editor.WriteMessage("\n检查失败：{0}\n", error.Message); }
    }

    private static bool HasRenames(SchemaMigration migration, EntityDataSnapshot snapshot, SchemaSnapshot schema) =>
        migration.Map.Renames.Count != 0 && XDataV2.Read(snapshot, schema).Values.Any(value => migration.Map.Renames.ContainsKey(value.Id));

    private static void AddLocked(List<string> lines, DrawingScan scan, IEnumerable<Entry> skipped)
    {
        var handles = skipped.Select(item => item.Snapshot.Handle).ToArray();
        if (handles.Length != 0)
            lines.Add("已跳过锁定图层上的对象（" + handles.Length + "): " + string.Join(", ", handles.Take(20)) + (handles.Length > 20 ? ", …" : "") + ".");
        lines.Insert(0, scan.Selected ? "对象：已选中的（" + scan.All.Count + ")." : "对象：整个图纸（" + scan.All.Count + ").");
    }

    private static void Show(Editor editor, IReadOnlyList<string> lines)
    {
        WriteLines(editor, lines);
#if !NANOCAD
        // HostMgd exposes DisplayTextScreen as a stub. Keep the report in command history there.
        if (lines.Count > TextScreenLines) Application.DisplayTextScreen = true;
#endif
    }

    /// <summary>Writes the chosen objects in one transaction: an error in any of them writes nothing.</summary>
    private static int Write(Document document, ObjectValuesCache values, DrawingScan scan, IReadOnlyList<string> handles, (string Global, string Local) command,
        Func<EntityDataSnapshot, EntityDataSnapshot> change)
    {
        var ids = handles.Select(handle => scan.All.First(item => string.Equals(item.Snapshot.Handle, handle, StringComparison.OrdinalIgnoreCase)).Id).ToArray();
        var written = new XDataWriter(targets => new AutoCadXDataWriteTransaction(document, targets, ids, command), values).WriteEach(handles, change);
        return written.Count;
    }

    /// <summary>
    /// Detached data of every entity of the drawing, or of the pickfirst set. Objects of external references are not read;
    /// objects on locked layers are read but not written.
    /// </summary>
    private static DrawingScan ScanDrawing(Document document)
    {
        var database = document.Database;
        var implied = document.Editor.SelectImplied();
        var selected = implied.Status == PromptStatus.OK && implied.Value != null ? implied.Value.GetObjectIds() : null;
        var entries = new List<Entry>();
        using var transaction = database.TransactionManager.StartOpenCloseTransaction();
        var reader = new AutoCadDataReader(transaction);
        var lockedLayers = new Dictionary<ObjectId, bool>();
        void Add(ObjectId id)
        {
            if (!(transaction.GetObject(id, OpenMode.ForRead) is Entity entity)) return;
            if (!lockedLayers.TryGetValue(entity.LayerId, out var locked))
                lockedLayers[entity.LayerId] = locked = transaction.GetObject(entity.LayerId, OpenMode.ForRead) is LayerTableRecord layer && layer.IsLocked;
            entries.Add(new Entry(id, reader.ReadEntity(entity), locked));
        }
        if (selected != null)
            foreach (var id in selected) Add(id);
        else
        {
            var blocks = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
            foreach (ObjectId blockId in blocks)
            {
                var block = (BlockTableRecord)transaction.GetObject(blockId, OpenMode.ForRead);
                if (block.IsFromExternalReference || block.IsDependent) continue;
                foreach (ObjectId id in block) Add(id);
            }
        }
        transaction.Commit();
        return new DrawingScan(selected != null, entries);
    }

    private sealed class Entry
    {
        public Entry(ObjectId id, EntityDataSnapshot snapshot, bool locked) { Id = id; Snapshot = snapshot; Locked = locked; }
        public ObjectId Id { get; }
        public EntityDataSnapshot Snapshot { get; }
        public bool Locked { get; }
    }

    private sealed class DrawingScan
    {
        public DrawingScan(bool selected, IReadOnlyList<Entry> all) { Selected = selected; All = all; }
        public bool Selected { get; }
        public IReadOnlyList<Entry> All { get; }
        public IEnumerable<Entry> Writable => All.Where(item => !item.Locked);
        public IEnumerable<Entry> Locked => All.Where(item => item.Locked);
    }
}
