using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Mcp;
using NetIntelligentChat.Core.Tools;
using static RevitIntelligentChat.Core.Revit.RevitSchema;

namespace RevitIntelligentChat.Core.Revit
{
    public sealed partial class RevitTools
    {
        private IEnumerable<ToolEntry> FamilyEntries()
        {
            const string g = RevitToolGroups.Families;

            yield return GatewayRead(g, "list_families",
                "Families loaded into the project and their types: family, category, type, typeId, instance count, whether in-place. Returns a set sN. With includeTypes=false — one row per family with type and instance counts.",
                ToolArgs.Schema(new JObject
                {
                    ["category"] = Str("Category: OST_Doors, Doors, “Doors”, etc."),
                    ["name"] = Str("Part of the family or type name"),
                    ["includeTypes"] = Bool("Show each type as a separate row (default true)"),
                }));

            yield return GatewayRead(g, "get_family_details",
                "Family details: category, types (id, name, instance count), type parameters, family file path and size (if known), whether the family is in-place.",
                ToolArgs.Schema(new JObject
                {
                    ["family"] = Str("Family name"),
                    ["familyId"] = Int("ElementId of the family (Family)"),
                }));

            yield return WriteTool(g, "load_family",
                "Load a family from an .rfa file (path) into the project. The file must be in a folder allowed to the chat (the user can allow a folder outside the list with a card). If a family of the same name is already loaded, the family is updated; existing type parameter values are overwritten only when overwriteParameterValues=true (default false; the plan states it). Returns the family id and created/available types. The change is confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["path"] = Str("Full path to the .rfa file"),
                    ["overwriteParameterValues"] = Bool("Overwrite existing type parameter values from the file when the family is already loaded (default false)"),
                    ["dryRun"] = Bool("Check the path and show the plan without loading"),
                }, "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["path"] = await AuthorizeReadFileAsync((string)copy["path"], ct).ConfigureAwait(false);
                    return await WriteAsync("load_family", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return ReadTool(g, "get_family_definition",
                "Read a .rfa family into a declarative JSON definition (parameters, types, reference planes, curves, forms, connectors, nested/profile families, filled regions, texts). The file is not modified; an open document is read from memory (sourceIsOpenInRevit/unsavedChanges). Output is bounded (time, nesting, curves/forms per family, section items, serialized size); truncated results include reasons and counts. Use summaryOnly or includeGeometry=false for large families. Path must be allowed. Details: docs/tools.md.",
                ToolArgs.Schema(new JObject
                {
                    ["path"] = Str("Full path to an .rfa file"),
                    ["includeGeometry"] = Bool("Include geometry and curve data (default true)"),
                    ["summaryOnly"] = Bool("Return only counts and metadata without geometry (default false)"),
                }, "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    var path = copy["path"] != null && copy["path"].Type == JTokenType.String ? (string)copy["path"] : null;
                    if (!string.IsNullOrWhiteSpace(path))
                        copy["path"] = await AuthorizeReadFileAsync(path, ct).ConfigureAwait(false);
                    return await ReadFromGateway("get_family_definition", copy, ct).ConfigureAwait(false);
                });

            yield return WriteTool(g, "create_family",
                "Create a new .rfa family from a template and optionally load it into the project. Basic mode supports parameters/formulas and box/cylinder/prism shapes. Definition mode (definition or definitionPath JSON from get_family_definition) recreates parameters, types, reference planes, curves, forms, connectors, nested/profile families, filled regions and texts; API-limited items are reported in problems/warnings, and complete/status/problemCount/warningCount report the outcome. strict=true fails without saving when any problem is reported. Inline definitions are limited to 1.5 MB; .json definition files to 8 MB. Template is inferred from category/placement or passed by name/path (tag categories without a dedicated template ? Planting Tags / OST_PlantingTags, Property Line Segment Tags / OST_SitePropertyLineSegmentTags and Property Line Tags / OST_SitePropertyTags ? use the generic tag template for ViewBased and set the family category, including when the template is passed explicitly; only these tag-fallback categories are reassigned, so their loaded tag types work with tag_elements). Path must be allowed; overwrite=true replaces an existing file (the plan states it); load=true (default) loads into the project. Use basic shapes only for simple massing; use definition/definitionPath for real families, multiple types, annotation content and openings, and verify with get_family_definition after creation. Always confirmed with a card. Details: docs/tools.md.",
                ToolArgs.Schema(new JObject
                {
                    ["name"] = Str("Family name"),
                    ["path"] = Str("Full path to the new .rfa file"),
                    ["template"] = Str("Family template name or full path to a .rft file (default Metric Generic Model.rft; when omitted with category/placementType the matching template is inferred, e.g. tag/annotation/title block templates)"),
                    ["category"] = Str("BuiltInCategory name (OST_Doors) or numeric category id for template inference in basic mode"),
                    ["placementType"] = Str("Family placement type for template inference: ViewBased, OneLevelBased, OneLevelBasedHosted, TwoLevelsBased, WorkPlaneBased, CurveBased, CurveBasedDetail"),
                    ["definition"] = Obj("Full family definition object returned by get_family_definition"),
                    ["definitionPath"] = Str("Path to a JSON file with a family definition returned by get_family_definition"),
                    ["strict"] = Bool("Definition mode: fail and do not save when any problem is reported (default false)"),
                    ["overwrite"] = Bool("Overwrite an existing file (default false)"),
                    ["typeName"] = Str("Family type name to set (default: family name or definition current type)"),
                    ["load"] = Bool("Load the family into the active project after saving (default true)"),
                    ["parameters"] = Array(Object(new[]
                    {
                        P("name", Str("Parameter name")),
                        P("type", Enum("Parameter type", "Text", "Number", "Integer", "Length", "Area", "Volume", "Angle", "YesNo")),
                        P("instance", Bool("True for an instance parameter, false for a type parameter (default false)")),
                        P("value", Str("Default value: Length in mm, Area in m², Volume in m³, Angle in degrees; numbers or text")),
                        P("formula", Str("Optional Revit formula")),
                    }, "name", "type"), "Family parameters"),
                    ["shapes"] = Array(Object(new[]
                    {
                        P("type", Enum("Shape type", "box", "cylinder", "prism")),
                        P("void", Bool("True to cut a void extrusion instead of a solid (default false)")),
                        P("min", Point("Box minimum corner in mm")),
                        P("max", Point("Box maximum corner in mm")),
                        P("center", Point("Cylinder base center in mm")),
                        P("radius", Num("Cylinder radius in mm")),
                        P("height", Num("Cylinder height in mm")),
                        P("points", Points("Prism profile points in XY, mm (z is ignored)")),
                        P("baseZ", Num("Prism base elevation in mm (default 0)")),
                    }, "type"), "Geometry shapes in family coordinates (mm)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "name", "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    if (copy["definition"] != null && copy["definition"].Type != JTokenType.Null)
                    {
                        var inlineDefinition = copy["definition"] as JObject;
                        if (inlineDefinition == null)
                            throw new ToolFailure("Family definition field \"definition\" must be a JSON object returned by get_family_definition.");
                        var inlineError = RevitFamilyDefinitionLimits.ValidateDefinition(inlineDefinition, false);
                        if (inlineError != null) throw new ToolFailure(inlineError);
                    }
                    copy["path"] = await AuthorizeWriteFileAsync((string)copy["path"], ct).ConfigureAwait(false);
                    var template = copy["template"] != null && copy["template"].Type == JTokenType.String ? (string)copy["template"] : null;
                    var rooted = RevitTemplatePaths.IsRooted(template);
                    RevitTemplatePaths.ValidateTemplateArgument(template, rooted);
                    if (!string.IsNullOrWhiteSpace(template) && rooted)
                        copy["template"] = await AuthorizeReadFileAsync(template, ct).ConfigureAwait(false);
                    var definitionPathToken = copy["definitionPath"];
                    if (definitionPathToken != null && definitionPathToken.Type != JTokenType.Null)
                    {
                        if (definitionPathToken.Type != JTokenType.String)
                            throw new ToolFailure("Family definition path field \"definitionPath\" must be a string.");
                        var definitionPath = (string)definitionPathToken;
                        if (!string.IsNullOrWhiteSpace(definitionPath))
                        {
                            definitionPath = await AuthorizeReadFileAsync(definitionPath, ct).ConfigureAwait(false);
                            var pathError = RevitFamilyDefinitionLimits.ValidateDefinitionFile(definitionPath);
                            if (pathError != null) throw new ToolFailure(pathError);
                            copy["definitionPath"] = definitionPath;
                        }
                    }
                    return await WriteAsync("create_family", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return WriteTool(g, "create_family_document",
                "Create a new .rfa from an .rft template or copy an editable family loaded in the active project, preserving its parameters and GUIDs. Pass exactly one source. The output must be a new file. Returns the opened family document path.",
                ToolArgs.Schema(new JObject
                {
                    ["path"] = Str("Full output path to a new .rfa"),
                    ["template"] = Str("Full path to an .rft template"),
                    ["sourceFamily"] = Str("Exact name of an editable family in the active project"),
                    ["activate"] = Bool("Activate the new family in Revit (default true)"),
                    ["dryRun"] = Bool("Show the plan without creating a file"),
                }, "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["path"] = await AuthorizeWriteFileAsync((string)copy["path"], ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace((string)copy["template"]))
                        copy["template"] = await AuthorizeReadFileAsync((string)copy["template"], ct).ConfigureAwait(false);
                    return await WriteAsync("create_family_document", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayRead(g, "inspect_family_document",
                "Inspect an open RFA: category, family parameters with GUIDs and formulas, values by type, forms with IDs, and duct connector and parameter bindings. The RFA must be active in the Revit chat.",
                ToolArgs.Schema(new JObject
                {
                    ["document"] = Str("Optional expected path or title of the active RFA"),
                }));

            yield return GatewayWrite(g, "edit_family_document",
                "Apply ordered family editor operations in one transaction. See the operation schemas for shapes and binding names. IDs from inspect_family_document or aliases from earlier operations can be used as connector hosts. Save the RFA separately.",
                ToolArgs.Schema(new JObject
                {
                    ["document"] = Str("Optional expected path or title of the active RFA"),
                    ["operations"] = FamilyOperationSchema(),
                    ["dryRun"] = Bool("Show the operation plan without changing the family"),
                }, "operations"));

            yield return GatewayWrite(g, "manage_family_types",
                "Manage family types in the project: action=duplicate — create a copy of type typeId named newName; action=rename — rename type typeId to newName (if newName equals the current name and values are given, the values are still applied); action=update — set type parameter values without renaming; action=delete — delete type typeId (if it has no instances). values object {parameterName: value} sets type parameters after duplicate/rename or for update (for lengths, a string with a unit or a number in project units); the confirmation card previews parameter values. If some values fail they are listed in problems with \"not applied\"; when no value could be applied the change is rolled back and an error is returned; strict=true rolls back duplicate/rename/update if any value fails. newName is rejected for update/delete. Returns the type id/name, valuesApplied and problems. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "duplicate", "rename", "update", "delete"),
                    ["typeId"] = Int("ElementId of the type (FamilySymbol) from list_families"),
                    ["newName"] = Str("New type name (duplicate, rename only)"),
                    ["values"] = Obj("Type parameter values to set: {parameterName: value} (duplicate, rename, update)"),
                    ["strict"] = Bool("Roll back duplicate/rename/update if any value cannot be applied (default false)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action", "typeId"));

            yield return GatewayWrite(g, "expose_family_parameters",
                "Make read-only connector-driven family parameters editable: opens matching loaded families with EditFamily, finds connector element parameters (Radius, Width, Height, Diameter, Angle) associated with family parameters, adds editable instance proxy parameters <proxyPrefix><name> (default proxyPrefix RIC_, so RIC_<name>), copies each family type's current default value into the proxy, sets the original parameter formula to the proxy (<proxyPrefix><name>) and reloads the modified families into the project. familyNames restricts exact family names (default all editable loaded families with connectors); parameterNames restricts original parameter names. Existing proxies are reused. Reloading overwrites existing project type parameter values from the edited family (the plan states this). Returns mapping family -> { originalName: proxyName } for use with set_parameters; problems list ineligible families/parameters.",
                ToolArgs.Schema(new JObject
                {
                    ["familyNames"] = Strs("Optional exact family names to process"),
                    ["parameterNames"] = Strs("Optional original family parameter names to expose"),
                    ["proxyPrefix"] = Str("Prefix for created proxy instance parameters (default RIC_)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayRead(g, "audit_families",
                "Family and type audit: unused families and types, in-place families, families with many types, duplicate type names. Returns a set sN with issues and recommendations.",
                ToolArgs.Schema(new JObject
                {
                    ["category"] = Str("Limit to a category"),
                    ["includeUnused"] = Bool("Find unused families and types (default true)"),
                    ["includeInPlace"] = Bool("Find in-place families (default true)"),
                }));

            yield return WriteTool(g, "export_families",
                "Export loaded project families to .rfa files in folder (the folder must be allowed by the file policy): optional categories filter (OST_PipeFitting, OST_TitleBlocks, ...), optional familyNames filter, overwrite (default true). Uses EditFamily and SaveAs. Returns saved files and problems. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["folder"] = Str("Target folder for .rfa files"),
                    ["categories"] = Strs("Optional category filter, e.g. OST_PipeFitting"),
                    ["familyNames"] = Strs("Optional exact family names to export"),
                    ["document"] = Str("Optional open document title or path (or substring); default active document"),
                    ["overwrite"] = Bool("Overwrite existing .rfa files (default true)"),
                    ["dryRun"] = Bool("Show the plan without changing files"),
                }, "folder"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["folder"] = await AuthorizeWriteFolderAsync((string)copy["folder"], ct).ConfigureAwait(false);
                    return await WriteAsync("export_families", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });
        }
        private static JObject FamilyOperationSchema()
        {
            JObject Op(string action, params KeyValuePair<string, JObject>[] fields)
            {
                var schema = Object(fields, fields.Select(f => f.Key).ToArray());
                ((JObject)schema["properties"])["op"] = Enum("Family editor operation", action);
                ((JArray)schema["required"]).Add("op");
                return schema;
            }

            JObject Optional(JObject schema, string key, JObject field)
            {
                ((JObject)schema["properties"])[key] = field;
                return schema;
            }

            var loop = new JObject
            {
                ["oneOf"] = new JArray(
                    Object(new[] { P("diameterMm", Num("Circle diameter")), P("center", Point("Optional center (default origin); only x and y are used")) }, "diameterMm"),
                    Object(new[] { P("points", Points("Polygon vertices in XY order; closes automatically; use for rectangles and other closed polygons")) }, "points"))
            };
            var extrusion = Op("extrusion", P("loops", Array(loop, "Closed XY profiles; inner loops create holes")), P("startMm", Num("Bottom offset from family origin")), P("endMm", Num("Top offset from family origin")));
            Optional(extrusion, "solid", Bool("Solid instead of void (default true)"));
            Optional(extrusion, "alias", Str("Batch alias for a connector host"));
            Optional(extrusion, "bindings", Object(new[]
            {
                P("start", Str("Length parameter for start")), P("end", Str("Length parameter for end")),
                P("visible", Str("Yes/no parameter for visibility")), P("material", Str("Material parameter")),
            }));

            var connector = Op("duct_connector", P("host", new JObject { ["oneOf"] = new JArray(Int("Extrusion ID"), Str("Earlier extrusion alias")) }),
                P("system", Enum("Duct system", "supply", "return", "exhaust")));
            Optional(connector, "face", Enum("Planar extrusion face; defaults to top", "top", "bottom"));
            Optional(connector, "direction", Enum("Flow direction; defaults to bidirectional", "in", "out", "bidirectional"));
            Optional(connector, "presetFlow", Bool("Use preset flow (default false)"));
            Optional(connector, "radiusMm", Num("Fixed radius if no radius parameter is bound"));
            Optional(connector, "bindings", Object(new[]
            {
                P("radius", Str("Length parameter for radius")), P("flow", Str("Air flow parameter")),
                P("pressureDrop", Str("Pressure parameter; sets specific loss method")),
            }));
            return Array(new JObject
            {
                ["oneOf"] = new JArray(
                    Op("category", P("name", Str("BuiltInCategory, for example OST_DuctTerminal"))),
                    Op("remove_elements", P("ids", Ids("Family form, connector or nested family instance IDs"))),
                    Op("remove_types", P("names", Strs("Exact type names"))),
                    Op("parameter", P("name", Str("New family parameter name")),
                        P("kind", Enum("Parameter type", "length", "yesNo", "integer", "number", "text", "material", "airFlow", "pressure")),
                        P("instance", Bool("Instance parameter; false for type"))),
                    Op("formula", P("name", Str("Existing parameter name")), P("value", Str("Revit formula"))),
                    Optional(Op("type", P("name", Str("Exact name to create or update"))), "values", Obj("Parameter name → value. Lengths in mm, airflow in m³/h, pressure in Pa, material by exact name, yes/no as boolean.")),
                    Op("material", P("name", Str("New material name")), P("rgb", Array(Int("Component 0–255"), "Red, green, blue"))),
                    extrusion,
                    connector)
            }, "Ordered operations; all changes roll back if any operation fails");
        }
    }
}
