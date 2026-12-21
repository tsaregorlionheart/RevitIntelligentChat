using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using static RevitIntelligentChat.Core.Revit.RevitSchema;

namespace RevitIntelligentChat.Core.Revit
{
    public sealed partial class RevitTools
    {
        private IEnumerable<ToolEntry> DocumentationEntries()
        {
            const string g = RevitToolGroups.Documentation;

            yield return WriteTool(g, "create_view",
                "Create views in one call: kind=FloorPlan, CeilingPlan or AreaPlan (requires level; AreaPlan uses areaSchemeName/areaSchemeId); kind=ThreeD (isometric); kind=Section (bboxMin and bboxMax in mm — the volume captured by the section, and direction — where the view looks: north/south/east/west, default south); kind=Elevation (point — the elevation marker point on the plan in mm and direction — cardinal direction); kind=DraftingView; kind=Rendering creates an image/rendering view (ImageView) from imagePath (PNG/JPG/BMP/TIF; the file path must be allowed to the chat — use export_document format=image to produce an image from a 3D view first when recreating saved renderings). Optional name, viewFamilyTypeName/viewFamilyTypeId (ViewFamilyType of the matching view family; default first type of that family), scale (1:N), detailLevel, templateName/templateId, phase (phase name or id), phaseFilter (phase filter name or id). Returns ids of created views. Supports kind=Detail and exact sectionBox {min,max,origin,basisX,basisY,basisZ} for Section/Detail and orientation {eye,forward,up} for ThreeD. Pass source scale, detailLevel, phase/phaseFilter and templateName/templateId explicitly when recreating views; verify with list_views/get_sheet_content after creation.",
                ToolArgs.Schema(new JObject
                {
                    ["views"] = Array(Object(new[]
                    {
                        P("kind", Enum("View type", "FloorPlan", "CeilingPlan", "AreaPlan", "Section", "Detail", "Elevation", "ThreeD", "DraftingView", "Rendering")),
                        P("name", Str("View name")),
                        P("imagePath", Str("Path to the image file for kind=Rendering (PNG/JPG/BMP/TIF; must be allowed to the chat)")),
                        P("level", Str("Level name or id (FloorPlan, CeilingPlan, AreaPlan)")),
                        P("areaSchemeName", Str("Area scheme name (AreaPlan; optional if the project has one scheme)")),
                        P("areaSchemeId", Int("ElementId of the AreaScheme (AreaPlan)")),
                        P("bboxMin", Point("Minimum point of the section region, mm (Section)")),
                        P("bboxMax", Point("Maximum point of the section region, mm (Section)")),
                        P("point", Point("Elevation marker point on the plan, mm")),
                        P("direction", Enum("View direction or cardinal direction", "north", "south", "east", "west")),
                        P("sectionBox", Object(new[]
                        {
                            P("min", Point("Local minimum corner of the section box, mm")),
                            P("max", Point("Local maximum corner of the section box, mm")),
                            P("origin", Point("Transform origin in model coordinates, mm")),
                            P("basisX", Vector("Transform basis X unit vector")),
                            P("basisY", Vector("Transform basis Y unit vector (view up)")),
                            P("basisZ", Vector("Transform basis Z unit vector (view direction)")),
                        }, "min", "max", "origin", "basisX", "basisY", "basisZ")),
                        P("orientation", Object(new[]
                        {
                            P("eye", Point("3D camera eye position in model coordinates, mm")),
                            P("forward", Vector("3D camera forward direction unit vector")),
                            P("up", Vector("3D camera up direction unit vector")),
                        }, "eye", "forward", "up")),
                        P("scale", Int("Scale 1:N, e.g. 100")),
                        P("detailLevel", Enum("Detail level", "Coarse", "Medium", "Fine")),
                        P("viewFamilyTypeName", Str("ViewFamilyType name (optional; must match the requested view kind family)")),
                        P("viewFamilyTypeId", Int("ElementId of the ViewFamilyType (optional)")),
                        P("templateName", Str("View template name")),
                        P("templateId", Int("ElementId of the view template")),
                        P("phase", Str("Phase name or id (optional)")),
                        P("phaseFilter", Str("Phase filter name or id (optional)")),
                    }, "kind"), "Views to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "views"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    var views = copy["views"] as JArray;
                    if (views != null)
                    {
                        foreach (var item in views.OfType<JObject>())
                        {
                            var imagePath = item["imagePath"] != null && item["imagePath"].Type == JTokenType.String ? (string)item["imagePath"] : null;
                            if (!string.IsNullOrWhiteSpace(imagePath))
                                item["imagePath"] = await AuthorizeReadFileAsync(imagePath, ct).ConfigureAwait(false);
                        }
                    }
                    return await WriteAsync("create_view", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayWrite(g, "duplicate_view",
                "Duplicate views (viewIds): option=duplicate (without detailing), dependent (dependent view), withDetailing (with detailing, default). For a single view you can specify name; for several — prefix and/or suffix for the name. Returns ids of the new views.",
                ToolArgs.Schema(new JObject
                {
                    ["viewIds"] = Ids("ElementId of views to duplicate"),
                    ["option"] = Enum("Duplication method", "duplicate", "dependent", "withDetailing"),
                    ["name"] = Str("New view name (for a single view)"),
                    ["prefix"] = Str("Prefix for new view names"),
                    ["suffix"] = Str("Suffix for new view names"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "viewIds"));

            yield return GatewayWrite(g, "apply_view_template",
                "Apply a view template (templateId or templateName) to views viewIds; action=remove removes the template from views (templateId not needed).",
                ToolArgs.Schema(new JObject
                {
                    ["viewIds"] = Ids("View ElementId"),
                    ["action"] = Enum("Operation", "apply", "remove"),
                    ["templateId"] = Int("ElementId of the view template"),
                    ["templateName"] = Str("View template name"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "viewIds"));

            yield return GatewayWrite(g, "create_view_template",
                "Create view template templateName either from existing view sourceViewId (its settings are copied) or, when sourceViewId is omitted, from explicit settings in view — same fields as one create_view item (kind, level, areaSchemeName/Id, viewFamilyTypeName/Id, scale, detailLevel, discipline, phase, phaseFilter, cropActive, cropVisible, viewRange offsets/levels, sectionBox/orientation, bboxMin/Max for Section/Detail, point/direction for Elevation). The explicit-settings mode creates a temporary view with those settings, turns it into a template and deletes the temporary view. After creation use set_parameters on the template id for any additional template-level parameters and apply_view_template/set_view_properties to apply or edit overrides. Returns the template id.",
                ToolArgs.Schema(new JObject
                {
                    ["sourceViewId"] = Int("ElementId of the sample view (optional when view is specified)"),
                    ["templateName"] = Str("New template name"),
                    ["view"] = Obj("Explicit view settings (create_view item fields) used when sourceViewId is omitted"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "templateName"));

            yield return GatewayWrite(g, "set_view_properties",
                "Change view properties (viewId; default active view): name, scale (1:N), detailLevel, discipline, phase (phase name or id), cropActive, cropVisible, cropBoxMin/cropBoxMax (view crop box local corners, mm; the existing view crop transform is preserved, so plan views use model x/y and rotated elevation/section views use local coordinates), viewRangeTopOffset/viewRangeCutOffset/viewRangeBottomOffset/viewRangeDepthOffset and viewRangeTopLevel/viewRangeCutLevel/viewRangeBottomLevel/viewRangeDepthLevel (plan views and view templates; offsets in mm, plane levels by name or id, or none/-1), annotationCropActive, annotationCropVisible, sectionBoxMin/sectionBoxMax (for a 3D view, mm), nonControlledTemplateParams (for a view template: BuiltInParameter names such as VIEW_SCALE/VIEW_DETAIL_LEVEL/VIEW_DISCIPLINE or shared/project parameter names to make overridable per view). Setting a value equal to the current one is a no-op. Only the specified properties are changed. Read list_views/get_sheet_content before and after to verify effective scale, detail level, template, crop, phase and ranges.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["name"] = Str("New view name"),
                    ["scale"] = Int("Scale 1:N"),
                    ["detailLevel"] = Enum("Detail level", "Coarse", "Medium", "Fine"),
                    ["discipline"] = Enum("Discipline", "Architectural", "Structural", "Mechanical", "Electrical", "Plumbing", "Coordination"),
                    ["phase"] = Str("Phase name or id"),
                    ["phaseFilter"] = Str("Phase filter name or id"),
                    ["cropActive"] = Bool("Crop region enabled"),
                    ["cropVisible"] = Bool("Show crop region"),
                    ["cropBoxMin"] = Point("View crop box minimum corner in model coordinates, mm"),
                    ["cropBoxMax"] = Point("View crop box maximum corner in model coordinates, mm"),
                    ["viewRangeTopOffset"] = Num("Floor plan top clip plane offset from the view level, mm"),
                    ["viewRangeCutOffset"] = Num("Floor plan cut plane offset from the view level, mm"),
                    ["viewRangeBottomOffset"] = Num("Floor plan bottom clip plane offset from the view level, mm"),
                    ["viewRangeDepthOffset"] = Num("Floor plan view depth offset from the view level, mm"),
                    ["viewRangeTopLevel"] = Str("Level name or id for the top clip plane level (optional; -1/none clears the level reference)"),
                    ["viewRangeCutLevel"] = Str("Level name or id for the cut plane level (optional; -1/none clears the level reference)"),
                    ["viewRangeBottomLevel"] = Str("Level name or id for the bottom clip plane level (optional; -1/none clears the level reference)"),
                    ["viewRangeDepthLevel"] = Str("Level name or id for the view depth plane level (optional; -1/none clears the level reference)"),
                    ["annotationCropActive"] = Bool("Annotation crop enabled"),
                    ["annotationCropVisible"] = Bool("Show annotation crop"),
                    ["sectionBoxMin"] = Point("Minimum of the 3D view section box, mm"),
                    ["sectionBoxMax"] = Point("Maximum of the 3D view section box, mm"),
                    ["nonControlledTemplateParams"] = Strs("For a view template: BuiltInParameter names or shared/project parameter names to make non-controlled (overridable per view)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "manage_view_visibility",
                "Permanently hide or show on the view (viewId; default active): categories (hideCategories/showCategories), elements (hideElements/showElements), worksets (hideWorksets/showWorksets), view filters (addFilters/removeFilters — filter names). The specified lists are applied in one transaction.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["hideCategories"] = Strs("Categories: OST_..., English or localized names"),
                    ["showCategories"] = Strs("Categories"),
                    ["hideElements"] = Ids("ElementId of elements"),
                    ["showElements"] = Ids("ElementId of elements"),
                    ["hideWorksets"] = Strs("Workset names"),
                    ["showWorksets"] = Strs("Workset names"),
                    ["addFilters"] = Strs("View filter names"),
                    ["removeFilters"] = Strs("View filter names"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return ReadTool(g, "list_view_filters",
                "View filters: all project filters (if viewId is not specified) or those applied to view viewId: id, name, categories, whether applied to the view, overrides (color, transparency, visibility). Returns a set sN.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; without it — all project filters"),
                }),
                (args, ct) => ReadFromGateway("list_view_filters", args, ct));

            yield return ReadTool(g, "inspect_view_graphics",
                "View graphics (active or viewId/viewName): template, whether overrides are allowed; category overrides (categories), element overrides (elementIds) and view filter overrides (order, type, categories/elements, visibility, enabled state, colors and hatches). If filterId and elementIds are given, checks which elements pass the filter (filterTest).",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["viewName"] = Str("View name or part of it"),
                    ["categories"] = Strs("Categories to check category overrides"),
                    ["elementIds"] = Ids("ElementId of elements to check overrides and filter"),
                    ["filterId"] = Int("ElementId of the filter to test elementIds against"),
                }),
                (args, ct) => ReadFromGateway("inspect_view_graphics", args, ct));

            yield return GatewayWrite(g, "manage_view_filters",
                "View filters: action=create — create filter name for categories with rules [{parameter, op, value}] (empty rules creates a category-only filter) and, if viewId is given, apply it to the view; action=apply — apply filter filterId/filterName to view viewId; action=remove — remove the filter from the view; action=delete — delete the filter from the project. Optional view filter settings (create with viewId, or apply): enabled (bool filter enabled), visible (bool elements passing the filter are visible), override graphic overrides {color, projectionLineColor, cutLineColor, surfaceForegroundColor, surfaceBackgroundColor, cutForegroundColor, cutBackgroundColor (#RRGGBB), projectionLineWeight, cutLineWeight, projectionLinePatternName ('solid' or line pattern name), cutLinePatternName, surfaceForegroundPatternName, surfaceBackgroundPatternName, cutForegroundPatternName, cutBackgroundPatternName (fill pattern name), surfaceForegroundPatternVisible, surfaceBackgroundPatternVisible, cutForegroundPatternVisible, cutBackgroundPatternVisible, transparency 0-100, halftone, detailLevel}.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "apply", "remove", "delete"),
                    ["name"] = Str("Filter name (create)"),
                    ["categories"] = Strs("Filter categories"),
                    ["rules"] = Array(Object(new[]
                    {
                        P("parameter", Str("Parameter name, BuiltInParameter or GUID")),
                        P("op", Enum("Condition", "equals", "not_equals", "contains", "not_contains", "starts_with", "not_starts_with", "ends_with", "not_ends_with", "gt", "gte", "lt", "lte", "has_value", "no_value")),
                        P("value", Str("Value")),
                    }, "parameter", "op"), "Filter rules (may be empty for a category-only filter)"),
                    ["filterId"] = Int("ElementId of the filter (apply, remove, delete)"),
                    ["filterName"] = Str("Filter name (apply, remove, delete)"),
                    ["viewId"] = Int("View ElementId"),
                    ["override"] = Obj("Graphic overrides: color/projectionLineColor/cutLineColor/surfaceForegroundColor/surfaceBackgroundColor/cutForegroundColor/cutBackgroundColor (#RRGGBB), projectionLineWeight/cutLineWeight, projectionLinePatternName/cutLinePatternName, surfaceForegroundPatternName/surfaceBackgroundPatternName/cutForegroundPatternName/cutBackgroundPatternName, pattern visibility booleans, transparency, halftone, detailLevel"),
                    ["enabled"] = Bool("Enable/disable the filter on the view"),
                    ["visible"] = Bool("Elements passing the filter are visible"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "override_graphics",
                "Override graphics of elements or categories on the view (viewId; default active): color (“#RRGGBB”), transparency (0–100), halftone (true/false). Unspecified overrides are preserved. Use reset=true to remove direct overrides. Specify elementIds (or set) and/or categories.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["categories"] = Strs("Categories"),
                    ["color"] = Str("Color as #RRGGBB"),
                    ["transparency"] = Int("Transparency 0–100"),
                    ["halftone"] = Bool("Halftone (faded)"),
                    ["reset"] = Bool("Clear direct overrides rather than editing individual values"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "copy_view_filters",
                "Copy filters of the source view (sourceViewId/sourceViewName) to other views targetViewIds with their graphic overrides, visibility and enabled state. filterIds — which filters to copy (default all applied to the source).",
                ToolArgs.Schema(new JObject
                {
                    ["sourceViewId"] = Int("ElementId of the source view"),
                    ["sourceViewName"] = Str("Source view name"),
                    ["targetViewIds"] = Ids("ElementId of target views"),
                    ["filterIds"] = Ids("ElementId of filters; empty — all filters of the source"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "targetViewIds"));

            yield return GatewayWrite(g, "isolate_elements",
                "Temporarily isolate elements in the view (Temporary Hide/Isolate, state is not saved to the model): elementIds or clear=true to reset isolation. viewId — view (default active).",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["viewName"] = Str("View name"),
                    ["elementIds"] = Ids("ElementId of elements (or set)"),
                    ["clear"] = Bool("Reset temporary isolation/hiding in the view"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "color_by_parameter",
                "Color elements of categories on the view (viewId; default active) by values of parameter parameter: each value gets its own color from palette (list of #RRGGBB) or an automatic palette. Returns value → color mapping. Elements without a value are not changed.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["categories"] = Strs("Categories"),
                    ["parameter"] = Str("Parameter name, BuiltInParameter or GUID"),
                    ["palette"] = Strs("Colors #RRGGBB in order"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "categories", "parameter"));

            yield return GatewayWrite(g, "tag_elements",
                "Tag elements in the view (viewId; default active). You can specify elementIds (or set) or categories - then all matching elements in the view are tagged. onlyUntagged=true (default) skips elements already tagged anywhere in the project (explicit tags still allow deliberate placement on another view). tagTypeName/tagTypeId - tag type; if omitted, the first matching tag type of the category is used. Advanced placement: pass tags [{viewId, elementId, tagTypeId/tagTypeName, headPoint (mm), orientation=Horizontal|Vertical|AnyModelDirection (room tags: Horizontal|Vertical|Model), rotationDeg or rotationRad, hasLeader, leaderEndCondition=Attached|Free, leaderEnd (mm), leaderElbow (mm)}] to create tags at exact positions with rotation and leaders. Returns the number of tags and skipped elements. For faithful tagging prefer the explicit tags array with the correct viewId for each element; category mode tags matching elements visible in the view and can duplicate tags or place them on other levels. Verify unique tagged counts with find_untagged/get_element.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View ElementId; default active"),
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["categories"] = Strs("Categories to tag all view elements"),
                    ["tagTypeName"] = Str("Tag type name"),
                    ["tagTypeId"] = Int("ElementId of the tag type"),
                    ["onlyUntagged"] = Bool("Do not tag already tagged elements (default true)"),
                    ["tags"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId")),
                        P("elementId", Int("ElementId of the element to tag (or a room for a room tag)")),
                        P("tagTypeName", Str("Tag type name")),
                        P("tagTypeId", Int("Tag type ElementId")),
                        P("headPoint", Point("Tag head position, mm")),
                        P("orientation", Str("Tag orientation: Horizontal, Vertical, AnyModelDirection (room tags: Horizontal, Vertical, Model)")),
                        P("rotationDeg", Num("Tag rotation, degrees")),
                        P("rotationRad", Num("Tag rotation, radians")),
                        P("hasLeader", Bool("Add or remove the tag leader")),
                        P("leaderEndCondition", Enum("Leader end condition", "Attached", "Free")),
                        P("leaderEnd", Point("Leader end point, mm")),
                        P("leaderElbow", Point("Leader elbow point, mm")),
                    }, "viewId", "elementId"), "Explicitly placed tags with optional type, head point, rotation, and leader"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "create_text_notes",
                "Create text notes: viewId (optional), text, point (mm in view coordinates), textTypeName/textTypeId (optional), optional hAlign=Left|Center|Right, vAlign=Top|Middle|Bottom, rotationDeg or rotationRad. Returns the note ids. For notes on a sheet specify the sheet viewId and the point in its coordinates.",
                ToolArgs.Schema(new JObject
                {
                    ["notes"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId; default active")),
                        P("text", Str("Note text")),
                        P("point", Point("Insertion point, mm")),
                        P("textTypeName", Str("Text type name")),
                        P("textTypeId", Int("Text type ElementId")),
                        P("hAlign", Enum("Horizontal alignment", "Left", "Center", "Right")),
                        P("vAlign", Enum("Vertical alignment", "Top", "Middle", "Bottom")),
                        P("rotationDeg", Num("Text rotation, degrees")),
                        P("rotationRad", Num("Text rotation, radians")),
                        P("keepRotatedTextReadable", Bool("Keep rotated text readable")),
                        P("leaders", Array(Object(new[]
                        {
                            P("end", Point("Leader end point, mm")),
                            P("elbow", Point("Leader elbow point, mm (optional)")),
                            P("type", Str("Leader type: straightLeft, straightRight, arcLeft, arcRight or a TextNoteLeaderTypes name")),
                        }, "end"), "Leaders to attach to the note")),
                    }, "text", "point"), "Notes"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "notes"));

            yield return GatewayWrite(g, "create_detail_lines",
                "Create detail lines or arcs in the view: points - 2 or more points in mm (segment or polyline), or exactly 3 points (start, middle, end) with arc=true; lineStyleName - line style name (optional); closed=true closes the polyline. Returns ids of created curves.",
                ToolArgs.Schema(new JObject
                {
                    ["lines"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId; default active")),
                        P("points", Points("Polyline points in mm (2+), or start/middle/end for arc=true")),
                        P("lineStyleName", Str("Line style name")),
                        P("closed", Bool("Close the contour (polyline)")),
                        P("arc", Bool("Create an arc through three points (start, middle, end)")),
                        P("fullCircle", Bool("Create a full circle in the view plane (requires center and radiusMm; points may be omitted)")),
                        P("center", Point("Circle center point, mm (fullCircle)")),
                        P("radiusMm", Num("Circle radius, mm (fullCircle)")),
                    }, "points"), "Lines"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "lines"));

            yield return GatewayWrite(g, "create_model_lines",
                "Create straight 3D model line segments in a view (model curves): lines [{viewId?, points - 2 or more points in mm (polyline), closed (optional), lineStyleName or lineStyleId (optional)}]. Each segment gets a sketch plane through the segment parallel to the view plane. Returns ids of created model curves.",
                ToolArgs.Schema(new JObject
                {
                    ["lines"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId; default active")),
                        P("points", Points("Polyline points in mm (2+)")),
                        P("lineStyleName", Str("Line style name")),
                        P("lineStyleId", Int("Line style GraphicsStyle ElementId")),
                        P("closed", Bool("Close the polyline")),
                    }, "points"), "Model line polylines"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "lines"));

            yield return GatewayWrite(g, "create_filled_region_types",
                "Create or update filled region types (duplicate of baseTypeName or a masking/solid base type): types [{name, baseTypeName (optional), foregroundPatternName, backgroundPatternName, foregroundColor [r,g,b], backgroundColor [r,g,b], lineWeight, isMasking}]. Returns ids, names and created flags.",
                ToolArgs.Schema(new JObject
                {
                    ["types"] = Array(Object(new[]
                    {
                        P("name", Str("Filled region type name")),
                        P("baseTypeName", Str("Optional base filled region type name to duplicate")),
                        P("foregroundPatternName", Str("Foreground fill pattern name")),
                        P("backgroundPatternName", Str("Background fill pattern name")),
                        P("foregroundColor", Array(Int("Channel 0-255"), "Foreground RGB color [r, g, b]")),
                        P("backgroundColor", Array(Int("Channel 0-255"), "Background RGB color [r, g, b]")),
                        P("lineWeight", Int("Line weight 1-16")),
                        P("isMasking", Bool("Masking region type")),
                    }, "name"), "Filled region types to create or update"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "types"));

            yield return GatewayWrite(g, "create_line_styles",
                "Create or update line styles (subcategories of the Lines category): styles [{name, color [r,g,b] (0-255, default black), weight 1-16 (default 1), linePatternName (optional, 'solid' for solid; a missing pattern can be created from linePattern {segments:[{type:Dash|Space|Dot, lengthMm}]})}]. Existing styles with the same name are updated. Returns ids, names and created flags.",
                ToolArgs.Schema(new JObject
                {
                    ["styles"] = Array(Object(new[]
                    {
                        P("name", Str("Line style name")),
                        P("color", Array(Int("Channel 0-255"), "RGB color [r, g, b]")),
                        P("weight", Int("Line weight 1-16")),
                        P("linePatternName", Str("Line pattern name or solid")),
                        P("linePattern", Object(new[]
                        {
                            P("segments", Array(Object(new[]
                            {
                                P("type", Enum("Segment type", "Dash", "Space", "Dot")),
                                P("lengthMm", Num("Segment length, mm")),
                            }, "type", "lengthMm"), "Segments of a line pattern to create when it is missing")),
                        })),
                    }, "name"), "Line styles to create or update"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "styles"));

            yield return GatewayWrite(g, "create_filled_regions",
                "Create filled regions in the view: points — a closed loop in mm, filledRegionTypeName — filled region type name (default first available), masking=true — masking region. Returns region ids.",
                ToolArgs.Schema(new JObject
                {
                    ["regions"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId; default active")),
                        P("points", Points("Closed loop in mm")),
                        P("filledRegionTypeName", Str("Filled region type name")),
                        P("masking", Bool("Masking region")),
                    }, "points"), "Regions"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "regions"));

            yield return GatewayWrite(g, "create_dimension_types",
                "Create or update dimension types (DimensionType/SpotDimensionType): types [{name, styleType (Linear, Angular, Radial, ArcLength, SpotElevation, SpotCoordinate, SpotSlope, Diameter; optional), baseTypeName/baseTypeId (optional; default a type of the same styleType), prefix, suffix, alternateUnits (None|Right|Below), alternateUnitsPrefix, alternateUnitsSuffix, unitsFormat/alternateUnitsFormat {useDefault, unitTypeId, symbolTypeId, roundingMethod (Nearest|Up|Down), useDigitGrouping, usePlusPrefix, suppressSpaces, suppressLeadingZeros, suppressTrailingZeros, accuracy}}]. Returns ids, names, style types and created flags.",
                ToolArgs.Schema(new JObject
                {
                    ["types"] = Array(Object(new[]
                    {
                        P("name", Str("Dimension type name")),
                        P("styleType", Enum("Dimension style type", "Linear", "Angular", "Radial", "ArcLength", "SpotElevation", "SpotCoordinate", "SpotSlope", "Diameter")),
                        P("baseTypeName", Str("Optional base dimension type name to duplicate")),
                        P("baseTypeId", Int("Optional base dimension type ElementId")),
                        P("prefix", Str("Dimension prefix")),
                        P("suffix", Str("Dimension suffix")),
                        P("alternateUnits", Enum("Alternate units display", "None", "Right", "Below")),
                        P("alternateUnitsPrefix", Str("Alternate units prefix")),
                        P("alternateUnitsSuffix", Str("Alternate units suffix")),
                        P("unitsFormat", Obj("Units format options: useDefault, unitTypeId, symbolTypeId, roundingMethod, useDigitGrouping, usePlusPrefix, suppressSpaces, suppressLeadingZeros, suppressTrailingZeros, accuracy")),
                        P("alternateUnitsFormat", Obj("Alternate units format options")),
                    }, "name"), "Dimension types to create or update"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "types"));

            yield return GatewayWrite(g, "create_dimensions",
                "Create dimensions in the view (viewId; default active). Element mode: elementIds - 2 or more elements, linePoint - point the dimension line passes through (mm; default offset from the midpoint), axis - optional dimension direction (x or y). Reference mode: references - array of stable reference strings (Reference.ConvertToStableRepresentation format); kind=linear uses line {origin, direction} (mm; unbounded line through origin); kind=angular uses arc {center, radiusMm, normal, xDir, startAngle, endAngle} and creates an AngularDimension; kind=spot uses one reference and origin/bend/end/refPt (mm), hasLeader, optional textPosition/leaderEndPosition, and creates a spot elevation. dimensionTypeId/dimensionTypeName selects the dimension or spot type. Returns dimension ids and warnings. If element references are unavailable, inspect geometry/references and use reference mode instead of dropping required dimensions.",
                ToolArgs.Schema(new JObject
                {
                    ["dimensions"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId; default active")),
                        P("kind", Enum("Dimension kind", "linear", "angular", "spot")),
                        P("references", Strs("Stable reference representation strings (Reference.ParseFromStableRepresentation)")),
                        P("line", Object(new[]
                        {
                            P("origin", Point("Point on the dimension line, mm")),
                            P("direction", Vector("Dimension line direction")),
                        }, "origin", "direction")),
                        P("arc", Object(new[]
                        {
                            P("center", Point("Arc center, mm")),
                            P("radiusMm", Num("Arc radius, mm")),
                            P("normal", Vector("Arc plane normal")),
                            P("xDir", Vector("Arc plane X direction")),
                            P("startAngle", Num("Start angle, radians")),
                            P("endAngle", Num("End angle, radians")),
                        }, "center", "radiusMm", "normal", "xDir", "startAngle", "endAngle")),
                        P("origin", Point("Spot evaluation point, mm")),
                        P("bend", Point("Spot leader bend point, mm")),
                        P("end", Point("Spot leader end point, mm")),
                        P("refPt", Point("Point on the reference, mm")),
                        P("hasLeader", Bool("Whether a spot dimension has a leader")),
                        P("textPosition", Point("Spot text position, mm")),
                        P("leaderEndPosition", Point("Spot leader end position, mm")),
                        P("elementIds", Ids("ElementId of elements to dimension (2+; element mode)")),
                        P("linePoint", Point("Point on the dimension line, mm (element mode)")),
                        P("dimensionTypeId", Int("Dimension type ElementId")),
                        P("dimensionTypeName", Str("Dimension type name")),
                        P("axis", Enum("Optional dimension direction in the view plane", "x", "y")),
                    }), "Dimensions"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "dimensions"));

            yield return GatewayWrite(g, "create_room_elevations",
                "Create room elevation views (interior elevations): for each room an elevation marker on the floor plan and North/West/South/East views (includeNorth/includeWest/includeSouth/includeEast, default all). roomIds — specific rooms (otherwise all placed rooms of level level or of the active/specified view viewId plan with scale scale, default 50). Returns ids and names of created views.",
                ToolArgs.Schema(new JObject
                {
                    ["roomIds"] = Ids("ElementId of rooms (from list_rooms)"),
                    ["level"] = Str("Level name or id to select rooms"),
                    ["viewId"] = Int("ElementId of the floor plan (ViewPlan) where the marker is placed"),
                    ["viewName"] = Str("Floor plan name"),
                    ["scale"] = Int("View scale 1:N (default 50)"),
                    ["includeNorth"] = Bool("Create the North view"),
                    ["includeWest"] = Bool("Create the West view"),
                    ["includeSouth"] = Bool("Create the South view"),
                    ["includeEast"] = Bool("Create the East view"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "manage_revisions",
                "Revisions, revision clouds and sheets: action=create - create a revision (description, issuedBy, issuedTo, date 'YYYY-MM-DD'); action=add_to_sheets - add revision revisionId to sheets sheetIds; action=remove_from_sheets - remove the revision from sheets (revisionId, sheetIds); action=create_clouds - create revision clouds clouds [{viewId, revisionId, curves:[{type:'line', start, end} | {type:'arc', start, mid, end}]}] (points in mm). Returns the revision id, created cloud ids and the outcome.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "add_to_sheets", "remove_from_sheets", "create_clouds"),
                    ["description"] = Str("Revision description"),
                    ["issuedBy"] = Str("Issued by"),
                    ["issuedTo"] = Str("Issued to"),
                    ["date"] = Str("Revision date, YYYY-MM-DD"),
                    ["revisionId"] = Int("Revision ElementId"),
                    ["sheetIds"] = Ids("Sheet ElementIds"),
                    ["clouds"] = Array(Object(new[]
                    {
                        P("viewId", Int("View ElementId")),
                        P("revisionId", Int("Revision ElementId")),
                        P("curves", Array(Object(new[]
                        {
                            P("type", Enum("Curve type", "line", "arc")),
                            P("start", Point("Start point, mm")),
                            P("mid", Point("Middle point of the arc, mm")),
                            P("end", Point("End point, mm")),
                        }, "type", "start", "end"), "Closed cloud outline curves")),
                    }, "viewId", "revisionId", "curves"), "Revision clouds to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "create_sheets",
                "Create sheets: number (unique number), name, titleBlockName or titleBlockTypeId — title block type (if omitted — the first available; titleBlockTypeId=-1 creates a sheet without a title block). Returns sheet ids.",
                ToolArgs.Schema(new JObject
                {
                    ["sheets"] = Array(Object(new[]
                    {
                        P("number", Str("Sheet number")),
                        P("name", Str("Sheet name")),
                        P("titleBlockName", Str("Title block type name or “Family: Type”")),
                        P("titleBlockTypeId", Int("ElementId of the title block type")),
                    }, "number", "name"), "Sheets to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "sheets"));

            yield return GatewayWrite(g, "update_sheets",
                "Change sheet number and/or name: sheets — an array of {sheetId, number?, name?}.",
                ToolArgs.Schema(new JObject
                {
                    ["sheets"] = Array(Object(new[]
                    {
                        P("sheetId", Int("Sheet ElementId")),
                        P("number", Str("New number")),
                        P("name", Str("New name")),
                    }, "sheetId"), "Sheets to update"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "sheets"));

            yield return GatewayWrite(g, "duplicate_sheets",
                "Duplicate sheets sheetIds: copies copies of each sheet, duplicateViews — duplicate placed views together with detailing (otherwise views are placed on the new sheet again), numberPrefix/numberSuffix — added to the sheet number (default “-1”, “-2” for multiple copies), viewNameSuffix — suffix for new view names. Returns ids of new sheets and their views.",
                ToolArgs.Schema(new JObject
                {
                    ["sheetIds"] = Ids("Sheet ElementIds"),
                    ["copies"] = Int("Number of copies of each sheet (default 1)"),
                    ["duplicateViews"] = Bool("Duplicate placed views (default true)"),
                    ["numberPrefix"] = Str("Prefix for new sheet numbers"),
                    ["numberSuffix"] = Str("Suffix for new sheet numbers"),
                    ["viewNameSuffix"] = Str("Suffix for new view names"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "sheetIds"));

            yield return GatewayWrite(g, "place_views_on_sheet",
                "Place views on sheets: placements — an array of {sheetId, viewId, point?}. point — viewport center in mm from the bottom-left corner of the sheet; if omitted, the tool finds a free spot in a grid on the sheet itself. Returns viewport ids. Verify with get_sheet_content and analyze_sheet_layout after placement; automatic placement can overlap or leave the sheet, so use explicit points or align_viewports when fidelity matters.",
                ToolArgs.Schema(new JObject
                {
                    ["placements"] = Array(Object(new[]
                    {
                        P("sheetId", Int("Sheet ElementId")),
                        P("viewId", Int("View ElementId")),
                        P("point", Point("Viewport center on the sheet, mm from the bottom-left corner (z not needed)")),
                    }, "sheetId", "viewId"), "View placements"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "placements"));

            yield return GatewayWrite(g, "place_schedules_on_sheet",
                "Place schedules on sheets: placements - an array of {sheetId, scheduleId or scheduleName, point?}. point - the top-left corner of the schedule on the sheet in mm from the bottom-left corner; if omitted, the schedule is placed automatically. Returns schedule instance ids. Verify with analyze_sheet_layout after placement; schedules grow downward from point and can extend past the sheet bottom.",
                ToolArgs.Schema(new JObject
                {
                    ["placements"] = Array(Object(new[]
                    {
                        P("sheetId", Int("Sheet ElementId")),
                        P("scheduleId", Int("Schedule ElementId")),
                        P("scheduleName", Str("Schedule name (instead of scheduleId)")),
                        P("point", Point("Top-left corner on the sheet, mm from the bottom-left corner")),
                    }, "sheetId"), "Schedule placements"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "placements"));

            yield return GatewayWrite(g, "move_sheet_items",
                "Move existing viewports or schedule instances on sheets to explicit sheet coordinates [x,y] in mm. itemId is a viewport id from get_sheet_content or a schedule instance id. The point is the viewport box center or schedule insertion point, respectively. Returns final positions; use analyze_sheet_layout after moving.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("itemId", Int("Viewport or schedule instance id")),
                        P("point", Point("Target sheet coordinates [x,y], mm")),
                    }, "itemId", "point"), "Sheet items to move"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "arrange_annotations",
                "Reduce overlaps of tags and adjustable dimension text with annotations, projected leaders and supported view geometry, including ducts, walls, model/detail lines and linked walls. Checks leader crossings with each other, labels and model geometry. Moves only tag heads and adjustable linear dimension text, never dimensions' references or witness lines; elementIds limits what may move. Clearances and movement limits are paper millimetres. Label bounds, attached leader ends and some model/linked graphics are approximate; review skipped geometry and remaining conflicts on the drawing.",
                ToolArgs.Schema(new JObject
                {
                    ["viewId"] = Int("View id; defaults to active view"),
                    ["elementIds"] = Ids("Optional tag/dimension ids to move; all others are fixed obstacles"),
                    ["moveTags"] = Bool("Move eligible tag heads (default true)"),
                    ["moveDimensions"] = Bool("Move adjustable dimension text (default true)"),
                    ["addLeaders"] = Bool("Add a leader when moving a tag that has none (default true)"),
                    ["clearanceMm"] = Num("Clearance on paper in mm (default 1)"),
                    ["maxMoveMm"] = Num("Maximum text movement on paper in mm (default 30)"),
                    ["dryRun"] = Bool("Show planned moves and remaining overlaps without changing the model"),
                }));

            yield return GatewayRead(g, "get_plan_view_range",
                "Read the top, cut, bottom and view depth planes of a plan view, including reference level ids and offsets in mm. Inspect before changing the view range.",
                ToolArgs.Schema(new JObject { ["viewId"] = Int("Plan view id; default active"), ["viewName"] = Str("Plan view name") }));

            yield return GatewayWrite(g, "align_viewports",
                "Align viewports on sheet sheetId relative to source viewport sourceViewportId: align=left|right|top|bottom|centerHorizontal|centerVertical|center — align targetViewportIds by the corresponding coordinate or center of the source.",
                ToolArgs.Schema(new JObject
                {
                    ["sheetId"] = Int("Sheet ElementId"),
                    ["sourceViewportId"] = Int("ElementId of the source viewport"),
                    ["targetViewportIds"] = Ids("ElementId of viewports to align"),
                    ["align"] = Enum("How to align", "left", "right", "top", "bottom", "centerHorizontal", "centerVertical", "center"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "sheetId", "sourceViewportId", "targetViewportIds", "align"));

            yield return ReadTool(g, "list_schedulable_fields",
                "Fields available for a schedule of category category (for create_schedule): field name, field type, units. Returns a set sN. First call this tool, then create_schedule with the required field names.",
                ToolArgs.Schema(new JObject
                {
                    ["category"] = Str("Category: OST_Doors, Doors, “Doors”, etc."),
                }, "category"),
                (args, ct) => ReadFromGateway("list_schedulable_fields", args, ct));

            yield return GatewayWrite(g, "create_schedule",
                "Create a schedule: name, category (BuiltInCategory name or numeric id; omit or 'multi' for multi-category; Areas uses areaScheme/areaSchemeId), scheduleType=regular|materialTakeoff|key|viewList|sheetList|keynoteLegend|noteBlock, fields — field names from list_schedulable_fields or field spec objects (name, paramId, fieldType, columnHeading, hidden, displayType, align, headingOrient, sheetWidthMm, gridWidthMm, totalByAssembly, multiDisp, multiCustom, fmt, combined:[{paramId, paramName, categoryId, separator, prefix, suffix}]), filters — [{field, fieldType, fieldOccurrence, op/filterType, valKind, value}], sort — [{field, fieldType, fieldOccurrence, sortOrder, descending, showHeader, showBlankLine, showFooter, showFooterTitle, showFooterCount}]. Optional keyParameter (key schedules), asTemplate/templateName (create a schedule template and delete the source schedule), lenient (skip unavailable fields/filters instead of failing), itemized, showTitle, showHeaders, showGridLines, showGrandTotal, showGrandTotalTitle, showGrandTotalCount, grandTotalTitle, includeLinks, striped, stripedOnSheets, imageRowHeightMm, titleTextType/headerTextType/bodyTextType. Calculated (Formula/Percentage) fields cannot be created through the Revit API. Pass itemized and hidden fields explicitly when matching a source schedule (Revit defaults to itemized every instance); verify with get_schedule_definition and get_schedule_data. Returns the schedule id and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["name"] = Str("Schedule name"),
                    ["category"] = Str("Category: OST_Doors, Doors, “Doors”, numeric category id, or 'multi' for multi-category"),
                    ["scheduleType"] = Enum("Schedule type", "regular", "materialTakeoff", "key", "viewList", "sheetList", "keynoteLegend", "noteBlock"),
                    ["keyParameter"] = Str("Key schedule parameter name (scheduleType=key)"),
                    ["noteBlockFamilyName"] = Str("Loaded note block family name (scheduleType=noteBlock)"),
                    ["noteBlockFamilyId"] = Int("Loaded note block family ElementId (scheduleType=noteBlock)"),
                    ["areaScheme"] = Str("Area scheme name (Areas category)"),
                    ["areaSchemeId"] = Int("Area scheme ElementId (Areas category)"),
                    ["lenient"] = Bool("Skip unavailable fields/filters/sort fields instead of failing"),
                    ["asTemplate"] = Bool("Create a view template from the configured schedule and delete the source schedule"),
                    ["templateName"] = Str("Template name when asTemplate=true (default: schedule name)"),
                    ["fields"] = Array(new JObject { ["type"] = "object", ["description"] = "Field name or field spec object {name, paramId, fieldType, columnHeading, hidden, displayType, align, headingOrient, sheetWidthMm, gridWidthMm, totalByAssembly, multiDisp, multiCustom, fmt, combined}" }, "Field specs from list_schedulable_fields"),
                    ["filters"] = Array(Object(new[]
                    {
                        P("field", Str("Field name")),
                        P("fieldType", Str("Schedule field type (optional disambiguator)")),
                        P("fieldOccurrence", Int("Occurrence index among same-name fields (default 0)")),
                        P("op", Str("Condition: equals, not_equals, contains, not_contains, starts_with, ends_with, gt, gte, lt, lte, has_value, no_value, has_parameter or ScheduleFilterType name")),
                        P("filterType", Str("ScheduleFilterType name (alternative to op)")),
                        P("valKind", Enum("Filter value kind", "string", "int", "double", "elemId", "null")),
                        P("value", new JObject { ["description"] = "Filter value" }),
                    }, "field"), "Schedule filters"),
                    ["sort"] = Array(Object(new[]
                    {
                        P("field", Str("Field name")),
                        P("fieldType", Str("Schedule field type (optional disambiguator)")),
                        P("fieldOccurrence", Int("Occurrence index among same-name fields (default 0)")),
                        P("sortOrder", Enum("Sort order", "Ascending", "Descending")),
                        P("descending", Bool("Descending")),
                        P("showHeader", Bool("Show group header")),
                        P("showBlankLine", Bool("Show blank line")),
                        P("showFooter", Bool("Show footer")),
                        P("showFooterTitle", Bool("Show footer title")),
                        P("showFooterCount", Bool("Show footer count")),
                    }, "field"), "Sorting and grouping"),
                    ["itemized"] = Bool("Itemize every instance"),
                    ["showTitle"] = Bool("Show schedule title"),
                    ["showHeaders"] = Bool("Show column headers"),
                    ["showGridLines"] = Bool("Show schedule grid lines"),
                    ["showGrandTotal"] = Bool("Show grand total row"),
                    ["showGrandTotalTitle"] = Bool("Show grand total title"),
                    ["showGrandTotalCount"] = Bool("Show grand total count"),
                    ["grandTotalTitle"] = Str("Grand total title"),
                    ["includeLinks"] = Bool("Include elements from linked models"),
                    ["striped"] = Bool("Striped rows"),
                    ["stripedOnSheets"] = Bool("Use striped rows on sheets"),
                    ["imageRowHeightMm"] = Num("Image row height, mm"),
                    ["titleTextType"] = Str("Title text type name"),
                    ["headerTextType"] = Str("Header text type name"),
                    ["bodyTextType"] = Str("Body text type name"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "name"));

            yield return GatewayWrite(g, "modify_schedule",
                "Modify a schedule (scheduleId or scheduleName): add fields addFields, filters addFilters [{field, op, value}], sorting/grouping addSort [{field, descending, group, header, footer}], clear filters clearFilters=true and/or sorting clearSort=true. Formatting: columnWidths - column widths from left to right in mm; showGridLines - show schedule grid lines; bodyTextStyle/headerTextStyle/titleTextStyle - names of text types (TextNoteType) used for schedule body, headers and title.",
                ToolArgs.Schema(new JObject
                {
                    ["scheduleId"] = Int("Schedule ElementId"),
                    ["scheduleName"] = Str("Schedule name or part of it"),
                    ["addFields"] = Strs("Names of fields to add"),
                    ["addFilters"] = Array(Object(new[]
                    {
                        P("field", Str("Field name")),
                        P("op", Enum("Condition", "equals", "not_equals", "contains", "not_contains", "gt", "gte", "lt", "lte", "has_value", "no_value")),
                        P("value", Str("Value")),
                    }, "field", "op"), "Filters to add"),
                    ["addSort"] = Array(Object(new[]
                    {
                        P("field", Str("Field name")),
                        P("descending", Bool("Descending")),
                        P("group", Bool("Group")),
                        P("header", Str("Group header")),
                        P("footer", Str("Group footer")),
                    }, "field"), "Sorting to add"),
                    ["clearFilters"] = Bool("Clear all filters"),
                    ["clearSort"] = Bool("Clear sorting and grouping"),
                    ["columnWidths"] = Array(Num("Column width, mm"), "Optional column widths from left to right, mm"),
                    ["showGridLines"] = Bool("Show schedule grid lines"),
                    ["bodyTextStyle"] = Str("Text type name for schedule body text (for example 2.5 mm Arial)"),
                    ["headerTextStyle"] = Str("Text type name for schedule column headers"),
                    ["titleTextStyle"] = Str("Text type name for the schedule title"),
                    ["itemize"] = Bool("Itemize every instance (false groups identical rows and makes Count meaningful)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "duplicate_schedule",
                "Duplicate a schedule (scheduleId or scheduleName) under new name newName. Returns the new schedule id.",
                ToolArgs.Schema(new JObject
                {
                    ["scheduleId"] = Int("Schedule ElementId"),
                    ["scheduleName"] = Str("Schedule name or part of it"),
                    ["newName"] = Str("New schedule name"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "newName"));

            yield return GatewayWrite(g, "delete_schedule",
                "Delete a schedule (scheduleId or scheduleName). Always confirmed with a card; dryRun shows what will be deleted.",
                ToolArgs.Schema(new JObject
                {
                    ["scheduleId"] = Int("Schedule ElementId"),
                    ["scheduleName"] = Str("Schedule name or part of it"),
                    ["dryRun"] = Bool("Show what will be deleted without changing the model"),
                }));
        }
    }
}
