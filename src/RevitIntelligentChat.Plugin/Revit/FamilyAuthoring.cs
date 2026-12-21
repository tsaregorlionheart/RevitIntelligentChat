using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal static class FamilyAuthoring
    {
        internal static JArray ValidateOperations(Document doc, JObject args)
        {
            var rows = RevitIntelligentChat.Core.Revit.FamilyOperationBatch.Validate(args);
            var manager = doc.FamilyManager;
            var parameters = manager.Parameters.Cast<FamilyParameter>()
                .ToLookup(p => p.Definition.Name, StringComparer.Ordinal);
            var added = new Dictionary<string, string>(StringComparer.Ordinal);
            var types = manager.Types.Cast<FamilyType>().Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var aliases = new HashSet<string>(StringComparer.Ordinal);
            var removed = new HashSet<long>();

            void RequireParameter(string name)
            {
                if (parameters[name].Count() > 1)
                    throw new ToolFailure("Ambiguous family parameter: " + name);
                if (!parameters.Contains(name) && !added.ContainsKey(name))
                    throw new ToolFailure("No family parameter named " + name + ".");
            }

            foreach (JObject row in rows)
            {
                var operation = RequiredStr(row, "op");
                switch (operation)
                {
                    case "parameter":
                        var name = RequiredStr(row, "name");
                        var kind = RequiredStr(row, "kind");
                        if (!new[] { "length", "yesNo", "integer", "number", "text", "material", "airFlow", "pressure" }.Contains(kind))
                            throw new ToolFailure("Unsupported family parameter kind: " + kind);
                        if (parameters.Contains(name) || added.ContainsKey(name))
                            throw new ToolFailure("Family parameter already exists: " + name);
                        added.Add(name, kind);
                        break;
                    case "formula":
                        RequireParameter(RequiredStr(row, "name"));
                        RequiredStr(row, "value");
                        break;
                    case "type":
                        types.Add(RequiredStr(row, "name"));
                        if (row["values"] is JObject values)
                            foreach (var value in values.Properties())
                            {
                                RequireParameter(value.Name);
                                var parameter = parameters[value.Name].FirstOrDefault();
                                var storage = parameter != null ? parameter.StorageType : added[value.Name] switch
                                {
                                    "text" => StorageType.String,
                                    "yesNo" or "integer" => StorageType.Integer,
                                    "material" => StorageType.ElementId,
                                    _ => StorageType.Double,
                                };
                                var matches = storage switch
                                {
                                    StorageType.String or StorageType.ElementId => value.Value.Type == JTokenType.String,
                                    StorageType.Integer => value.Value.Type == JTokenType.Integer || value.Value.Type == JTokenType.Boolean,
                                    StorageType.Double => value.Value.Type == JTokenType.Float || value.Value.Type == JTokenType.Integer,
                                    _ => false,
                                };
                                if (!matches)
                                    throw new ToolFailure("Value does not match the storage type of " + value.Name + ".");
                                if (storage == StorageType.Double)
                                {
                                    var numeric = (double)value.Value;
                                    if (double.IsInfinity(numeric) || double.IsNaN(numeric))
                                        throw new ToolFailure("A finite value is required for " + value.Name + ".");
                                    if (parameter != null) ToInternal(parameter, numeric);
                                }
                            }
                        break;
                    case "remove_types":
                        if (!(row["names"] is JArray names) || names.Count == 0)
                            throw new ToolFailure("Pass type names to remove.");
                        foreach (var typeName in names.Values<string>().Distinct(StringComparer.Ordinal))
                            if (!types.Remove(typeName)) throw new ToolFailure("Unknown family type: " + typeName);
                        if (types.Count == 0) throw new ToolFailure("Keep at least one family type.");
                        break;
                    case "remove_elements":
                        if (!(row["ids"] is JArray ids) || ids.Count == 0)
                            throw new ToolFailure("Pass element IDs to remove.");
                        foreach (var id in ids.Select(value => (long)value).Distinct())
                        {
                            var element = doc.GetElement(MakeId(id));
                            if (!(element is GenericForm || element is FamilyInstance || element is ConnectorElement) || !removed.Add(id))
                                throw new ToolFailure("ID " + id + " is unavailable or not a removable family element.");
                        }
                        break;
                    case "extrusion":
                        var alias = Str(row, "alias");
                        if (alias != null && !aliases.Add(alias))
                            throw new ToolFailure("Extrusion alias is already in use: " + alias);
                        var start = OptNum(row, "startMm");
                        var end = OptNum(row, "endMm");
                        if (!start.HasValue || !end.HasValue || double.IsInfinity(start.Value) || double.IsInfinity(end.Value)
                            || !(end.Value > start.Value) || !(row["loops"] is JArray loops) || loops.Count == 0)
                            throw new ToolFailure("Pass finite extrusion offsets and at least one loop; endMm must be above startMm.");
                        foreach (var loop in loops.Cast<JObject>()) ProfileLoop(loop);
                        break;
                    case "duct_connector":
                        var host = row["host"];
                        if (host?.Type == JTokenType.Integer
                            ? removed.Contains((long)host) || !(doc.GetElement(MakeId((long)host)) is Extrusion)
                            : host?.Type != JTokenType.String || !aliases.Contains((string)host))
                            throw new ToolFailure("Pass an existing extrusion ID or an earlier extrusion alias.");
                        if (OptNum(row, "radiusMm") is double radius && (!(radius > 0) || double.IsInfinity(radius)))
                            throw new ToolFailure("Connector radius must be positive and finite.");
                        break;
                    default:
                        RequiredStr(row, "name");
                        break;
                }
                if (row["bindings"] is JObject bindings)
                    foreach (var binding in bindings.Properties())
                        RequireParameter((string)binding.Value);
            }
            return rows;
        }

        // The gateway owns the transaction around the entire batch.
        internal static JObject Apply(Document doc, JObject args)
        {
            var manager = doc.FamilyManager;
            var results = new JArray();
            var aliases = new Dictionary<string, ElementId>(StringComparer.Ordinal);
            var rows = ValidateOperations(doc, args);
            for (var index = 0; index < rows.Count; index++)
            {
                var row = (JObject)rows[index];
                var action = RequiredStr(row, "op");
                var result = new JObject { ["op"] = action };
                try
                {
                    switch (action)
                    {
                        case "category": SetCategory(doc, RequiredStr(row, "name")); break;
                        case "remove_elements": RemoveElements(doc, row); break;
                        case "remove_types": RemoveTypes(manager, row); break;
                        case "parameter": AddParameter(manager, row); break;
                        case "formula": manager.SetFormula(Parameter(manager, RequiredStr(row, "name")), RequiredStr(row, "value")); break;
                        case "type": SetType(doc, manager, row); break;
                        case "material": result["elementId"] = IdValue(CreateMaterial(doc, row)); break;
                        case "extrusion":
                            var extrusion = CreateExtrusion(doc, manager, row);
                            var alias = Str(row, "alias");
                            if (alias != null)
                            {
                                if (aliases.ContainsKey(alias))
                                    throw new ToolFailure("Extrusion alias is already in use: " + alias);
                                aliases.Add(alias, extrusion.Id);
                            }
                            result["elementId"] = IdValue(extrusion.Id);
                            break;
                        case "duct_connector":
                            result["elementId"] = IdValue(CreateConnector(doc, manager, row, aliases).Id);
                            break;
                    }
                    results.Add(result);
                }
                catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                {
                    throw new ToolFailure("Family operation " + (index + 1) + " (" + action + "): " + ex.Message);
                }
            }
            doc.Regenerate();
            return new JObject { ["operations"] = results, ["currentType"] = manager.CurrentType?.Name };
        }

        internal static JObject Inspect(Document doc)
        {
            var manager = doc.FamilyManager;
            var parameters = manager.Parameters.Cast<FamilyParameter>().OrderBy(p => p.Definition.Name).ToList();
            var types = manager.Types.Cast<FamilyType>().OrderBy(t => t.Name);
            var geometry = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .Where(e => e is GenericForm || e is FamilyInstance || e is ConnectorElement);
            return new JObject
            {
                ["title"] = doc.Title,
                ["path"] = doc.PathName,
                ["category"] = doc.OwnerFamily.FamilyCategory?.Name,
                ["currentType"] = manager.CurrentType?.Name,
                ["parameters"] = new JArray(parameters.Select(p => new JObject
                {
                    ["name"] = p.Definition.Name,
                    ["storage"] = p.StorageType.ToString(),
                    ["instance"] = p.IsInstance,
                    ["guid"] = p.IsShared ? p.GUID.ToString() : null,
                    ["formula"] = p.Formula,
                })),
                ["types"] = new JArray(types.Select(t => new JObject
                {
                    ["name"] = t.Name,
                    ["values"] = new JObject(parameters.Where(t.HasValue).Select(p => new JProperty(p.Definition.Name, ReadValue(t, p)))),
                })),
                ["elements"] = new JArray(geometry.Select(e =>
                {
                    var item = new JObject
                    {
                        ["id"] = IdValue(e.Id), ["kind"] = e.GetType().Name, ["name"] = e.Name,
                        ["bindings"] = new JObject(e.Parameters.Cast<Parameter>()
                            .Select(p => new { p, family = manager.GetAssociatedFamilyParameter(p) })
                            .Where(x => x.family != null)
                            .Select(x => new JProperty(x.p.Id.ToString(), x.family.Definition.Name))),
                    };
                    if (e is ConnectorElement connector)
                    {
                        item["systemClassification"] = connector.SystemClassification.ToString();
                        item["heightMm"] = connector.CoordinateSystem.Origin.Z * 304.8;
                        item["radiusMm"] = connector.get_Parameter(BuiltInParameter.CONNECTOR_RADIUS)?.AsDouble() * 304.8;
                    }
                    return item;
                })),
            };
        }

        private static JToken ReadValue(FamilyType type, FamilyParameter parameter)
        {
            switch (parameter.StorageType)
            {
                case StorageType.String: return new JValue(type.AsString(parameter));
                case StorageType.Integer: return JToken.FromObject(type.AsInteger(parameter) ?? 0);
                case StorageType.Double: return new JValue(type.AsValueString(parameter));
                case StorageType.ElementId: return new JValue(IdValue(type.AsElementId(parameter)));
                default: return JValue.CreateNull();
            }
        }

        private static void SetCategory(Document doc, string name)
        {
            if (!Enum.TryParse(name, true, out BuiltInCategory category) || !Enum.IsDefined(typeof(BuiltInCategory), category))
                throw new ToolFailure("Expected a BuiltInCategory name, for example OST_DuctTerminal.");
            doc.OwnerFamily.FamilyCategory = doc.Settings.Categories.get_Item(category);
        }

        private static void RemoveElements(Document doc, JObject row)
        {
            var ids = (row["ids"] as JArray ?? throw new ToolFailure("Pass element ids."))
                .Select(id => MakeId((long)id)).Distinct().ToList();
            foreach (var id in ids)
            {
                var element = doc.GetElement(id);
                if (!(element is GenericForm || element is FamilyInstance || element is ConnectorElement))
                    throw new ToolFailure("ID " + id + " is not a family form, nested instance or connector.");
            }
            // Revit also removes dependencies such as a connector's host references and sketch constraints.
            doc.Delete(ids);
        }

        private static void RemoveTypes(FamilyManager manager, JObject row)
        {
            var names = (row["names"] as JArray ?? throw new ToolFailure("Pass type names."))
                .Values<string>().ToHashSet(StringComparer.Ordinal);
            var types = manager.Types.Cast<FamilyType>().Where(t => names.Remove(t.Name)).ToList();
            if (names.Count > 0) throw new ToolFailure("Unknown family types: " + string.Join(", ", names));
            if (types.Count == manager.Types.Size) throw new ToolFailure("Keep at least one family type.");
            foreach (var type in types)
            {
                manager.CurrentType = type;
                manager.DeleteCurrentType();
            }
        }

        private static FamilyParameter Parameter(FamilyManager manager, string name) =>
            manager.get_Parameter(name) ?? throw new ToolFailure("No family parameter named " + name + ".");

        private static void AddParameter(FamilyManager manager, JObject row)
        {
            var name = RequiredStr(row, "name");
            var kind = RequiredStr(row, "kind");
            var instance = Bool(row, "instance", false);
#if REVIT2022_OR_LATER
            var spec = kind switch
            {
                "length" => SpecTypeId.Length,
                "yesNo" => SpecTypeId.Boolean.YesNo,
                "integer" => SpecTypeId.Int.Integer,
                "number" => SpecTypeId.Number,
                "text" => SpecTypeId.String.Text,
                "material" => SpecTypeId.Reference.Material,
                "airFlow" => SpecTypeId.AirFlow,
                "pressure" => SpecTypeId.HvacPressure,
                _ => throw new ToolFailure("Unsupported family parameter kind: " + kind),
            };
            var group = kind switch
            {
                "material" => GroupTypeId.Materials,
                "text" => GroupTypeId.Text,
                "airFlow" => GroupTypeId.MechanicalAirflow,
                "pressure" => GroupTypeId.Mechanical,
                _ => GroupTypeId.Geometry,
            };
            manager.AddParameter(name, group, spec, instance);
#else
            var spec = kind switch
            {
                "length" => ParameterType.Length,
                "yesNo" => ParameterType.YesNo,
                "integer" => ParameterType.Integer,
                "number" => ParameterType.Number,
                "text" => ParameterType.Text,
                "material" => ParameterType.Material,
                "airFlow" => ParameterType.HVACAirflow,
                "pressure" => ParameterType.HVACPressure,
                _ => throw new ToolFailure("Unsupported family parameter kind: " + kind),
            };
            var group = kind switch
            {
                "material" => BuiltInParameterGroup.PG_MATERIALS,
                "text" => BuiltInParameterGroup.PG_TEXT,
                "airFlow" => BuiltInParameterGroup.PG_MECHANICAL_AIRFLOW,
                "pressure" => BuiltInParameterGroup.PG_MECHANICAL,
                _ => BuiltInParameterGroup.PG_GEOMETRY,
            };
            manager.AddParameter(name, group, spec, instance);
#endif
        }

        private static void SetType(Document doc, FamilyManager manager, JObject row)
        {
            var name = RequiredStr(row, "name");
            manager.CurrentType = manager.Types.Cast<FamilyType>().FirstOrDefault(t => t.Name == name) ?? manager.NewType(name);
            if (!(row["values"] is JObject values)) return;
            foreach (var value in values.Properties())
            {
                var parameter = Parameter(manager, value.Name);
                switch (parameter.StorageType)
                {
                    case StorageType.String when value.Value.Type == JTokenType.String:
                        manager.Set(parameter, (string)value.Value);
                        break;
                    case StorageType.Integer when value.Value.Type == JTokenType.Integer || value.Value.Type == JTokenType.Boolean:
                        manager.Set(parameter, value.Value.Type == JTokenType.Boolean ? ((bool)value.Value ? 1 : 0) : (int)value.Value);
                        break;
                    case StorageType.Double when value.Value.Type == JTokenType.Float || value.Value.Type == JTokenType.Integer:
                        manager.Set(parameter, ToInternal(parameter, (double)value.Value));
                        break;
                    case StorageType.ElementId when value.Value.Type == JTokenType.String:
                        var material = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                            .FirstOrDefault(m => m.Name == (string)value.Value);
                        if (material == null) throw new ToolFailure("No material named " + value.Value + ".");
                        manager.Set(parameter, material.Id);
                        break;
                    default: throw new ToolFailure("Value does not match the storage type of " + value.Name + ".");
                }
            }
        }

        private static double ToInternal(FamilyParameter parameter, double value)
        {
#if REVIT2022_OR_LATER
            var spec = parameter.Definition.GetDataType();
            if (UnitUtils.IsMeasurableSpec(spec) && UnitUtils.IsValidUnit(spec, UnitTypeId.Millimeters)) return value / 304.8;
            if (spec == SpecTypeId.AirFlow) return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.CubicMetersPerHour);
            if (spec == SpecTypeId.HvacPressure) return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Pascals);
            if (spec == SpecTypeId.Number) return value;
