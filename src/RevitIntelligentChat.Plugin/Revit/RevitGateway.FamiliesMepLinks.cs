using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        // ---- load_family / manage_family_types ----

        private RevitWritePlan PrepareLoadFamily(UIApplication app, JObject args)
        {
            RequireDoc(app);
            var path = RequiredStr(args, "path");
            if (!File.Exists(path))
                throw new ToolFailure("Family file not found: " + path);
            var overwriteParameterValues = Bool(args, "overwriteParameterValues", false);
            var lines = new List<string>
            {
                "Load family from file: " + path,
                "If a family with the same name is already loaded, Revit updates it; " + (overwriteParameterValues
                    ? "existing project type parameter values will be overwritten from the file (overwriteParameterValues=true)."
                    : "existing project type parameter values are kept (set overwriteParameterValues=true to overwrite them)."),
            };
            return Plan("Load family \"" + Path.GetFileName(path) + "\"", lines, new JObject
            {
                ["path"] = path,
                ["overwriteParameterValues"] = overwriteParameterValues,
            });
        }

        private sealed class PermissiveFamilyLoadOptions : IFamilyLoadOptions
        {
            private readonly bool _overwriteParameterValues;

            public PermissiveFamilyLoadOptions(bool overwriteParameterValues = false)
            {
                _overwriteParameterValues = overwriteParameterValues;
            }

            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = _overwriteParameterValues;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Project;
                overwriteParameterValues = _overwriteParameterValues;
                return true;
            }
        }

        private JObject ApplyLoadFamily(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var path = (string)payload["path"];
            var overwriteParameterValues = payload["overwriteParameterValues"] != null && (bool)payload["overwriteParameterValues"];
            Family family = null;
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: load family", () =>
            {
                // Permissive options avoid silent LoadFamily failure when a shared/nested family or shared parameter is found.
                doc.LoadFamily(path, new PermissiveFamilyLoadOptions(overwriteParameterValues), out family);
                return 0;
            }, out warnings);
            if (family == null)
            {
                var baseName = Path.GetFileNameWithoutExtension(path);
                family = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                    .FirstOrDefault(f => string.Equals(f.Name, baseName, StringComparison.OrdinalIgnoreCase));
            }
            if (family == null)
                throw new ToolFailure("Revit did not load the family from file " + path + " (the file may be corrupted or not a Revit family).");
            var types = new JArray();
            foreach (var id in family.GetFamilySymbolIds())
            {
                var symbol = doc.GetElement(id) as FamilySymbol;
                if (symbol != null)
                    types.Add(new JObject { ["id"] = IdValue(symbol.Id), ["name"] = symbol.Name ?? "" });
            }
            var result = new JObject
            {
                ["applied"] = true,
                ["familyId"] = IdValue(family.Id),
                ["familyName"] = family.Name ?? "",
                ["types"] = types,
            };
            AddWarnings(result, warnings);
            return result;
        }

        private static string TypeValuePreview(JObject values)
        {
            if (values == null || !values.Properties().Any()) return "";
            var parts = new List<string>();
            var props = values.Properties().ToList();
            foreach (var prop in props.Take(10))
            {
                var token = prop.Value;
                var text = token == null || token.Type == JTokenType.Null
                    ? "\"\""
                    : (token.Type == JTokenType.String ? "\"" + (string)token + "\"" : token.ToString(Newtonsoft.Json.Formatting.None));
                if (text.Length > 60) text = text.Substring(0, 57) + "?";
                parts.Add(prop.Name + " = " + text);
            }
            return string.Join(", ", parts) + (props.Count > parts.Count ? ", ? +" + (props.Count - parts.Count) + " more" : "");
        }

        private static void ValidateTypeParameterValues(Document doc, ElementType type, JObject values)
        {
            if (type == null || values == null) return;
            foreach (var prop in values.Properties())
            {
                var match = FindParameter(doc, type, prop.Name);
                if (match.Parameter == null)
                    throw new ToolFailure("Parameter \"" + prop.Name + "\" not found on type \"" + (type.Name ?? "") + "\"" + (string.IsNullOrWhiteSpace(match.Error) ? "." : ": " + match.Error));
                if (match.Parameter.IsReadOnly)
                    throw new ToolFailure("Parameter \"" + prop.Name + "\" on type \"" + (type.Name ?? "") + "\" is read-only.");
            }
        }

        private RevitWritePlan PrepareManageFamilyTypes(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var action = (RequiredStr(args, "action") ?? "").ToLowerInvariant();
            if (action != "duplicate" && action != "rename" && action != "update" && action != "delete")
                throw new ToolFailure("action must be duplicate, rename, update, or delete.");
            var typeId = OptLong(args, "typeId");
            if (!typeId.HasValue) throw new ToolFailure("Family type typeId is not specified.");
            var type = doc.GetElement(MakeId(typeId.Value)) as ElementType;
            if (type == null) throw new ToolFailure("Type with id " + typeId.Value + " not found.");
            var newName = Str(args, "newName");
            var valuesObj = args["values"] as JObject;
            var hasValues = valuesObj != null && valuesObj.Properties().Any();
            if (valuesObj != null && action == "delete")
                throw new ToolFailure("values cannot be used with action=delete.");
            if (action == "update" && !string.IsNullOrWhiteSpace(newName))
                throw new ToolFailure("newName is only valid for action=duplicate or action=rename; use action=rename to rename a type.");
            if (action == "delete" && !string.IsNullOrWhiteSpace(newName))
                throw new ToolFailure("newName is only valid for action=duplicate or action=rename.");
            var lines = new List<string>();
            if (action == "update")
            {
                if (!hasValues)
                    throw new ToolFailure("values object is required for action=update.");
                ValidateTypeParameterValues(doc, type, valuesObj);
                lines.Add("Set values on type \"" + (type.Name ?? "") + "\" (id " + typeId.Value + "): " + TypeValuePreview(valuesObj));
            }
            else if (action == "duplicate" || action == "rename")
            {
                if (string.IsNullOrWhiteSpace(newName)) throw new ToolFailure("newName is required for " + action + ".");
                if (action == "rename" && string.Equals(newName, type.Name, StringComparison.Ordinal))
                {
                    if (!hasValues)
                        return Plan("Rename type", new[] { "The name already matches." }, new JObject(), "The type name is already \"" + newName + "\".");
                    ValidateTypeParameterValues(doc, type, valuesObj);
                    lines.Add("Type \"" + (type.Name ?? "") + "\" (id " + typeId.Value + ") already has this name; set values: " + TypeValuePreview(valuesObj));
                }
                else
                {
                    if (hasValues) ValidateTypeParameterValues(doc, type, valuesObj);
                    lines.Add((action == "duplicate" ? "Duplicate type" : "Rename type") + " \"" + (type.Name ?? "") + "\" (id " + typeId.Value + ")" + (action == "duplicate" ? " to \"" + newName + "\"" : " ? \"" + newName + "\""));
                    if (hasValues) lines.Add("Set parameter values: " + TypeValuePreview(valuesObj));
                }
            }
            else
            {
                var count = 0;
                try
                {
                    count = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Count(fi => fi.GetTypeId() == type.Id);
                }
                catch (Exception ex)
                {
                    throw new ToolFailure("Could not check instances of type \"" + (type.Name ?? "") + "\": " + ex.Message);
                }
                if (count > 0)
                    throw new ToolFailure("Cannot delete type \"" + (type.Name ?? "") + "\": the model contains instances of it (" + count + "). Change their type or delete them first.");
                lines.Add("Delete type \"" + (type.Name ?? "") + "\" (id " + typeId.Value + ")");
            }
            var payload = new JObject
            {
                ["action"] = action,
                ["typeId"] = typeId.Value,
                ["newName"] = newName ?? "",
                ["strict"] = Bool(args, "strict", false),
            };
            if (hasValues) payload["values"] = valuesObj.DeepClone();
            return Plan(action == "duplicate" ? "Duplicate family type" : action == "rename" ? "Rename family type" : action == "update" ? "Update family type" : "Delete family type", lines, payload);
        }

        private JObject ApplyManageFamilyTypes(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var action = (string)payload["action"];
            var typeId = MakeId((long)payload["typeId"]);
            var newName = (string)payload["newName"];
            var values = payload["values"] as JObject;
            var hasValues = values != null && values.Properties().Any();
            var strict = payload["strict"] != null && (bool)payload["strict"];
            List<string> warnings;
            var result = new JObject { ["applied"] = true, ["action"] = action };
            InTransaction(doc, "RevitIntelligentChat: family types", () =>
            {
                var type = doc.GetElement(typeId) as ElementType;
                if (type == null) throw new ToolFailure("Type not found.");
                if (action == "duplicate")
                {
                    var newType = type.Duplicate(newName);
                    if (newType == null) throw new ToolFailure("Revit could not create a type named \"" + newName + "\" (the name may already be in use).");
                    type = newType;
                    result["typeId"] = IdValue(newType.Id);
                    result["name"] = newType.Name ?? "";
                }
                else if (action == "rename" || action == "update")
                {
                    if (action == "rename" && !string.Equals(type.Name, newName, StringComparison.Ordinal)) type.Name = newName;
                    result["typeId"] = IdValue(type.Id);
                    result["name"] = type.Name ?? "";
                }
                else if (action == "delete")
                {
                    doc.Delete(typeId);
                    result["deleted"] = true;
                    return 0;
                }
                else
                {
                    throw new ToolFailure("Unsupported action \"" + action + "\".");
                }
                if (hasValues)
                {
                    var problems = new JArray();
                    var applied = 0;
                    var requested = values.Properties().Count();
                    foreach (var prop in values.Properties())
                    {
                        var match = FindParameter(doc, type, prop.Name);
                        if (match.Parameter == null || match.Parameter.IsReadOnly)
                        {
                            problems.Add(new JObject { ["parameter"] = prop.Name, ["reason"] = "not applied: " + (match.Error ?? "parameter is read-only") });
                            continue;
                        }
                        string before, after, error;
                        if (!TrySetParameterValue(match.Parameter, prop.Value, false, out before, out after, out error))
                        {
                            problems.Add(new JObject { ["parameter"] = prop.Name, ["reason"] = "not applied: " + (error ?? "failed to write") });
                            continue;
                        }
                        applied++;
                    }
                    result["valuesApplied"] = applied;
                    if (problems.Count > 0)
                    {
                        var first = problems[0]["reason"] != null ? (string)problems[0]["reason"] : "failed";
                        if (strict)
                            throw new ToolFailure("Strict mode: " + (requested - applied) + " of " + requested + " type parameter value(s) were not applied (" + first + "); no changes were made.");
                        if (applied == 0)
                            throw new ToolFailure("No type parameter values were applied (" + first + "); no changes were made.");
                        result["problems"] = new JArray(problems.Take(50));
                    }
                }
                return 0;
            }, out warnings);
            AddWarnings(result, warnings);
            return result;
        }

        private RevitReadResult ListMepTypes(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var kind = (Str(args, "kind", "all") ?? "all").ToLowerInvariant();
            var filter = Str(args, "name");
            var groups = new Dictionary<string, Type>
            {
                ["duct"] = typeof(DuctType), ["pipe"] = typeof(PipeType),
                ["conduit"] = typeof(ConduitType), ["cabletray"] = typeof(CableTrayType),
                ["mechanicalsystem"] = typeof(MechanicalSystemType), ["pipingsystem"] = typeof(PipingSystemType),
            };
            if (kind != "all" && !groups.ContainsKey(kind)) throw new ToolFailure("Unknown MEP type group: " + kind);
            var rows = new List<object[]>();
            foreach (var group in groups.Where(g => kind == "all" || g.Key == kind))
            {
                foreach (var type in new FilteredElementCollector(doc).OfClass(group.Value).Cast<ElementType>())
                {
                    if (!string.IsNullOrWhiteSpace(filter) && (type.Name ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var mechanical = type as MechanicalSystemType;
                    var piping = type as PipingSystemType;
                    var classification = mechanical != null ? mechanical.SystemClassification.ToString() : piping != null ? piping.SystemClassification.ToString() : "";
                    var duct = type as DuctType;
                    rows.Add(new object[] { group.Key, IdValue(type.Id), type.FamilyName ?? "", type.Name ?? "", classification, duct != null ? duct.Shape.ToString() : "" });
                }
            }
            return RevitReadResult.FromTable(new RevitTable("MEP types", new[] { "kind", "typeId", "family", "name", "systemClassification", "shape" }, rows));
        }

        // ---- create_mep_runs ----

        private RevitWritePlan PrepareCreateMepRuns(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "runs").ToList();
            if (items.Count == 0) throw new ToolFailure("No runs specified.");
            var payloadItems = new JArray();
            var lines = new List<string>();
            foreach (var item in items)
            {
                var kind = RequiredStr(item, "kind").ToLowerInvariant();
                if (kind != "duct" && kind != "pipe" && kind != "flexpipe" && kind != "conduit" && kind != "cabletray")
                    throw new ToolFailure("kind must be duct, pipe, flexpipe, conduit, or cableTray.");
                if (item["start"] == null || item["end"] == null) throw new ToolFailure("Each run requires start and end (mm).");
                var start = ToXyz(item["start"]);
                var end = ToXyz(item["end"]);
                if (start.IsAlmostEqualTo(end)) throw new ToolFailure("The start and end of the run are the same.");
                var level = string.IsNullOrWhiteSpace(Str(item, "level")) ? DefaultLevel(doc) : ResolveLevel(doc, Str(item, "level"));
                var entry = new JObject
                {
                    ["kind"] = kind,
                    ["start"] = item["start"].DeepClone(),
                    ["end"] = item["end"].DeepClone(),
                    ["levelId"] = IdValue(level.Id),
                };
                ElementType type;
                if (kind == "duct")
                {
                    type = ResolveType(doc, item, typeof(DuctType), allowDefault: true, what: "duct type");
                    entry["typeId"] = IdValue(type.Id);
                    var systemType = (Str(item, "systemTypeId") != null || !string.IsNullOrWhiteSpace(Str(item, "systemTypeName")))
                        ? ResolveType(doc, item, typeof(MechanicalSystemType), allowDefault: true, typeNameField: "systemTypeName", typeIdField: "systemTypeId", what: "mechanical system type")
                        : new FilteredElementCollector(doc).OfClass(typeof(MechanicalSystemType)).Cast<ElementType>().FirstOrDefault();
                    if (systemType == null) throw new ToolFailure("The project has no mechanical system type.");
                    entry["systemTypeId"] = IdValue(systemType.Id);
                    if (OptNum(item, "width").HasValue) entry["width"] = OptNum(item, "width").Value;
                    if (OptNum(item, "height").HasValue) entry["height"] = OptNum(item, "height").Value;
                }
                else if (kind == "flexpipe")
                {
                    var flexTypes = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Plumbing.FlexPipeType)).Cast<Autodesk.Revit.DB.Plumbing.FlexPipeType>().ToList();
                    Autodesk.Revit.DB.Plumbing.FlexPipeType selected = null;
                    var requestedTypeId = OptLong(item, "typeId");
                    var requestedTypeName = (Str(item, "typeName") ?? "").Trim();
                    if (requestedTypeId.HasValue)
                    {
                        selected = doc.GetElement(MakeId(requestedTypeId.Value)) as Autodesk.Revit.DB.Plumbing.FlexPipeType;
                        if (selected == null) throw new ToolFailure("Element " + requestedTypeId.Value + " is not a FlexPipeType.");
                    }
                    else if (requestedTypeName.Length > 0)
                    {
                        selected = flexTypes.FirstOrDefault(t => string.Equals(t.Name ?? "", requestedTypeName, StringComparison.OrdinalIgnoreCase));
                        if (selected == null)
                        {
                            if (flexTypes.Count == 0) throw new ToolFailure("The project has no FlexPipeType to duplicate for \"" + requestedTypeName + "\".");
                            entry["createTypeName"] = requestedTypeName;
                        }
                    }
                    else
                    {
                        selected = flexTypes.FirstOrDefault();
                        if (selected == null) throw new ToolFailure("The project has no FlexPipeType.");
                    }
                    if (selected != null) entry["typeId"] = IdValue(selected.Id);
                    type = selected;
                    var systemType = (Str(item, "systemTypeId") != null || !string.IsNullOrWhiteSpace(Str(item, "systemTypeName")))
                        ? ResolveType(doc, item, typeof(PipingSystemType), allowDefault: true, typeNameField: "systemTypeName", typeIdField: "systemTypeId", what: "piping system type")
                        : new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<ElementType>().FirstOrDefault();
                    if (systemType == null) throw new ToolFailure("The project has no piping system type.");
                    entry["systemTypeId"] = IdValue(systemType.Id);
                    var points = item["points"] as JArray;
                    if (points != null && points.Count >= 2) entry["points"] = points.DeepClone();
                    else entry["points"] = new JArray(item["start"].DeepClone(), item["end"].DeepClone());
                    if (OptNum(item, "diameter").HasValue) entry["diameter"] = OptNum(item, "diameter").Value;
                }
                else if (kind == "pipe")
                {
                    type = ResolveType(doc, item, typeof(PipeType), allowDefault: true, what: "pipe type");
                    entry["typeId"] = IdValue(type.Id);
                    var systemType = (Str(item, "systemTypeId") != null || !string.IsNullOrWhiteSpace(Str(item, "systemTypeName")))
                        ? ResolveType(doc, item, typeof(PipingSystemType), allowDefault: true, typeNameField: "systemTypeName", typeIdField: "systemTypeId", what: "piping system type")
                        : new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<ElementType>().FirstOrDefault();
                    if (systemType == null) throw new ToolFailure("The project has no piping system type.");
                    entry["systemTypeId"] = IdValue(systemType.Id);
                    if (OptNum(item, "diameter").HasValue) entry["diameter"] = OptNum(item, "diameter").Value;
                }
                else if (kind == "conduit")
                {
                    type = ResolveType(doc, item, typeof(ConduitType), allowDefault: true, what: "conduit type");
                    entry["typeId"] = IdValue(type.Id);
                    if (OptNum(item, "diameter").HasValue) entry["diameter"] = OptNum(item, "diameter").Value;
                }
                else
                {
                    type = ResolveType(doc, item, typeof(CableTrayType), allowDefault: true, what: "cable tray type");
                    entry["typeId"] = IdValue(type.Id);
                    if (OptNum(item, "width").HasValue) entry["width"] = OptNum(item, "width").Value;
                    if (OptNum(item, "height").HasValue) entry["height"] = OptNum(item, "height").Value;
                }
                payloadItems.Add(entry);
                var shownType = type != null ? (type.Name ?? "") : ((string)entry["createTypeName"] ?? "");
                lines.Add(kind + ": " + shownType + " on level " + level.Name + ", " + PointJson(start).ToString(Newtonsoft.Json.Formatting.None) + " -> " + PointJson(end).ToString(Newtonsoft.Json.Formatting.None) + " mm");
            }
            return Plan("Create MEP runs: " + payloadItems.Count, lines.Take(20), new JObject { ["runs"] = payloadItems });
        }

        private JObject ApplyCreateMepRuns(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var items = (payload["runs"] as JArray) ?? new JArray();
            var created = new JArray();
            var problems = new JArray();
            var createdTypeIds = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: create MEP runs", () =>
            {
                foreach (JObject item in items)
                {
                    try
                    {
                        var kind = (string)item["kind"];
                        var start = ToXyz(item["start"]);
                        var end = ToXyz(item["end"]);
                        var levelId = MakeId((long)item["levelId"]);
                        ElementId typeId = item["typeId"] != null ? MakeId((long)item["typeId"]) : ElementId.InvalidElementId;
                        Element element;
                        if (kind == "duct")
                            element = Duct.Create(doc, MakeId((long)item["systemTypeId"]), typeId, levelId, start, end);
                        else if (kind == "flexpipe")
                        {
                            if (item["createTypeName"] != null && typeId == ElementId.InvalidElementId)
                            {
                                var createName = (string)item["createTypeName"];
                                if (!createdTypeIds.TryGetValue(createName, out typeId))
                                {
                                    var existingType = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Plumbing.FlexPipeType)).Cast<Autodesk.Revit.DB.Plumbing.FlexPipeType>()
                                        .FirstOrDefault(t => string.Equals(t.Name ?? "", createName, StringComparison.OrdinalIgnoreCase));
                                    if (existingType != null)
                                    {
                                        typeId = existingType.Id;
                                    }
                                    else
                                    {
                                        var baseType = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Plumbing.FlexPipeType)).Cast<Autodesk.Revit.DB.Plumbing.FlexPipeType>().FirstOrDefault();
                                        if (baseType == null) throw new ToolFailure("No FlexPipeType exists in the document to duplicate.");
                                        var dup = baseType.Duplicate(createName) as Autodesk.Revit.DB.Plumbing.FlexPipeType;
                                        if (dup == null) throw new ToolFailure("Revit did not create FlexPipeType \"" + createName + "\".");
                                        typeId = dup.Id;
                                    }
                                    createdTypeIds[createName] = typeId;
                                }
                            }
                            if (typeId == ElementId.InvalidElementId) throw new ToolFailure("Flex pipe type is not specified.");
                            var pts = new List<XYZ>();
                            foreach (var token in (JArray)item["points"]) pts.Add(ToXyz(token));
                            element = Autodesk.Revit.DB.Plumbing.FlexPipe.Create(doc, MakeId((long)item["systemTypeId"]), typeId, levelId, pts);
                        }
                        else if (kind == "pipe")
                            element = Pipe.Create(doc, MakeId((long)item["systemTypeId"]), typeId, levelId, start, end);
                        else if (kind == "conduit")
                            element = Conduit.Create(doc, typeId, start, end, levelId);
                        else
                            element = CableTray.Create(doc, typeId, start, end, levelId);
                        if (element == null)
                        {
                            problems.Add(new JObject { ["kind"] = kind, ["reason"] = "Revit did not create the run" });
                            continue;
                        }
                        if (item["diameter"] != null)
                        {
                            var bip = (kind == "pipe" || kind == "flexpipe") ? BuiltInParameter.RBS_PIPE_DIAMETER_PARAM : BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM;
                            var p = element.get_Parameter(bip);
                            if (p != null && !p.IsReadOnly)
                                p.Set(FromMm((double)item["diameter"]));
                            else
                                problems.Add(new JObject { ["elementId"] = IdValue(element.Id), ["reason"] = "could not set diameter: parameter is unavailable" });
                        }
                        if (item["width"] != null || item["height"] != null)
                        {
                            if (item["width"] != null)
                            {
                                var bip = kind == "duct" ? BuiltInParameter.RBS_CURVE_WIDTH_PARAM : BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM;
                                var p = element.get_Parameter(bip);
                                if (p != null && !p.IsReadOnly) p.Set(FromMm((double)item["width"]));
                            }
                            if (item["height"] != null)
                            {
                                var bip = kind == "duct" ? BuiltInParameter.RBS_CURVE_HEIGHT_PARAM : BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM;
                                var p = element.get_Parameter(bip);
                                if (p != null && !p.IsReadOnly) p.Set(FromMm((double)item["height"]));
                            }
                        }
                        created.Add(new JObject { ["id"] = IdValue(element.Id), ["kind"] = kind });
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["kind"] = item["kind"], ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // ---- connect_mep_elements ----

        private static List<Connector> ConnectorsOf(Element element)
        {
            var list = new List<Connector>();
            var manager = ConnectorManagerOf(element);
            if (manager == null)
                return list;
            try
            {
                foreach (Connector connector in manager.Connectors)
                    list.Add(connector);
            }
            catch (Exception)
            {
            }
            return list;
        }

        private static Connector FindConnector(Element element, int? id)
        {
            var connectors = ConnectorsOf(element);
            if (id.HasValue)
                return connectors.FirstOrDefault(c => c.Id == id.Value);
            return connectors.FirstOrDefault();
        }

        private RevitWritePlan PrepareConnectMepElements(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "connections").ToList();
            if (items.Count == 0) throw new ToolFailure("No connections specified.");
            var payloadItems = new JArray();
            var lines = new List<string>();
            foreach (var item in items)
            {
                var ids = new List<long>();
                foreach (var key in new[] { "elementId", "otherElementId", "thirdElementId", "fourthElementId" })
                {
                    var id = OptLong(item, key);
                    if (id.HasValue) ids.Add(id.Value);
                }
                if (ids.Count < 2) throw new ToolFailure("A connection must include elementId and otherElementId.");
                if (ids.Count > 4) throw new ToolFailure("A connection supports at most four MEP elements.");
                var elements = ids.Select(id => GetElement(doc, id)).ToList();
                var connectorLists = elements.Select(ConnectorsOf).ToList();
                for (var i = 0; i < elements.Count; i++)
                {
                    if (connectorLists[i].Count == 0) throw new ToolFailure("Element " + ids[i] + " has no MEP connectors.");
                }
                var explicitIds = new List<int?>();
                foreach (var key in new[] { "connectorId", "otherConnectorId", "thirdConnectorId", "fourthConnectorId" })
                    explicitIds.Add(OptInt(item, key));
                while (explicitIds.Count < elements.Count) explicitIds.Add(null);

                var chosen = new Connector[elements.Count];
                var allExplicit = true;
                for (var i = 0; i < elements.Count; i++)
                {
                    if (explicitIds[i].HasValue)
                    {
                        chosen[i] = connectorLists[i].FirstOrDefault(c => c.Id == explicitIds[i].Value);
                        if (chosen[i] == null) throw new ToolFailure("Connector " + explicitIds[i].Value + " was not found on element " + ids[i] + ".");
                    }
                    else
                    {
                        allExplicit = false;
                    }
                }
                if (!allExplicit)
                {
                    var candidates = connectorLists.Select(list =>
                    {
                        var free = list.Where(c => !c.IsConnected).ToList();
                        return free.Count > 0 ? free : list;
                    }).ToList();
                    var explicitDomain = chosen.FirstOrDefault(c => c != null)?.Domain;
                    if (explicitDomain.HasValue)
                    {
                        for (var i = 0; i < candidates.Count; i++)
                            candidates[i] = candidates[i].Where(c => c.Domain == explicitDomain.Value).ToList();
                    }
                    Connector[] best = null;
                    var bestSpan = double.MaxValue;
                    void Search(int index, List<Connector> current)
                    {
                        if (index == elements.Count)
                        {
                            var span = 0.0;
                            for (var i = 0; i < current.Count; i++)
                                for (var j = i + 1; j < current.Count; j++)
                                {
                                    if (current[i].Domain != current[j].Domain) return;
                                    span = Math.Max(span, current[i].Origin.DistanceTo(current[j].Origin));
                                }
                            if (span < bestSpan)
                            {
                                bestSpan = span;
                                best = current.ToArray();
                            }
                            return;
                        }
                        if (chosen[index] != null)
                        {
                            current.Add(chosen[index]);
                            Search(index + 1, current);
                            current.RemoveAt(current.Count - 1);
                            return;
                        }
                        foreach (var c in candidates[index])
                        {
                            current.Add(c);
                            Search(index + 1, current);
                            current.RemoveAt(current.Count - 1);
                        }
                    }
                    Search(0, new List<Connector>());
                    if (best == null)
                        throw new ToolFailure("No matching connector combination found for elements " + string.Join(", ", ids) + ".");
                    if (bestSpan > FromMm(25))
                        throw new ToolFailure("Connectors of elements " + string.Join(", ", ids) + " are " + Math.Round(ToMm(bestSpan), 1) + " mm apart; move the pipe/duct ends to a common point before connecting.");
                    for (var i = 0; i < elements.Count; i++) chosen[i] = best[i];
                }
                var fitting = (Str(item, "fitting", "auto") ?? "auto").Trim().ToLowerInvariant();
                if (fitting != "auto" && fitting != "elbow" && fitting != "union" && fitting != "transition" && fitting != "tee" && fitting != "cross" && fitting != "connect")
                    throw new ToolFailure("fitting must be auto, elbow, union, transition, tee, cross, or connect.");
                var payloadItem = new JObject
                {
                    ["elementIds"] = ToJArray(ids),
                    ["connectorIds"] = new JArray(chosen.Select(c => c.Id)),
                    ["fitting"] = fitting,
                };
                payloadItems.Add(payloadItem);
                lines.Add(string.Join(" + ", elements.Select((e, i) => DescribeElement(doc, e) + " (connector " + chosen[i].Id + ")")).Replace("|", "/") + ", fitting: " + fitting);
            }
            return Plan("Connect MEP elements: " + payloadItems.Count, lines.Take(20), new JObject { ["connections"] = payloadItems });
        }

        private static bool SameConnectorSize(Connector a, Connector b)
        {
            try
            {
                if (a.Radius > 0 && b.Radius > 0)
                    return Math.Abs(a.Radius - b.Radius) < 1e-4;
                if (a.Width > 0 && b.Width > 0)
                    return Math.Abs(a.Width - b.Width) < 1e-4 && Math.Abs(a.Height - b.Height) < 1e-4;
            }
            catch (Exception)
            {
            }
            return true;
        }

        private JObject ApplyConnectMepElements(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var items = (payload["connections"] as JArray) ?? new JArray();
            var applied = 0;
            var problems = new JArray();
            var fittings = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: connect MEP elements", () =>
            {
                foreach (JObject item in items)
                {
                    try
                    {
                        var ids = Ids(item, "elementIds");
                        var connectorIds = (item["connectorIds"] as JArray)?.Select(t => (int)t).ToList() ?? new List<int>();
                        if (ids.Count < 2 || ids.Count != connectorIds.Count) { problems.Add(new JObject { ["reason"] = "invalid connection payload" }); continue; }
                        var elements = ids.Select(id => doc.GetElement(MakeId(id))).ToList();
                        var connectors = new List<Connector>();
                        var connectorsValid = true;
                        for (var i = 0; i < elements.Count; i++)
                        {
                            var c = FindConnector(elements[i], connectorIds[i]);
                            if (c == null) { connectorsValid = false; break; }
                            connectors.Add(c);
                        }
                        if (!connectorsValid) { problems.Add(new JObject { ["reason"] = "connector not found" }); continue; }
                        var fitting = item["fitting"] != null ? (string)item["fitting"] : "auto";
                        var allCurves = elements.All(e => e is MEPCurve);
                        if (!allCurves && connectors.Count > 2)
                            throw new ToolFailure("Tee/cross fittings require all connected elements to be MEP pipes/ducts.");
                        Element fittingElement = null;
                        var autoRequested = fitting == "auto";
                        if (connectors.Count == 2)
                        {
                            Connector ca = connectors[0], cb = connectors[1];
                            if (fitting == "connect" || !allCurves)
                            {
                                if (!ca.IsConnectedTo(cb)) ca.ConnectTo(cb);
                            }
                            else
                            {
                                if (autoRequested)
                                {
                                    var dot = Math.Max(-1.0, Math.Min(1.0, ca.CoordinateSystem.BasisZ.DotProduct(cb.CoordinateSystem.BasisZ)));
                                    if (dot < -0.92)
                                        fitting = SameConnectorSize(ca, cb) ? "union" : "transition";
                                    else if (dot > 0.92)
                                        fitting = "connect";
                                    else
                                        fitting = "elbow";
                                }
                                if (fitting == "connect")
                                {
                                    if (!ca.IsConnectedTo(cb)) ca.ConnectTo(cb);
                                }
                                else
                                {
                                    try
                                    {
                                        if (fitting == "elbow") fittingElement = doc.Create.NewElbowFitting(ca, cb);
                                        else if (fitting == "union") fittingElement = doc.Create.NewUnionFitting(ca, cb);
                                        else if (fitting == "transition") fittingElement = doc.Create.NewTransitionFitting(ca, cb);
                                        else throw new ToolFailure("A two-element connection supports elbow, union, transition, or connect.");
                                    }
                                    catch (Exception) when (autoRequested)
                                    {
                                        fittingElement = null;
                                    }
                                    if (fittingElement == null)
                                    {
                                        if (!autoRequested) throw new ToolFailure("Revit did not create the " + fitting + " fitting (check loaded pipe fitting families and routing preferences).");
                                        if (!ca.IsConnectedTo(cb)) ca.ConnectTo(cb);
                                        fitting = "connect";
                                    }
                                }
                            }
                        }
                        else if (connectors.Count == 3)
                        {
                            if (fitting == "connect")
                            {
                                if (!connectors[0].IsConnectedTo(connectors[1])) connectors[0].ConnectTo(connectors[1]);
                                if (!connectors[0].IsConnectedTo(connectors[2])) connectors[0].ConnectTo(connectors[2]);
                            }
                            else
                            {
                                try
                                {
                                    var dot01 = connectors[0].CoordinateSystem.BasisZ.DotProduct(connectors[1].CoordinateSystem.BasisZ);
                                    var dot02 = connectors[0].CoordinateSystem.BasisZ.DotProduct(connectors[2].CoordinateSystem.BasisZ);
                                    var dot12 = connectors[1].CoordinateSystem.BasisZ.DotProduct(connectors[2].CoordinateSystem.BasisZ);
                                    int m1 = 0, m2 = 1, branch = 2;
                                    var minDot = dot01;
                                    if (dot02 < minDot) { minDot = dot02; m1 = 0; m2 = 2; branch = 1; }
                                    if (dot12 < minDot) { minDot = dot12; m1 = 1; m2 = 2; branch = 0; }
                                    fittingElement = doc.Create.NewTeeFitting(connectors[m1], connectors[m2], connectors[branch]);
                                }
                                catch (Exception) when (autoRequested) { fittingElement = null; }
                                if (fittingElement == null)
                                {
                                    if (!autoRequested) throw new ToolFailure("Revit did not create the tee fitting (check loaded pipe fitting families and routing preferences).");
                                    for (var i = 1; i < connectors.Count; i++)
                                    {
                                        try { if (!connectors[0].IsConnectedTo(connectors[i])) connectors[0].ConnectTo(connectors[i]); } catch (Exception) { }
                                    }
                                    fitting = "connect";
                                }
                            }
                        }
                        else if (connectors.Count == 4)
                        {
                            try { fittingElement = doc.Create.NewCrossFitting(connectors[0], connectors[1], connectors[2], connectors[3]); }
                            catch (Exception) when (autoRequested) { fittingElement = null; }
                            if (fittingElement == null)
                            {
                                if (!autoRequested) throw new ToolFailure("Revit did not create the cross fitting (check loaded pipe fitting families and routing preferences).");
                                for (var i = 1; i < connectors.Count; i++)
                                {
                                    try { if (!connectors[0].IsConnectedTo(connectors[i])) connectors[0].ConnectTo(connectors[i]); } catch (Exception) { }
                                }
                                fitting = "connect";
                            }
                        }
                        applied++;
                        var entry = new JObject { ["elementIds"] = ToJArray(ids), ["fitting"] = fitting };
                        if (fittingElement != null) entry["fittingId"] = IdValue(fittingElement.Id);
                        fittings.Add(entry);
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = applied > 0, ["connected"] = applied, ["fittings"] = fittings };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // set_mep_routing is implemented in RevitGateway.MepRouting.cs

        // ---- manage_links / delete_cad_imports ----

        private RevitWritePlan PrepareManageLinks(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var action = RequiredStr(args, "action");
            var lines = new List<string>();
            var payload = new JObject { ["action"] = action };
            if (action == "linkRevit" || action == "linkCad" || action == "importCad")
            {
                var path = RequiredStr(args, "path");
                if (!File.Exists(path)) throw new ToolFailure("Link file not found: " + path);
                payload["path"] = path;
                if (action != "linkRevit")
                {
                    var view = ResolveView(doc, args);
                    if (view == null) throw new ToolFailure("No view available to place the CAD file.");
                    payload["viewId"] = IdValue(view.Id);
                    lines.Add("Placement view: \"" + view.Name + "\"");
                }
                lines.Insert(0, (action == "linkRevit" ? "Link Revit model: " : action == "linkCad" ? "Link CAD: " : "Import CAD: ") + path);
                if (action == "linkRevit")
                {
                    XYZ origin = null;
                    if (args["origin"] != null && args["origin"].Type != JTokenType.Null)
                        origin = ToXyz(args["origin"]);
                    var rotation = OptNum(args, "rotationDeg");
                    if (rotation.HasValue && (double.IsNaN(rotation.Value) || double.IsInfinity(rotation.Value)))
                        throw new ToolFailure("rotationDeg must be a finite number.");
                    if (origin != null || rotation.HasValue)
                    {
                        var o = origin ?? XYZ.Zero;
                        payload["origin"] = new JArray(ToMm(o.X), ToMm(o.Y), ToMm(o.Z));
                        payload["rotationDeg"] = rotation ?? 0.0;
                        lines.Add("Placement: origin " + Round(ToMm(o.X), 3) + "; " + Round(ToMm(o.Y), 3) + "; " + Round(ToMm(o.Z), 3) + " mm; rotation " + Round(rotation ?? 0.0, 4) + "°");
                    }
                }
            }
            else if (action == "unload" || action == "reload" || action == "pin" || action == "unpin" || action == "remove")
            {
                var ids = RequiredIds(args);
                var elements = ResolveElements(doc, ids, false);
                if (elements.Count == 0) throw new ToolFailure("The specified link elements were not found.");
                payload["elementIds"] = ToJArray(elements.Select(e => IdValue(e.Id)));
                lines.Add("Links: " + string.Join(", ", elements.Take(8).Select(e => "#" + IdValue(e.Id) + " " + (e.Name ?? ""))) + (elements.Count > 8 ? " …" : ""));
                var verb = action == "unload" ? "Unload" : action == "reload" ? "Reload" : action == "pin" ? "Pin" : action == "unpin" ? "Unpin" : "Delete";
                lines.Insert(0, verb + " links: " + elements.Count);
            }
            else
                throw new ToolFailure("action must be linkRevit, linkCad, importCad, unload, reload, pin, unpin, or remove.");
            return Plan("Links: " + action, lines, payload);
        }

        private JObject ApplyManageLinks(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var action = (string)payload["action"];
            var result = new JObject { ["applied"] = true, ["action"] = action };
            List<string> warnings;
            if (action == "linkRevit" || action == "linkCad" || action == "importCad")
            {
                InTransaction(doc, "RevitIntelligentChat: add link", () =>
                {
                    var path = (string)payload["path"];
                    if (action == "linkRevit")
                    {
                        var modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(path);
                        var linkOptions = new RevitLinkOptions(false);
                        var loadResult = RevitLinkType.Create(doc, modelPath, linkOptions);
                        if (loadResult == null || loadResult.ElementId == null || loadResult.ElementId == ElementId.InvalidElementId)
                            throw new ToolFailure("Revit did not create a Revit link from file " + path + "." + (loadResult != null ? " Load result: " + loadResult.LoadResult + "." : ""));
                        var instance = RevitLinkInstance.Create(doc, loadResult.ElementId);
                        result["linkTypeId"] = IdValue(loadResult.ElementId);
                        if (instance != null)
                        {
                            result["instanceId"] = IdValue(instance.Id);
                            var origin = payload["origin"] != null ? ToXyz(payload["origin"]) : XYZ.Zero;
                            var rotation = payload["rotationDeg"] != null ? (double)payload["rotationDeg"] : 0.0;
                            if (origin.GetLength() * 304.8 > 1e-6)
                                ElementTransformUtils.MoveElement(doc, instance.Id, origin);
                            if (Math.Abs(rotation) > 1e-9)
                                ElementTransformUtils.RotateElement(doc, instance.Id, Line.CreateUnbound(origin, XYZ.BasisZ), rotation * Math.PI / 180.0);
                            if (origin.GetLength() * 304.8 > 1e-6 || Math.Abs(rotation) > 1e-9)
                            {
                                doc.Regenerate();
                                var placed = doc.GetElement(instance.Id) as RevitLinkInstance;
                                if (placed != null)
                                {
                                    var tr = placed.GetTransform();
                                    result["originMm"] = new JArray(ToMm(tr.Origin.X), ToMm(tr.Origin.Y), ToMm(tr.Origin.Z));
                                    result["rotationDeg"] = rotation;
                                }
                            }
                        }
                    }
                    else
                    {
                        var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
                        if (view == null) throw new ToolFailure("Placement view for CAD not found.");
                        var options = new DWGImportOptions { Placement = ImportPlacement.Origin };
                        ElementId createdId;
                        bool ok = action == "linkCad" ? doc.Link(path, options, view, out createdId) : doc.Import(path, options, view, out createdId);
                        if (!ok || createdId == null || createdId == ElementId.InvalidElementId)
                            throw new ToolFailure("Revit did not " + (action == "linkCad" ? "link" : "import") + " CAD from file " + path + ".");
                        result["elementId"] = IdValue(createdId);
                    }
                    return 0;
                }, out warnings);
            }
            else
            {
                // RevitLinkType.Reload starts its own operation and is rejected inside a transaction.
                if (action == "reload")
                {
                    foreach (var id in Ids(payload, "elementIds"))
                    {
                        var element = doc.GetElement(MakeId(id));
                        if (element == null) continue;
                        var type = element as RevitLinkType ?? doc.GetElement(element.GetTypeId()) as RevitLinkType;
                        if (type == null) continue;
                        try
                        {
                            type.Reload();
                        }
                        catch (Exception ex)
                        {
                            throw new ToolFailure("Revit could not reload the link: " + ex.Message);
                        }
                    }
                    return result;
                }
                InTransaction(doc, "RevitIntelligentChat: manage links", () =>
                {
                    foreach (var id in Ids(payload, "elementIds"))
                    {
                        var element = doc.GetElement(MakeId(id));
                        if (element == null) continue;
                        if (action == "unload")
                        {
                            var type = element as RevitLinkType ?? doc.GetElement(element.GetTypeId()) as RevitLinkType;
                            if (type == null) continue;
                            type.Unload(null);
                        }
                        else if (action == "pin" || action == "unpin")
                            element.Pinned = action == "pin";
                        else if (action == "remove")
                        {
                            var deleted = doc.Delete(element.Id);
                            if (deleted != null) result["deletedCount"] = (int?)result["deletedCount"] + deleted.Count;
                        }
                    }
                    return 0;
                }, out warnings);
            }
            AddWarnings(result, warnings);
            return result;
        }

        private RevitWritePlan PrepareDeleteCadImports(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var includeLinks = Bool(args, "includeLinks", false);
            var ids = new List<long>();
            foreach (ImportInstance import in new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>())
            {
                if (!includeLinks && import.IsLinked)
                    continue;
                ids.Add(IdValue(import.Id));
            }
            if (ids.Count == 0)
                return Plan("Delete imported CAD", new[] { "No imported CAD elements found." }, new JObject(), "The model has no imported CAD elements" + (includeLinks ? "." : " (CAD links were not included: includeLinks=false)."));
            var lines = new List<string>
            {
                "CAD elements to be deleted: " + ids.Count + (includeLinks ? " (including CAD links)" : " (imports only, excluding CAD links)"),
            };
            if (ids.Count > 0) lines.Add("First ids: " + string.Join(", ", ids.Take(10)));
            return Plan("Delete imported CAD: " + ids.Count, lines, new JObject { ["elementIds"] = ToJArray(ids) });
        }

        private JObject ApplyDeleteCadImports(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var ids = Ids(payload, "elementIds").Select(MakeId).ToList();
            List<string> warnings;
            ICollection<ElementId> deleted = null;
            InTransaction(doc, "RevitIntelligentChat: delete imported CAD", () =>
            {
                deleted = doc.Delete(ids);
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["deletedCount"] = deleted != null ? deleted.Count : ids.Count };
            AddWarnings(result, warnings);
            return result;
        }
    }
}
