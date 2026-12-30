using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace AcadPaletteSetXData.Core;

public enum SchemaIssueSeverity { Error, Warning }

public enum SchemaIssueCode
{
    InvalidJson,
    InvalidFieldType,
    FieldNameCase,
    UnsupportedFormat,
    UnsupportedVersion,
    Required,
    InvalidId,
    ReservedId,
    DuplicateId,
    UnknownType,
    UnknownReference,
    DuplicateReference,
    NotApplicable,
    InvalidDefault,
    InvalidEditor,
    InvalidFormat,
    CyclicFormat,
    InvalidColumn,
    InvalidValue,
    /// <summary>Schema records in the drawing (NOD) are damaged, incomplete or of a newer storage format.</summary>
    InvalidStorage
}

/// <summary>One problem as «объект — поле — причина» (TZXDATA 4.5).</summary>
public sealed class SchemaIssue
{
    public const string SchemaObject = "架构";

    public SchemaIssue(SchemaIssueCode code, string objectPath, string field, string message, SchemaIssueSeverity severity = SchemaIssueSeverity.Error)
    {
        Code = code; Object = objectPath; Field = field; Message = message; Severity = severity;
    }
    public SchemaIssueCode Code { get; }
    public SchemaIssueSeverity Severity { get; }
    public string Object { get; }
    public string Field { get; }
    public string Message { get; }

    public override string ToString() =>
        (Severity == SchemaIssueSeverity.Warning ? "警告：" : "") + Object + " — " + (Field.Length == 0 ? "—" : Field) + " — " + Message;
}

