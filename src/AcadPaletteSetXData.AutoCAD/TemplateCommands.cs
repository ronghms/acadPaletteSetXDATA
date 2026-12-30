using System;
using System.Collections.Generic;
using System.Linq;
using AcadPaletteSetXData.Core;
#if NANOCAD
using Teigha.DatabaseServices;
using HostMgd.EditorInput;
using Teigha.Runtime;
using AcApplication = HostMgd.ApplicationServices.Application;
#else
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcApplication = Autodesk.AutoCAD.ApplicationServices.Core.Application;
#endif

[assembly: CommandClass(typeof(AcadPaletteSetXData.AutoCAD.TemplateCommands))]

namespace AcadPaletteSetXData.AutoCAD;

/// <summary>
/// <c>VELEC_TEMPLATE_APPLY</c> (TZXDATA 5.3, 6.4, 6.6): assigns a template of the schema to the selected objects in one
/// transaction and one Undo step; objects without <c>DEVICE_ID</c> get a new GUID, values outside the template are kept.
/// </summary>
public static class TemplateCommands
{
    [CommandMethod("VELEC_TEMPLATE_APPLY", CommandFlags.Modal | CommandFlags.UsePickSet | CommandFlags.Redraw)]
    public static void Apply()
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
            var selection = editor.GetSelection(new PromptSelectionOptions { MessageForAdding = "\n要指定模板的对象" });
            if (selection.Status != PromptStatus.OK) return;
            var ids = selection.Value.GetObjectIds();
            var prompt = new TemplateApply(schema, values.Get(Read(document.Database, ids)));
            if (prompt.Templates.Count == 0 && !prompt.HasTemplate)
            {
                var types = string.Join(", ", prompt.Objects.Select(item => item.EntityType).Distinct(StringComparer.OrdinalIgnoreCase));
                editor.WriteMessage("\n架构中没有覆盖所有选中对象类型（{0}）的模板。\n", types);
                return;
            }
            foreach (var line in prompt.Lines()) editor.WriteMessage("\n  {0}", line);
            string? id;
            while (true)
            {
                var answer = editor.GetString(new PromptStringOptions("\n模板（Id 或编号" + (prompt.HasTemplate ? ", " + TemplateApply.None + " — 无模板" : "") + ")")
                    { AllowSpaces = false });
                if (answer.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(answer.StringResult)) return;
                id = prompt.Parse(answer.StringResult);
                if (id != null) break;
                editor.WriteMessage("\n所选对象不存在该模板：{0}。", answer.StringResult);
            }
            var changes = prompt.Changes(id);
            if (changes == 0) { editor.WriteMessage("\n所有对象均已指定模板 {0}；图纸未修改。\n", id); return; }
            var handles = ids.Select(item => item.Handle.ToString()).ToArray();
            // One transaction for the whole selection: an error in any object (locked layer, v1 format, a wrong type) writes nothing.
            new XDataWriter(targets => new AutoCadXDataWriteTransaction(document, targets, ids), values).WriteSelection(handles, SelectionEdit.SetTemplate(id));
            editor.WriteMessage(id.Length == 0
                ? "\n已取消 {1} 个对象的模板；值已保留。输入 U 可一次撤销。\n"
                : "\n已将模板 {0} 指定给 {1} 个对象。输入 U 可一次撤销。\n", id, changes);
        }
        catch (System.Exception error) { editor.WriteMessage("\n模板未指定：{0}\n", error.Message); }
    }

    /// <summary>Detached snapshots of the chosen objects, as the palette reads them.</summary>
    internal static IReadOnlyList<EntityDataSnapshot> Read(Database database, IEnumerable<ObjectId> ids)
    {
        var snapshots = new List<EntityDataSnapshot>();
        using var transaction = database.TransactionManager.StartOpenCloseTransaction();
        var reader = new AutoCadDataReader(transaction);
        foreach (var id in ids)
            if (transaction.GetObject(id, OpenMode.ForRead) is Entity entity) snapshots.Add(reader.ReadEntity(entity));
        transaction.Commit();
        return snapshots;
    }
}