#else
            switch (parameter.Definition.ParameterType)
            {
                case ParameterType.Length:
                case ParameterType.HVACDuctSize:
                case ParameterType.PipeSize: return value / 304.8;
#if REVIT2021_OR_LATER
                case ParameterType.HVACAirflow: return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.CubicMetersPerHour);
                case ParameterType.HVACPressure: return UnitUtils.ConvertToInternalUnits(value, UnitTypeId.Pascals);
#else
                case ParameterType.HVACAirflow: return UnitUtils.ConvertToInternalUnits(value, DisplayUnitType.DUT_CUBIC_METERS_PER_HOUR);
                case ParameterType.HVACPressure: return UnitUtils.ConvertToInternalUnits(value, DisplayUnitType.DUT_PASCALS);
#endif
                case ParameterType.Number: return value;
            }
#endif
            throw new ToolFailure("Unsupported numeric unit for " + parameter.Definition.Name + ".");
        }

        private static ElementId CreateMaterial(Document doc, JObject row)
        {
            var name = RequiredStr(row, "name");
            var rgb = (row["rgb"] as JArray)?.Values<byte>().ToArray();
            if (rgb == null || rgb.Length != 3) throw new ToolFailure("Pass three RGB components.");
            var id = Material.Create(doc, name);
            ((Material)doc.GetElement(id)).Color = new Color(rgb[0], rgb[1], rgb[2]);
            return id;
        }

        private static CurveArray ProfileLoop(JObject loop)
        {
            var curves = new CurveArray();
            if (OptNum(loop, "diameterMm") is double diameter && loop["points"] == null)
            {
                if (diameter <= 0) throw new ToolFailure("Circle diameter must be positive.");
                var center = XY(loop["center"] as JObject ?? new JObject());
                curves.Append(Arc.Create(center, diameter / 609.6, 0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                curves.Append(Arc.Create(center, diameter / 609.6, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
            }
            else if (loop["points"] is JArray points && loop["diameterMm"] == null)
            {
                var vertices = points.Cast<JObject>().Select(XY).ToList();
                if (vertices.Count > 1 && vertices[0].IsAlmostEqualTo(vertices[vertices.Count - 1]))
                    vertices.RemoveAt(vertices.Count - 1);
                if (vertices.Count < 3) throw new ToolFailure("A polygon needs three or more vertices.");
                for (var i = 0; i < vertices.Count; i++)
                    curves.Append(Line.CreateBound(vertices[i], vertices[(i + 1) % vertices.Count]));
            }
            else throw new ToolFailure("Pass a circle diameter or polygon points for each loop.");
            return curves;
        }

        private static XYZ XY(JObject point) => new XYZ(Num(point, "x", 0) / 304.8, Num(point, "y", 0) / 304.8, 0);

        private static Extrusion CreateExtrusion(Document doc, FamilyManager manager, JObject row)
        {
            var start = OptNum(row, "startMm") ?? throw new ToolFailure("Pass startMm.");
            var end = OptNum(row, "endMm") ?? throw new ToolFailure("Pass endMm.");
            if (end <= start) throw new ToolFailure("endMm must be above startMm.");
            var loops = row["loops"] as JArray;
            if (loops == null || loops.Count == 0) throw new ToolFailure("Pass at least one profile loop.");
            var profile = new CurveArrArray();
            foreach (var loop in loops.Cast<JObject>()) profile.Append(ProfileLoop(loop));
            var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
            var solid = doc.FamilyCreate.NewExtrusion(Bool(row, "solid", true), profile, plane, (end - start) / 304.8);
            // Set the farther offset first to avoid a transient zero or negative depth.
            if (start >= 0)
            {
                solid.EndOffset = end / 304.8;
                solid.StartOffset = start / 304.8;
            }
            else
            {
                solid.StartOffset = start / 304.8;
                solid.EndOffset = end / 304.8;
            }
            var bindings = row["bindings"] as JObject;
            Bind(manager, solid, bindings, "start", BuiltInParameter.EXTRUSION_START_PARAM);
            Bind(manager, solid, bindings, "end", BuiltInParameter.EXTRUSION_END_PARAM);
            Bind(manager, solid, bindings, "visible", BuiltInParameter.IS_VISIBLE_PARAM);
            Bind(manager, solid, bindings, "material", BuiltInParameter.MATERIAL_ID_PARAM);
            return solid;
        }

        private static ConnectorElement CreateConnector(Document doc, FamilyManager manager, JObject row, Dictionary<string, ElementId> aliases)
        {
            var host = row["host"];
            ElementId id;
            if (host?.Type == JTokenType.Integer) id = MakeId((long)host);
            else if (host?.Type != JTokenType.String || !aliases.TryGetValue((string)host, out id))
                throw new ToolFailure("Pass an extrusion ID or an earlier extrusion alias.");
            var extrusion = doc.GetElement(id) as Extrusion ?? throw new ToolFailure("The connector host must be an extrusion.");
            var system = RequiredStr(row, "system") switch
            {
                "supply" => DuctSystemType.SupplyAir,
                "return" => DuctSystemType.ReturnAir,
                "exhaust" => DuctSystemType.ExhaustAir,
                _ => throw new ToolFailure("Unsupported duct system."),
            };
            var direction = Str(row, "direction", "bidirectional") switch
            {
                "in" => FlowDirectionType.In, "out" => FlowDirectionType.Out,
                "bidirectional" => FlowDirectionType.Bidirectional,
                _ => throw new ToolFailure("Unsupported flow direction."),
            };
            var faceNormal = Str(row, "face", "top") switch
            {
                "top" => 1.0, "bottom" => -1.0,
                _ => throw new ToolFailure("Connector face must be top or bottom."),
            };
            var bindings = row["bindings"] as JObject;
            doc.Regenerate();
            var options = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
            var face = extrusion.get_Geometry(options).OfType<Solid>().SelectMany(s => s.Faces.Cast<Face>())
                .OfType<PlanarFace>().Where(f => f.Reference != null && f.FaceNormal.Z * faceNormal > 0.99)
                .OrderByDescending(f => f.Area).FirstOrDefault();
            if (face == null) throw new ToolFailure("No horizontal connector face found on the extrusion.");
            var connector = ConnectorElement.CreateDuctConnector(doc, system, ConnectorProfileType.Round, face.Reference);
            doc.Regenerate();
            connector.get_Parameter(BuiltInParameter.RBS_DUCT_FLOW_DIRECTION_PARAM).Set((int)direction);
            if (Bool(row, "presetFlow", false))
                connector.get_Parameter(BuiltInParameter.RBS_DUCT_FLOW_CONFIGURATION_PARAM).Set(1); // Preset
            if (Str(bindings, "pressureDrop") != null)
                connector.get_Parameter(BuiltInParameter.RBS_DUCT_FITTING_LOSS_METHOD_PARAM).Set(4); // Specific loss
            if (OptNum(row, "radiusMm") is double radius)
                connector.get_Parameter(BuiltInParameter.CONNECTOR_RADIUS).Set(radius / 304.8);
            Bind(manager, connector, bindings, "radius", BuiltInParameter.CONNECTOR_RADIUS);
            Bind(manager, connector, bindings, "flow", BuiltInParameter.RBS_DUCT_FLOW_PARAM);
            Bind(manager, connector, bindings, "pressureDrop", BuiltInParameter.RBS_PRESSURE_DROP);
            return connector;
        }

        private static void Bind(FamilyManager manager, Element element, JObject bindings, string key, BuiltInParameter id)
        {
            var name = Str(bindings, key);
            if (name == null) return;
            var parameter = element.get_Parameter(id);
            if (parameter == null || !manager.CanElementParameterBeAssociated(parameter))
                throw new ToolFailure("Could not bind " + key + " on element " + element.Id + ".");
            manager.AssociateElementParameterToFamilyParameter(parameter, Parameter(manager, name));
        }
    }
}