/// <summary>
/// Schema checks shared by JSON import, NOD and the schema editor (TZXDATA 4.5). A schema with
/// errors must not be written to NOD; warnings (unknown types, inapplicable fields) do not block it.
/// </summary>
public sealed class SchemaValidator
{
    public const int MaxIdLength = 64;
    private static readonly Regex IdPattern = new Regex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex SuffixPattern = new Regex("^[A-Za-z][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
    private readonly ParameterTypeRegistry types;

    public SchemaValidator(ParameterTypeRegistry? types = null) { this.types = types ?? ParameterTypeRegistry.Default; }

    public static bool IsValidId(string? id) => id != null && IdPattern.IsMatch(id);

    public IReadOnlyList<SchemaIssue> Validate(ParameterSchema schema)
    {
        var issues = new List<SchemaIssue>();
        if (schema.Format is null) issues.Add(Error(SchemaIssueCode.Required, SchemaIssue.SchemaObject, "format", "未指定格式，应为 \"" + ParameterSchema.FormatName + "\""));
        else if (schema.Format != ParameterSchema.FormatName)
            issues.Add(Error(SchemaIssueCode.UnsupportedFormat, SchemaIssue.SchemaObject, "format", "应为 \"" + ParameterSchema.FormatName + "\""));
        if (schema.Version is null) issues.Add(Error(SchemaIssueCode.Required, SchemaIssue.SchemaObject, "version", "未指定架构版本"));
        else if (schema.Version < 1) issues.Add(Error(SchemaIssueCode.UnsupportedVersion, SchemaIssue.SchemaObject, "version", "版本必须不小于 1"));
        else if (schema.Version > ParameterSchema.CurrentVersion)
            issues.Add(Warning(SchemaIssueCode.UnsupportedVersion, SchemaIssue.SchemaObject, "version",
                "版本高于支持版本（" + ParameterSchema.CurrentVersion.ToString(CultureInfo.InvariantCulture) + "）；未知字段原样保留"));

        CheckIds(schema.Parameters, parameter => parameter.Id, "参数", issues, reserved: true);
        CheckIds(schema.Enums, item => item.Id, "字典", issues, reserved: false);
        CheckIds(schema.Templates, template => template.Id, "模板", issues, reserved: false);
        for (var i = 0; i < schema.Parameters.Count; i++) CheckParameter(schema, schema.Parameters[i], Name("参数", schema.Parameters[i].Id, i), issues);
        for (var i = 0; i < schema.Enums.Count; i++) CheckEnum(schema.Enums[i], Name("字典", schema.Enums[i].Id, i), issues);
        for (var i = 0; i < schema.Templates.Count; i++) CheckTemplate(schema, schema.Templates[i], Name("模板", schema.Templates[i].Id, i), issues);
        CheckCycles(schema, issues);
        CheckMigration(schema, issues);
        return issues;
    }

    private static void CheckIds<T>(IReadOnlyList<T> items, Func<T, string?> id, string kind, List<SchemaIssue> issues, bool reserved)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var value = id(items[i]);
            var name = Name(kind, value, i);
            if (string.IsNullOrEmpty(value)) { issues.Add(Error(SchemaIssueCode.Required, name, "id", "未设置 id")); continue; }
            if (!IsValidId(value))
                issues.Add(Error(SchemaIssueCode.InvalidId, name, "id", "允许拉丁字母、数字和“_”，首字符不能是数字，长度不超过 " + MaxIdLength.ToString(CultureInfo.InvariantCulture)));
            if (reserved && ParameterSchema.ReservedIds.Any(item => ParameterSchema.SameId(item, value)))
                issues.Add(Error(SchemaIssueCode.ReservedId, name, "id", "该名称保留用于 XDATA 系统字段"));
            if (!seen.Add(value!)) issues.Add(Error(SchemaIssueCode.DuplicateId, name, "id", "id 重复（不区分大小写）"));
        }
    }

    private void CheckParameter(ParameterSchema schema, SchemaParameter parameter, string name, List<SchemaIssue> issues)
    {
        if (string.IsNullOrEmpty(parameter.Caption)) issues.Add(Error(SchemaIssueCode.Required, name, "caption", "未指定显示名称"));
        if (string.IsNullOrEmpty(parameter.Type)) { issues.Add(Error(SchemaIssueCode.Required, name, "type", "未设置 类型")); return; }
        var type = types.Find(parameter.Type);
        if (type is null)
        {
            // A type of a newer plugin version is kept and shown as a read-only string (TZXDATA 11).
            issues.Add(Warning(SchemaIssueCode.UnknownType, name, "type", "未知类型 \"" + parameter.Type + "\"；参数将变为只读"));
            return;
        }
        var kind = type.Kind;
        NotApplicable(parameter.Enum != null && kind != ParameterKind.Enum, name, "enum", "Enum", issues);
        NotApplicable(parameter.Format != null && kind != ParameterKind.CalculatedString, name, "format", "CalculatedString", issues);
        NotApplicable(parameter.Persist != null && kind != ParameterKind.CalculatedString, name, "persist", "CalculatedString", issues);
        NotApplicable(parameter.Columns != null && kind != ParameterKind.Table, name, "columns", "Table", issues);
        NotApplicable(parameter.GroupBy != null && kind != ParameterKind.Table, name, "groupBy", "Table", issues);
        NotApplicable(parameter.Key != null && kind != ParameterKind.Table, name, "key", "Table", issues);
        NotApplicable(parameter.Fields != null && kind != ParameterKind.Repeat, name, "fields", "Repeat", issues);

        if (kind == ParameterKind.Enum)
        {
            if (string.IsNullOrEmpty(parameter.Enum)) issues.Add(Error(SchemaIssueCode.Required, name, "enum", "未设置 字典"));
            else if (schema.FindEnum(parameter.Enum) is null) issues.Add(Error(SchemaIssueCode.UnknownReference, name, "enum", "字典 \"" + parameter.Enum + "\" 未找到"));
        }
        if (kind == ParameterKind.CalculatedString) CheckFormat(schema, parameter.Format, name, issues);
        if (kind == ParameterKind.Table) CheckTable(schema, parameter, name, issues);
        if (kind == ParameterKind.Repeat) CheckRepeat(schema, parameter, name, issues);
        if (parameter.Editor != null) CheckEditor(parameter.Editor, kind, name, issues);
        if (parameter.Default != null && type.CheckValue(parameter.Default, parameter, schema) is string problem)
            issues.Add(Error(SchemaIssueCode.InvalidDefault, name, "default", problem));
    }

    private void CheckFormat(ParameterSchema schema, string? format, string name, List<SchemaIssue> issues)
    {
        if (string.IsNullOrEmpty(format)) { issues.Add(Error(SchemaIssueCode.Required, name, "format", "未指定格式字符串")); return; }
        var fragments = CalculatedFormat.Parse(format!, out var error);
        if (error != null) issues.Add(Error(SchemaIssueCode.InvalidFormat, name, "format", error));
        foreach (var reference in fragments.Where(fragment => fragment.Reference != null))
        {
            if (reference.IsExplicitEntityProperty) continue;
            var target = schema.FindParameter(reference.Reference) ?? RepeatField(schema, reference.Reference);
            if (target is null)
            {
                if (reference.UseKey)
                    issues.Add(Error(SchemaIssueCode.InvalidFormat, name, "format", FormulaSet.Reference(reference) + " 仅适用于 Enum"));
                else if (!EntityProperties.IsGeometryId(reference.Reference!))
                    issues.Add(Warning(SchemaIssueCode.UnknownReference, name, "format", FormulaSet.Reference(reference) +
                        ": 参数 架构中未找到；将作为块属性读取"));
            }
            else if (reference.UseKey && Kind(target) != ParameterKind.Enum)
                issues.Add(Error(SchemaIssueCode.InvalidFormat, name, "format", "@@[" + reference.Reference + ":key] 仅适用于 Enum"));
            else if (Kind(target) == ParameterKind.Table)
                issues.Add(Error(SchemaIssueCode.InvalidFormat, name, "format", "@@[" + reference.Reference + "]：Table 不能代入字符串"));
            else if (Kind(target) == ParameterKind.Repeat)
                issues.Add(Error(SchemaIssueCode.InvalidFormat, name, "format", "@@[" + reference.Reference + "]：Repeat 不能代入字符串；请指定记录字段，例如 @@[" +
                    target.Id + "_1_" + (target.Fields?.FirstOrDefault()?.Suffix ?? "字段") + "]"));
        }
    }

    private void CheckTable(ParameterSchema schema, SchemaParameter parameter, string name, List<SchemaIssue> issues)
    {
        if (parameter.Columns is null || parameter.Columns.Count == 0) { issues.Add(Error(SchemaIssueCode.Required, name, "columns", "未设置 列 表格")); return; }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in parameter.Columns)
        {
            var column = schema.FindParameter(id);
            if (column is null) { issues.Add(Error(SchemaIssueCode.UnknownReference, name, "columns", "列 \"" + id + "\": 参数 未找到")); continue; }
            if (!seen.Add(id)) issues.Add(Error(SchemaIssueCode.DuplicateReference, name, "columns", "列 \"" + id + "\" 重复"));
            var type = types.Find(column.Type);
            if (type != null && !type.IsScalar)
                issues.Add(Error(SchemaIssueCode.InvalidColumn, name, "columns", "列 \"" + id + "\": " + type.Name + " 不能嵌入 Table"));
            else if (type?.Kind == ParameterKind.CalculatedString && column.Persist == true)
                issues.Add(Error(SchemaIssueCode.InvalidColumn, name, "columns", "列 \"" + id + "\": 带 persist 的 CalculatedString 不能嵌入 Table"));
        }
        if (parameter.GroupBy != null)
        {
            if (!parameter.Columns.Any(id => ParameterSchema.SameId(id, parameter.GroupBy)))
                issues.Add(Error(SchemaIssueCode.UnknownReference, name, "groupBy", "\"" + parameter.GroupBy + "\" 不是表格的列"));
            else if (Kind(schema.FindParameter(parameter.GroupBy)) != ParameterKind.Enum)
                issues.Add(Error(SchemaIssueCode.InvalidColumn, name, "groupBy", "仅能按 Enum 列分组"));
        }
        if (parameter.Key != null && !parameter.Columns.Any(id => ParameterSchema.SameId(id, parameter.Key)))
            issues.Add(Error(SchemaIssueCode.UnknownReference, name, "key", "\"" + parameter.Key + "\" 不是表格的列"));
    }

    /// <summary>
    /// <c>Repeat</c> (issue #61): every field maps a suffix to a scalar parameter, and the instance Ids
    /// <c>&lt;id&gt;_&lt;n&gt;_&lt;suffix&gt;</c> are valid XDATA Ids that do not collide with declared parameters.
    /// </summary>
    private void CheckRepeat(ParameterSchema schema, SchemaParameter parameter, string name, List<SchemaIssue> issues)
    {
        if (parameter.Fields is null || parameter.Fields.Count == 0) { issues.Add(Error(SchemaIssueCode.Required, name, "fields", "未设置 字段 记录")); return; }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in parameter.Fields)
        {
            var path = "fields." + field.Suffix;
            if (!SuffixPattern.IsMatch(field.Suffix))
                issues.Add(Error(SchemaIssueCode.InvalidId, name, path, "字段后缀：拉丁字母、数字和“_”，首字符不能是数字或“_”"));
            else if (parameter.Id != null && IsValidId(parameter.Id) &&
                     RepeatItems.ItemId(parameter.Id, RepeatItems.CheckedNumber, field.Suffix).Length > MaxIdLength)
                issues.Add(Error(SchemaIssueCode.InvalidId, name, path, "记录 id " + RepeatItems.ItemId(parameter.Id, RepeatItems.CheckedNumber, field.Suffix) +
                    " 长于 " + MaxIdLength.ToString(CultureInfo.InvariantCulture) + " 个字符"));
            if (!seen.Add(field.Suffix)) issues.Add(Error(SchemaIssueCode.DuplicateReference, name, path, "后缀重复（不区分大小写）"));
            var target = schema.FindParameter(field.Parameter);
            if (target is null) { issues.Add(Error(SchemaIssueCode.UnknownReference, name, path, "参数 \"" + field.Parameter + "\" 未找到")); continue; }
            var type = types.Find(target.Type);
            if (type != null && !RepeatItems.IsFieldType(target, types))
                issues.Add(Error(SchemaIssueCode.InvalidColumn, name, path, "参数 \"" + field.Parameter + "\": " + type.Name +
                    " 不能作为记录字段（允许 String、Double、Integer、Boolean、Enum）"));
        }
        if (parameter.Id is null) return;
        foreach (var other in schema.Parameters)
            if (other.Id != null && !ReferenceEquals(other, parameter) && RepeatItems.TryParse(parameter, other.Id, out _, out _))
                issues.Add(Error(SchemaIssueCode.DuplicateId, name, "fields", "参数 " + other.Id + " 与记录字段的 id 相同 " + parameter.Id));
    }

    /// <summary>The field parameter behind a record field Id such as <c>spec_2_Name</c>, or null.</summary>
    private SchemaParameter? RepeatField(ParameterSchema schema, string? id)
    {
        foreach (var repeat in schema.Parameters)
            if (RepeatItems.IsRepeat(repeat, types) && RepeatItems.TryParse(repeat, id, out _, out var field))
                return schema.FindParameter(field!.Parameter);
        return null;
    }

    private static void CheckEditor(ParameterEditor editor, ParameterKind kind, string name, List<SchemaIssue> issues)
    {
        var numeric = kind == ParameterKind.Double || kind == ParameterKind.Integer;
        NotApplicable(editor.Precision != null && kind != ParameterKind.Double, name, "editor.precision", "Double", issues);
        NotApplicable(editor.Min != null && !numeric, name, "editor.min", "Double/Integer", issues);
        NotApplicable(editor.Max != null && !numeric, name, "editor.max", "Double/Integer", issues);
        NotApplicable(editor.MaxLength != null && kind != ParameterKind.String, name, "editor.maxLength", "String", issues);
        NotApplicable(editor.Multiline != null && kind != ParameterKind.String, name, "editor.multiline", "String", issues);
        NotApplicable(editor.AllowCustom != null && kind != ParameterKind.Enum, name, "editor.allowCustom", "Enum", issues);
        if (editor.Precision < 0 || editor.Precision > 15) issues.Add(Error(SchemaIssueCode.InvalidEditor, name, "editor.precision", "允许 0 至 15"));
        if (editor.MaxLength < 1 || editor.MaxLength > ParameterTypeRegistry.MaxStringBytes)
            issues.Add(Error(SchemaIssueCode.InvalidEditor, name, "editor.maxLength", "允许 1 至 " + ParameterTypeRegistry.MaxStringBytes.ToString(CultureInfo.InvariantCulture)));
        if (editor.Min > editor.Max) issues.Add(Error(SchemaIssueCode.InvalidEditor, name, "editor.min", "min 大于 max"));
        if (editor.VstColumn < 1 || editor.VstColumn > 4) issues.Add(Error(SchemaIssueCode.InvalidEditor, name, "editor.vstColumn", "VST 列允许 1 至 4"));
    }

    private static void CheckEnum(SchemaEnum item, string name, List<SchemaIssue> issues)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < item.Items.Count; i++)
        {
            var key = item.Items[i].Key;
            var itemName = name + " / 元素 " + (string.IsNullOrEmpty(key) ? "#" + (i + 1).ToString(CultureInfo.InvariantCulture) : key);
            if (string.IsNullOrEmpty(key)) { issues.Add(Error(SchemaIssueCode.Required, itemName, "key", "未设置 键")); continue; }
            if (key!.Trim() != key) issues.Add(Error(SchemaIssueCode.InvalidValue, itemName, "key", "键不能以空格开头或结尾"));
            if (ParameterTypeRegistry.Utf8Length(key) > ParameterTypeRegistry.MaxStringBytes)
                issues.Add(Error(SchemaIssueCode.InvalidValue, itemName, "key", "键 长于 " + ParameterTypeRegistry.MaxStringBytes.ToString(CultureInfo.InvariantCulture) + " 字节 UTF-8"));
            if (!seen.Add(key)) issues.Add(Error(SchemaIssueCode.DuplicateId, itemName, "key", "键在字典中重复"));
        }
    }

    private void CheckTemplate(ParameterSchema schema, SchemaTemplate template, string name, List<SchemaIssue> issues)
    {
        if (template.EntityTypes != null && template.EntityTypes.Any(string.IsNullOrWhiteSpace))
            issues.Add(Error(SchemaIssueCode.InvalidValue, name, "entityTypes", "空图元类型"));
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in template.Parameters)
        {
            if (string.IsNullOrEmpty(reference.Id)) { issues.Add(Error(SchemaIssueCode.Required, name, "parameters", "引用了无 id 的参数")); continue; }
            var parameter = schema.FindParameter(reference.Id);
            if (parameter is null) { issues.Add(Error(SchemaIssueCode.UnknownReference, name, "parameters", "参数 \"" + reference.Id + "\" 未找到")); continue; }
            if (!seen.Add(reference.Id!)) issues.Add(Error(SchemaIssueCode.DuplicateReference, name, "parameters", "参数 \"" + reference.Id + "\" 重复"));
            if (Kind(parameter) == ParameterKind.CalculatedString && reference.Default is JsonString text)
            {
                if (text.Value.Length == 0) continue;
                overrides[reference.Id!] = text.Value;
                CheckFormat(schema, text.Value, name + " / " + reference.Id + ".default", issues);
            }
            else if (reference.Default != null && types.Find(parameter.Type)?.CheckValue(reference.Default, parameter, schema) is string problem)
                issues.Add(Error(SchemaIssueCode.InvalidDefault, name, "parameters", reference.Id + ".default: " + problem));
        }
        if (overrides.Count != 0) CheckCycles(schema, issues, overrides, name);
    }

    /// <summary>Depth-first search over CalculatedString → CalculatedString references; each cycle is reported once.</summary>
    private void CheckCycles(ParameterSchema schema, List<SchemaIssue> issues, Dictionary<string, string>? overrides = null, string? template = null)
    {
        var formulas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in schema.Parameters)
            if (parameter.Id != null && Kind(parameter) == ParameterKind.CalculatedString && parameter.Format != null && !formulas.ContainsKey(parameter.Id))
                formulas[parameter.Id] = CalculatedFormat.References(
                    overrides != null && overrides.TryGetValue(parameter.Id, out var format) ? format : parameter.Format).ToList();
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var path = new List<string>();
        void Visit(string id)
        {
            state[id] = 1;
            path.Add(id);
            foreach (var next in formulas[id].Where(formulas.ContainsKey))
            {
                var canonical = formulas.Keys.First(key => ParameterSchema.SameId(key, next));
                if (!state.TryGetValue(canonical, out var mark)) Visit(canonical);
                else if (mark == 1)
                {
                    var cycle = path.Skip(path.FindIndex(item => ParameterSchema.SameId(item, canonical))).Concat(new[] { canonical });
                    if (overrides != null && !cycle.Any(overrides.ContainsKey)) continue;
                    issues.Add(Error(SchemaIssueCode.CyclicFormat, template ?? "参数 " + canonical, "format", "循环引用：" + string.Join(" → ", cycle)));
                }
            }
            path.RemoveAt(path.Count - 1);
            state[id] = 2;
        }
        foreach (var id in formulas.Keys.ToList())
            if (!state.ContainsKey(id)) Visit(id);
    }

    /// <summary>
    /// The table of correspondence of <c>VELEC_MIGRATE</c> (TZXDATA stage 9, <see cref="MigrationMap"/>): fields go to
    /// scalar parameters, lists to <c>Table</c> parameters and their columns; a rename goes to a parameter of the schema
    /// in one step.
    /// </summary>
    private void CheckMigration(ParameterSchema schema, List<SchemaIssue> issues)
    {
        var section = schema.Extra.FirstOrDefault(item => string.Equals(item.Key, MigrationMap.SectionName, StringComparison.OrdinalIgnoreCase));
        if (section.Value is null) return;
        const string name = "迁移";
        if (!(section.Value is JsonObject migration))
        {
            issues.Add(Error(SchemaIssueCode.InvalidFieldType, name, MigrationMap.SectionName, "应为 对象"));
            return;
        }
        SchemaParameter? Find(string id) => schema.FindParameter(id);
        foreach (var item in migration)
        {
            var field = MigrationMap.SectionName + "." + item.Key;
            if (string.Equals(item.Key, MigrationMap.FieldsName, StringComparison.OrdinalIgnoreCase))
                foreach (var entry in Map(item.Value, field, name, issues))
                {
                    var kind = Kind(Find(entry.Value));
                    if (Find(entry.Value) is null || ParameterSchema.ReservedIds.Contains(entry.Value, StringComparer.OrdinalIgnoreCase))
                        issues.Add(Error(SchemaIssueCode.UnknownReference, name, field + "." + entry.Key, "参数 \"" + entry.Value + "\" 未在架构中说明"));
                    else if (kind == ParameterKind.Table || kind == ParameterKind.CalculatedString || kind == ParameterKind.Repeat)
                        issues.Add(Error(SchemaIssueCode.InvalidValue, name, field + "." + entry.Key, "字段仅迁移到有值的参数，不迁移到 " + Find(entry.Value)!.Type));
                }
            else if (string.Equals(item.Key, MigrationMap.TablesName, StringComparison.OrdinalIgnoreCase))
            {
                if (!(item.Value is JsonObject tables)) { issues.Add(Error(SchemaIssueCode.InvalidFieldType, name, field, "应为 对象")); continue; }
                foreach (var table in tables)
                {
                    var path = field + "." + table.Key;
                    if (!(table.Value is JsonObject json)) { issues.Add(Error(SchemaIssueCode.InvalidFieldType, name, path, "应为 对象")); continue; }
                    var target = json.FirstOrDefault(member => string.Equals(member.Key, MigrationMap.TableName, StringComparison.OrdinalIgnoreCase)).Value;
                    if (!(target is JsonString id)) { issues.Add(Error(SchemaIssueCode.Required, name, path + "." + MigrationMap.TableName, "应为 id 参数 Table")); continue; }
                    var parameter = Find(id.Value);
                    if (parameter is null || Kind(parameter) != ParameterKind.Table)
                    {
                        issues.Add(Error(SchemaIssueCode.UnknownReference, name, path + "." + MigrationMap.TableName, "参数 Table \"" + id.Value + "\" 未在架构中说明"));
                        continue;
                    }
                    foreach (var member in json.Where(member => !string.Equals(member.Key, MigrationMap.TableName, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!string.Equals(member.Key, MigrationMap.ColumnsName, StringComparison.OrdinalIgnoreCase))
                        {
                            issues.Add(Warning(SchemaIssueCode.NotApplicable, name, path + "." + member.Key, "未知字段未使用"));
                            continue;
                        }
                        foreach (var column in Map(member.Value, path + "." + member.Key, name, issues))
                            if (parameter.Columns?.Any(c => ParameterSchema.SameId(c, column.Value)) != true)
                                issues.Add(Error(SchemaIssueCode.InvalidColumn, name, path + "." + member.Key + "." + column.Key,
                                    "\"" + column.Value + "\" 不是列 " + parameter.Id));
                    }
                }
            }
            else if (string.Equals(item.Key, MigrationMap.RenameName, StringComparison.OrdinalIgnoreCase))
            {
                var renames = Map(item.Value, field, name, issues).ToList();
                foreach (var entry in renames)
                {
                    var path = field + "." + entry.Key;
                    if (!IsValidId(entry.Key) || !IsValidId(entry.Value)) issues.Add(Error(SchemaIssueCode.InvalidId, name, path, "无效的 Id"));
                    else if (ParameterSchema.ReservedIds.Contains(entry.Key, StringComparer.OrdinalIgnoreCase) || ParameterSchema.ReservedIds.Contains(entry.Value, StringComparer.OrdinalIgnoreCase))
                        issues.Add(Error(SchemaIssueCode.ReservedId, name, path, "系统 Id 不可重命名"));
                    else if (Find(entry.Value) is null) issues.Add(Error(SchemaIssueCode.UnknownReference, name, path, "参数 \"" + entry.Value + "\" 未在架构中说明"));
                    else if (ParameterSchema.SameId(entry.Key, entry.Value)) issues.Add(Error(SchemaIssueCode.InvalidValue, name, path, "id 重命名为其自身"));
                    else if (renames.Any(other => ParameterSchema.SameId(other.Key, entry.Value)))
                        issues.Add(Error(SchemaIssueCode.InvalidValue, name, path, "重命名链：\"" + entry.Value + "\" 也将被重命名"));
                    else if (Find(entry.Key) != null)
                        issues.Add(Warning(SchemaIssueCode.InvalidValue, name, path, "参数 \"" + entry.Key + "\" 仍在架构中说明；其值将被重命名"));
                }
            }
            else issues.Add(Warning(SchemaIssueCode.NotApplicable, name, field, "未知字段未使用"));
        }
    }

    /// <summary>A JSON object of strings; other values are reported.</summary>
    private static IEnumerable<KeyValuePair<string, string>> Map(JsonValue value, string field, string name, List<SchemaIssue> issues)
    {
        if (!(value is JsonObject map))
        {
            issues.Add(Error(SchemaIssueCode.InvalidFieldType, name, field, "应为 对象"));
            yield break;
        }
        foreach (var entry in map)
        {
            if (entry.Value is JsonString text) yield return new KeyValuePair<string, string>(entry.Key, text.Value);
            else issues.Add(Error(SchemaIssueCode.InvalidFieldType, name, field + "." + entry.Key, "应为 行 与 id"));
        }
    }

    private ParameterKind? Kind(SchemaParameter? parameter) => types.Find(parameter?.Type)?.Kind;

    private static void NotApplicable(bool condition, string name, string field, string type, List<SchemaIssue> issues)
    {
        if (condition) issues.Add(Warning(SchemaIssueCode.NotApplicable, name, field, "字段仅适用于类型 " + type + " 且未使用"));
    }

    private static string Name(string kind, string? id, int index) =>
        kind + " " + (string.IsNullOrEmpty(id) ? "#" + (index + 1).ToString(CultureInfo.InvariantCulture) : id);

    private static SchemaIssue Error(SchemaIssueCode code, string name, string field, string message) => new SchemaIssue(code, name, field, message);
    private static SchemaIssue Warning(SchemaIssueCode code, string name, string field, string message) =>
        new SchemaIssue(code, name, field, message, SchemaIssueSeverity.Warning);
}
