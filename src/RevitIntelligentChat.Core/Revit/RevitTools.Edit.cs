using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using static RevitIntelligentChat.Core.Revit.RevitSchema;

namespace RevitIntelligentChat.Core.Revit
{
    public sealed partial class RevitTools
    {
        private IEnumerable<ToolEntry> EditEntries()
        {
            const string g = RevitToolGroups.Edit;

            yield return GatewayRead(g, "list_paintable_faces",
                "Inspect direct solid faces of an element and return stable face references, area, planar normal and existing painted material. Geometry instances are omitted and reported. Use returned references with paint_faces; references can change when geometry changes.",
                ToolArgs.Schema(new JObject { ["elementId"] = Int("ElementId to inspect") }, "elementId"));

            yield return GatewayWrite(g, "paint_faces",
                "Paint or remove paint on explicit face references returned by list_paintable_faces. action=paint requires materialId or materialName; action=remove removes existing paint. This changes actual face materials, not view graphics. Use dryRun to inspect the plan.",
                ToolArgs.Schema(new JObject
                {
                    ["elementId"] = Int("Owner element id"),
                    ["faceReferences"] = Strs("Stable face references from list_paintable_faces"),
                    ["action"] = Enum("Operation", "paint", "remove"),
                    ["materialId"] = Int("Material id for paint"),
                    ["materialName"] = Str("Material name for paint"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "elementId", "faceReferences", "action"));

            yield return GatewayWrite(g, "set_parameters",
                "Write parameter values on elements (instances or types) in one transaction with a confirmation card. The parameter is searched by name, BuiltInParameter (e.g. ALL_MODEL_MARK) or shared parameter GUID; the parameter type is detected automatically (instance or type). The value is in Revit project display units (number or string) unless raw=true on the item: then value is the exact Revit storage value (internal units for Double, e.g. feet/radians; integer as is), which is useful for copying values between models. clear=true clears the value. After writing, values are read back; the answer contains applied items and errors. Accepts items or a set sN with columns elementId (id), parameter, value (and clear).",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("elementId", Int("ElementId of the element or type")),
                        P("parameter", Str("Parameter name, BuiltInParameter or shared parameter GUID")),
                        P("value", new JObject { ["description"] = "New value (string, number, true/false); do not specify together with clear" }),
                        P("clear", Bool("Clear the parameter value")),
                        P("raw", Bool("Treat value as the raw Revit storage value (internal units for Double: feet/radians/etc.) without display-unit conversion")),
                    }, "elementId", "parameter"), "List of changes"),
                    ["set"] = Str("Id of a set sN with columns elementId, parameter, value (alternative to items)"),
                    ["parameter"] = Str("Common parameter for all rows of the set sN (if the set has no parameter column)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "modify_parameters",
                "Modify one parameter in bulk on elements found by filter (categories, family, type, level, parameter filters) or by elementIds list / set set. operation: set — assign value; prefix/suffix — add a string to the value; find_replace — replace substring find with replace; clear — clear. Shows the element count and before/after examples; dryRun — without changing. One transaction, confirmation card, read-back verification.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["categories"] = Strs("Categories to select"),
                    ["family"] = Str("Family to select"),
                    ["type"] = Str("Type to select"),
                    ["level"] = Str("Level to select"),
                    ["filters"] = Obj("Parameter filters, same as in query_elements"),
                    ["parameter"] = Str("Parameter name, BuiltInParameter or GUID"),
                    ["operation"] = Enum("Operation", "set", "prefix", "suffix", "find_replace", "clear"),
                    ["value"] = Str("Value for set, prefix or suffix"),
                    ["find"] = Str("Substring to replace for find_replace"),
                    ["replace"] = Str("Replacement for find_replace"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "parameter", "operation"));

            yield return GatewayWrite(g, "transform_elements",
                "Transform elements with one operation and one confirmation card. action: move (offset in mm); rotate (angle in degrees around axis axis x|y|z or line axisStart–axisEnd, center center); copy (copies with offset and/or on view targetViewId); mirror (plane planeOrigin + planeNormal; mirrorCopies=true — create mirrored copies); array (linear copies: count copies with step offset); pin/unpin. elementIds list or set set.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["action"] = Enum("Operation", "move", "rotate", "copy", "mirror", "array", "pin", "unpin"),
                    ["offset"] = Vector("Offset (move, copy) or step (array), mm"),
                    ["angle"] = Num("Rotation angle in degrees (rotate)"),
                    ["axis"] = Enum("Rotation axis (rotate)", "x", "y", "z"),
                    ["center"] = Point("Rotation center (rotate), mm; default bounding box center of the elements"),
                    ["axisStart"] = Point("Start of a custom rotation axis (rotate), mm"),
                    ["axisEnd"] = Point("End of a custom rotation axis (rotate), mm"),
                    ["targetViewId"] = Int("Target view for copy"),
                    ["planeOrigin"] = Point("Mirror plane point (mirror), mm"),
                    ["planeNormal"] = Vector("Mirror plane normal (mirror), mm"),
                    ["mirrorCopies"] = Bool("For mirror: create copies while keeping the original elements"),
                    ["count"] = Int("For array: number of copies (not counting the originals)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "delete_elements",
                "Delete elements from the model. Always confirmed with a card, even in “No confirmations” mode. Shows the element count, their categories and warnings about dependent elements. elementIds list or set set; dryRun — only show what will be deleted.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["dryRun"] = Bool("Show what will be deleted without changing the model"),
                }));

            yield return GatewayWrite(g, "change_element_type",
                "Change the type of elements to another type of the same class (typeId from list_families or typeName “Family: Type” / type name). Incompatible elements are skipped with a reason. elementIds list or set set.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["typeId"] = Int("ElementId of the target type"),
                    ["typeName"] = Str("Type name or “Family: Type”"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "create_levels",
                "Create levels: name, elevation (mm from project zero), isBuildingStory, createPlanView (create a floor plan), createCeilingPlan. Returns ids of created levels and views.",
                ToolArgs.Schema(new JObject
                {
                    ["levels"] = Array(Object(new[]
                    {
                        P("name", Str("Level name")),
                        P("elevation", Num("Elevation in mm from project zero")),
                        P("isBuildingStory", Bool("Treat as a building story (default true)")),
                        P("createPlanView", Bool("Create a floor plan (default true)")),
                        P("createCeilingPlan", Bool("Create a ceiling plan (default false)")),
                    }, "name", "elevation"), "Levels to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "levels"));

            yield return GatewayWrite(g, "create_grids",
                "Create grids from segments on a plan: name, start and end in mm (z is the elevation), optional xExtentMin/xExtentMax/yExtentMin/yExtentMax for 3D extents. The name is not changed if a grid with that name already exists.",
                ToolArgs.Schema(new JObject
                {
                    ["grids"] = Array(Object(new[]
                    {
                        P("name", Str("Grid name")),
                        P("start", Point("Start of the grid, mm")),
                        P("end", Point("End of the grid, mm")),
                    }, "start", "end"), "Grids to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "grids"));

            yield return GatewayWrite(g, "create_walls",
                "Create walls from segments: start and end in mm, typeName (“Family: Type” or type name) or typeId (if omitted — the first available wall type), level (name or id; default level with elevation 0), height mm (default 3000), baseOffset mm, structural, flip.",
                ToolArgs.Schema(new JObject
                {
                    ["walls"] = Array(Object(new[]
                    {
                        P("start", Point("Start of the wall, mm")),
                        P("end", Point("End of the wall, mm")),
                        P("typeName", Str("Wall type name or “Family: Type”")),
                        P("typeId", Int("ElementId of the wall type")),
                        P("level", Str("Level name or id")),
                        P("height", Num("Wall height, mm (default 3000)")),
                        P("baseOffset", Num("Offset from the level, mm (default 0)")),
                        P("structural", Bool("Structural wall")),
                        P("flip", Bool("Flip the wall")),
                        P("join", Bool("Allow automatic joins at wall ends (default true)")),
                    }, "start", "end"), "Walls to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "walls"));

            yield return GatewayWrite(g, "set_wall_joins",
                "Control automatic wall end joins: action=disallow|allow, elementIds - wall ids, ends - optional end indices 0 and/or 1 (default both ends). Non-numeric or invalid end indices are rejected; non-wall element ids are reported in skipped. dryRun shows the plan without changing the model.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "disallow", "allow"),
                    ["elementIds"] = Ids("Wall ElementId"),
                    ["ends"] = Array(Int("End index 0 or 1; omit for both ends"), "Ends"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action", "elementIds"));

            yield return GatewayWrite(g, "rebuild_curtain_grids",
                "Rebuild curtain grids of curtain walls explicitly: items array of {wallId, clearExisting?: bool (default true), panelTypeName?: string, panelTypeId?: int, gridLines: [{u: bool (true = U horizontal, false = V vertical), point: [x,y,z] on the grid line in model mm, altPoints?: [[x,y,z], ...] alternative points tried if point fails, skippedSegments?: [{a, b}]}]}. Deletes existing grid lines when clearExisting and recreates every line with CurtainGrid.AddGridLine; optional skipped segments are removed and the panel type is applied. Returns per-wall created/removed counts and problems. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("wallId", Int("ElementId of a curtain wall")),
                        P("clearExisting", Bool("Remove existing grid lines before rebuilding (default true)")),
                        P("panelTypeName", Str("Curtain panel type name to apply (optional)")),
                        P("panelTypeId", Int("ElementId of the curtain panel type to apply (optional)")),
                        P("gridLines", Array(Object(new[]
                        {
                            P("u", Bool("true for U (horizontal) grid line, false for V (vertical) grid line")),
                            P("point", Point("A point on the grid line in model coordinates, mm")),
                            P("altPoints", Array(Point("Alternative point on the grid line, tried if point fails"), "Alternative points on the same grid line")),
                            P("skippedSegments", Array(Object(new[]
                            {
                                P("a", Point("Segment start, mm")),
                                P("b", Point("Segment end, mm")),
                            }, "a", "b"), "Segments to remove from this grid line")),
                        }, "u", "point"), "Grid lines to create")),
                    }, "wallId"), "Curtain walls to rebuild"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "rebuild_roof_curtain_grids",
                "Rebuild curtain grids of a footprint roof (Sloped Glazing) explicitly from target data: items array of {roofId, grids: [{gridLines: [{u: bool, point: [x,y,z] model mm, altPoints?: [[x,y,z], ...], skippedSegments?: [{a, b}]}]}]}. Grids are matched by CurtainGrids enumeration order; existing U/V grid lines of each grid are deleted and replaced with CurtainGrid.AddGridLine; optional skipped segments are removed when possible. Returns per-roof created/removed counts and problems. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("roofId", Int("ElementId of a FootPrintRoof with curtain grids")),
                        P("grids", Array(Object(new[]
                        {
                            P("gridLines", Array(Object(new[]
                            {
                                P("u", Bool("true for U (horizontal) grid line, false for V (vertical) grid line")),
                                P("point", Point("A point on the grid line in model coordinates, mm")),
                                P("altPoints", Array(Point("Alternative point on the grid line, tried if point fails"), "Alternative points on the same grid line")),
                                P("skippedSegments", Array(Object(new[]
                                {
                                    P("a", Point("Segment start, mm")),
                                    P("b", Point("Segment end, mm")),
                                }, "a", "b"), "Segments to remove from the created grid line")),
                            }, "u", "point"), "Grid lines to create on this roof curtain grid")),
                        }, "gridLines"), "Target CurtainGrids in roof.CurtainGrids order")),
                    }, "roofId"), "Roofs to rebuild"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "create_floors",
                "Create floors from a closed loop points (mm) on level level (name or id): points (single loop) or loops (array of closed loops; first loop is the outer boundary and the rest are openings) — all in mm, typeName or typeId of the floor type (default first available), offset mm (default 0), structural. Loops are closed automatically.",
                ToolArgs.Schema(new JObject
                {
                    ["floors"] = Array(Object(new[]
                    {
                        P("points", Points("Closed floor loop, mm (when loops is not specified)")),
                        P("loops", Array(Points("Closed loop points, mm"), "Closed loops: first is outer boundary, others are openings")),
                        P("level", Str("Level name or id")),
                        P("typeName", Str("Floor type name or «Family: Type»")),
                        P("typeId", Int("ElementId of the floor type")),
                        P("offset", Num("Offset from the level, mm (default 0)")),
                        P("structural", Bool("Structural floor")),
                    }, "level"), "Floors to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "floors"));

            yield return GatewayWrite(g, "create_roofs",
                "Create roofs in one call. kind=footprint (default): footprint roofs from closed loops points (mm) on level level (name or id): points (single loop) or loops (array of closed loops; first loop is outer boundary and the rest are openings), typeName or typeId of the roof type (default first available), slopeAngle in degrees (optional; defines sloped roof planes if set), slopeEdges=all|longest|shortest (which footprint edges define slope; default all - hip roof), edgeSlopes (optional per-edge slope definitions array of {a: {x,y}, b: {x,y}, definesSlope?: bool (default true), slopeAngle?: number degrees}; edges are matched to footprint curves by XY endpoints and replace slopeAngle/slopeEdges), overhang mm (optional offset outward from the footprint curves), baseOffset mm (optional Roof Base Offset From Level). kind=extrusion: extrusion roofs from an OPEN vertical-plane profile profile (3D points in model mm forming a contiguous open polyline in a vertical plane, plane normal horizontal; do not repeat the first point or pass the closed cross-section loop — pass the top profile chain such as eave → ridge → eave; the plane is fitted from the points or specified as plane {origin, xAxis, yAxis}, at least three non-collinear points unless plane is specified) extruded along the reference plane normal from extrusionStart to extrusionEnd mm (defaults 0 and required extrusionEnd; normal = xAxis × yAxis where xAxis is horizontal in the profile plane and yAxis points up; the reference plane is built from the plane), typeName/typeId RoofType (for extrusion use a sloped glazing or roof type valid for extrusions), level (name or id). Returns ids of created roofs, kinds, extrusion plane info and warnings/problems. Inspect roofs with query_elements/get_geometry to verify kind and bounds.",
                ToolArgs.Schema(new JObject
                {
                    ["roofs"] = Array(Object(new[]
                    {
                        P("kind", Enum("Roof kind", "footprint", "extrusion")),
                        P("points", Points("Closed footprint loop points or extrusion profile 3D points in mm (extrusion profile is an open polyline in a vertical plane)")),
                        P("profile", Points("Extrusion roof profile 3D open polyline points in model mm in a vertical plane (alternative to points for kind=extrusion; do not close)")),
                        P("loops", Array(Points("Closed loop points, mm"), "Closed loops: first loop is outer boundary, others are openings (footprint only)")),
                        P("plane", Object(new[]
                        {
                            P("origin", Point("Origin on the profile plane, mm")),
                            P("xAxis", Vector("Horizontal axis in the profile plane (unit direction)")),
                            P("yAxis", Vector("Up axis in the profile plane (default 0,0,1)")),
                        }, "origin", "xAxis", "yAxis")),
                        P("extrusionStart", Num("Extrusion start offset along the reference plane normal, mm (default 0)")),
                        P("extrusionEnd", Num("Extrusion end offset along the reference plane normal, mm (required for kind=extrusion)")),
                        P("level", Str("Level name or id")),
                        P("typeName", Str("Roof type name or Family: Type")),
                        P("typeId", Int("ElementId of the roof type")),
                        P("slopeAngle", Num("Roof slope angle in degrees (footprint; optional, default roof type slope)")),
                        P("slopeEdges", Enum("Edges that define the slope (footprint)", "all", "longest", "shortest")),
                        P("edgeSlopes", Array(Object(new[]
                        {
                            P("a", Point("Footprint edge start point, mm")),
                            P("b", Point("Footprint edge end point, mm")),
                            P("definesSlope", Bool("Whether this footprint edge defines the roof slope (default true)")),
                            P("slopeAngle", Num("Slope angle in degrees for this edge (used when definesSlope is true)")),
                        }, "a", "b"), "Per-edge slope definitions matched to footprint edges by XY endpoints (footprint)")),
                        P("overhang", Num("Roof footprint offset outward, mm (footprint, optional)")),
                        P("baseOffset", Num("Roof Base Offset From Level, mm (footprint, optional)")),
                    }, "level"), "Roofs to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "roofs"));

            yield return GatewayWrite(g, "create_ceilings",
                "Create ceilings from a closed loop points (mm) on level level (name or id): points (single loop) or loops (array of closed loops; first loop is the outer boundary and the rest are openings) — all in mm, typeName or typeId of the ceiling type (default first available), offset mm (default 0). Loops are closed automatically.",
                ToolArgs.Schema(new JObject
                {
                    ["ceilings"] = Array(Object(new[]
                    {
                        P("points", Points("Closed ceiling loop, mm (when loops is not specified)")),
                        P("loops", Array(Points("Closed loop points, mm"), "Closed loops: first is outer boundary, others are openings")),
                        P("level", Str("Level name or id")),
                        P("typeName", Str("Ceiling type name or «Family: Type»")),
                        P("typeId", Int("ElementId of the ceiling type")),
                        P("offset", Num("Offset from the level, mm (default 0)")),
                    }, "level"), "Ceilings to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "ceilings"));

            yield return GatewayWrite(g, "create_rooms",
                "Create rooms on level level at point point (x, y in mm inside a closed wall loop on the plan; z is ignored). name is the room base name parameter (Revit displays Name + Number via Room.Name; list_rooms returns the combined display name), number is the room number; both can be set immediately. Returns for every room the id, placed flag, area, perimeter, boundary loop count/closed flag and problems for unplaced rooms; unplaced rooms must be fixed (add missing boundary/room separation lines and recreate with repair_rooms) before tagging/area schedules.",
                ToolArgs.Schema(new JObject
                {
                    ["rooms"] = Array(Object(new[]
                    {
                        P("level", Str("Level name or id")),
                        P("point", Point("Point inside the future room, mm")),
                        P("name", Str("Room name (optional)")),
                        P("number", Str("Room number (optional)")),
                    }, "level", "point"), "Rooms to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "rooms"));

            yield return GatewayWrite(g, "create_family_instances",
                "Place family instances. mode=point - point {x,y,z} in mm in model coordinates (z is the absolute elevation; level elevation is accounted for automatically). Orientation: rotation in degrees around the vertical axis, or full 3D orientation via orthonormal basisX/basisY/basisZ unit vectors (WorkPlaneBased families are then placed on a generated oriented reference plane). mode=line - segment start-end in mm for line-based families. For hosted families (doors and windows on walls, wall-based fixtures) specify hostId of the host element (wall) together with point on the wall. typeName (Family: Type or type name) or typeId from list_families, level (name or id). Returns ids of created instances.",
                ToolArgs.Schema(new JObject
                {
                    ["instances"] = Array(Object(new[]
                    {
                        P("typeName", Str("Type name or Family: Type")),
                        P("typeId", Int("ElementId of the type")),
                        P("level", Str("Level name or id")),
                        P("viewId", Int("View ElementId for view-based and curve-based detail families (annotations, detail components)")),
                        P("viewName", Str("View name for view-based and curve-based detail families")),
                        P("hostId", Int("ElementId of the host element for hosted families (for example a wall for doors and windows)")),
                        P("mode", Enum("Placement mode", "point", "line")),
                        P("point", Point("Placement point for point, mm (absolute model coordinates)")),
                        P("start", Point("Start for line, mm (curve-based detail components)")),
                        P("end", Point("End for line, mm (curve-based detail components)")),
                        P("rotation", Num("Rotation around the view normal (plan/view axis) in degrees for point placement; around vertical axis for model families")),
                        P("facingFlipped", Bool("Flip the family instance facing after creation (view-based/detail components)")),
                        P("handFlipped", Bool("Flip the family instance hand after creation (view-based/detail components)")),
                        P("basisX", Vector("Target local X axis unit vector for full 3D orientation (requires basisY and basisZ)")),
                        P("basisY", Vector("Target local Y axis unit vector for full 3D orientation")),
                        P("basisZ", Vector("Target local Z axis unit vector for full 3D orientation")),
                        P("reference", Str("Optional client reference returned with the created instance in createdRefs")),
                        P("parameters", Array(Object(new[]
                        {
                            P("name", Str("Parameter name")),
                            P("value", Str("Raw parameter value in Revit internal units")),
                            P("builtInParameter", Str("Optional BuiltInParameter name")),
                            P("guid", Str("Optional shared parameter GUID")),
                        }, "name", "value"), "Instance parameters applied immediately after creation in the same transaction (for example opening dimensions)")),
                    }, "level"), "Instances to place"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "instances"));

            yield return GatewayWrite(g, "align_mep_geometry",
                "Align MEP family instances and pipes to exact target geometry in one transaction. instances: [{elementId, origin, basisX, basisY, basisZ, mirrorCopy?}] with target origin in mm and unit target local axes; pipes: [{elementId, start, end}] with target endpoints in mm. Temporarily disconnects inter-element MEP connections involving the affected elements (pipe insulation links stay attached), moves/rotates normal family instances, replaces mirrorCopy instances with two mirror copies when a direct 3D rotation is rejected or unwanted (returns oldId -> newId), sets pipe location curves, regenerates, then reconnects the recorded connector pairs by id with a nearest-open-connector fallback within 2 mm. Returns aligned counts, replacements and connection restore details.",
                ToolArgs.Schema(new JObject
                {
                    ["instances"] = Array(Object(new[]
                    {
                        P("elementId", Int("FamilyInstance ElementId")),
                        P("origin", Point("Target transform origin, mm")),
                        P("basisX", Vector("Target local X axis unit vector")),
                        P("basisY", Vector("Target local Y axis unit vector")),
                        P("basisZ", Vector("Target local Z axis unit vector")),
                        P("mirrorCopy", Bool("Replace with two mirror copies to apply the rotation (for instances Revit cannot rotate directly)")),
                    }, "elementId", "origin", "basisX", "basisY", "basisZ"), "Family instances to align"),
                    ["pipes"] = Array(Object(new[]
                    {
                        P("elementId", Int("Pipe ElementId")),
                        P("start", Point("Target pipe start point, mm")),
                        P("end", Point("Target pipe end point, mm")),
                    }, "elementId", "start", "end"), "Pipes to align"),
                    ["preserveConnections"] = Bool("When true, do not disconnect/reconnect existing MEP connections and temporarily pin connected host trunk pipes while transforming instances so the connected pipe network is not dragged; sets pipe curves while leaving connected takeoff taps and branch connections attached (not allowed with mirrorCopy)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "assign_piping_system_members",
                "Assign Mechanical Equipment / Plumbing Fixture connectors to PipingSystem objects (partial membership restoration) using Document.Create.NewPipingSystem: groups [{name, systemType?, connectors:[{elementId, connectorId}]}]. For each group resolves the target PipingSystemType from systemType (or the existing same-named system), validates every connector belongs to Mechanical Equipment or a Plumbing Fixture, collects the consistent Connector PipeSystemType (an UndefinedSystemType is resolved from the target type classification) and rejects targets whose classification differs from the connector PipeSystemType. Creates a temporary base fixture and the system, first by passing all group connectors to NewPipingSystem and, if Revit rejects the batch (connected pipe networks cause Some of the input connectors have been used), by creating from the first connector and attaching the rest through PipingSystem.Add connector by connector (connectors already belonging to the new system are skipped). Clears BaseEquipmentConnector, deletes the temporary base element, verifies exact system.Elements membership, retypes with ChangeTypeId, deletes old same-named PipingSystem elements, renames the new system to name and verifies again. Each group is an isolated transaction. Returns per-group creation mode, system id/type/classification, element counts, missing/extra elements, old ids, BaseEquipmentConnectorCleared flag, member system-name parameters and problems. Pipes, fittings and physical connections are not modified.",
                ToolArgs.Schema(new JObject
                {
                    ["groups"] = Array(Object(new[]
                    {
                        P("name", Str("Target PipingSystem name")),
                        P("systemType", Str("Optional PipingSystemType name; resolved from the existing same-named system when omitted")),
                        P("connectors", Array(Object(new[]
                        {
                            P("elementId", Int("Mechanical Equipment or Plumbing Fixture ElementId")),
                            P("connectorId", Int("Piping connector id on that element")),
                        }, "elementId", "connectorId"), "Connector refs belonging to the system")),
                    }, "name", "connectors"), "System membership groups"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "assign_piping_system_networks",
                "Restore real PipingSystem network membership for pipe/fitting/accessory networks without Mechanical Equipment / Plumbing Fixture terminals: systems [{name, systemType?, elementIds?, connectors?:[{elementId, connectorId}]}]. For each system resolves the target PipingSystemType, validates members and rejects member connectors already owned by a foreign PipingSystem. Detects physical piping boundary connections from requested members to elements outside the group and skips components that touch such boundaries (a group where every component is boundary-blocked is reported as a problem) so mixed legacy boundary networks are never merged by reconnecting systems. Derives connector-level physical components (treating Mechanical Equipment and Plumbing Fixtures as terminal ports): for a single boundary-free component one aligned temporary WorkPlaneBased fixture is connected to an open connector (temporarily breaking and restoring one internal connection when the component has no open connector); multiple boundary-free components are temporarily linked into one physical network via Connector.ConnectTo between compatible open connector slots (opposite flow/direction preferred) and seeded by one aligned fixture. Creates the system via Document.Create.NewPipingSystem, clears BaseEquipmentConnector, deletes the temporary base fixture, changes type with ChangeTypeId, deletes old same-named PipingSystem elements and renames it in a committed transaction. A second committed transaction deletes temporary fixtures/reference planes, disconnects temporary links and restores temporarily broken internal connections; stray auto-created PipingSystems are removed after each system and in a final sweep. Verifies requested members via RBS_SYSTEM_NAME_PARAM and connector.MEPSystem id, reporting matched/missing/extra elements, blocked components and stray-system cleanup counts. Stray-system cleanup runs AFTER the main transaction group is assimilated, in separate transactions: a cleanup failure is reported in straySystems/finalStraySystems and does not roll back the committed system. Physical geometry and boundary connections are not modified.",
                ToolArgs.Schema(new JObject
                {
                    ["systems"] = Array(Object(new[]
                    {
                        P("name", Str("Target PipingSystem name")),
                        P("systemType", Str("Optional PipingSystemType name; resolved from the existing same-named system when omitted")),
                        P("elementIds", Array(Int("Member element id (pipe, fitting, accessory, equipment or fixture)"), "Member elements used to discover connected network components")),
                        P("connectors", Array(Object(new[]
                        {
                            P("elementId", Int("Element id of an optional explicit seed connector")),
                            P("connectorId", Int("Piping connector id on that element")),
                        }, "elementId", "connectorId"), "Optional explicit seed connectors within the member elements")),
                    }, "name"), "Network system groups"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "rebuild_piping_systems",
                "Rebuild all PipingSystem objects from an explicit target catalog: deletes every existing PipingSystem element and creates one system per entry using the existing PipingSystemType named systemType. WARNING: deleting a PipingSystem drops the system membership of its member pipes, fittings, accessories and equipment; the elements and physical connections themselves are not changed, but the deleted systems must be restored (for example with assign_piping_system_members or assign_piping_system_networks) if their memberships are still needed. The transaction rolls back if any existing system cannot be deleted. systems: [{name, systemType}]. Returns removed and created counts, created system ids/names/types and any missing system types. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["systems"] = Array(Object(new[]
                    {
                        P("name", Str("Piping system name")),
                        P("systemType", Str("Existing PipingSystemType name")),
                    }, "name", "systemType"), "Piping systems to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return WriteTool(g, "fix_legacy_takeoff_fittings",
                "Fix legacy pipe takeoff fitting geometry and computed built-in Takeoff Length/Projection values without breaking tap connections: builds a new family copy of the required sourceFamilyName at familyFilePath (must be an .rfa path inside a folder allowed to the chat) whose Takeoff Length / Takeoff Length Projection family parameters are driven by RIC_LegacyLength / RIC_LegacyProjection helper parameters with one fixed type per distinct (takeoffLengthMm, projectionLengthMm), loads it into the project, and switches existing takeoff instances in items [{elementId, takeoffLengthMm, projectionLengthMm, typeName?}] to the matching new symbol via ChangeTypeId. familyFilePath is refused when it exists unless overwrite=true; the plan states when an existing file is overwritten. ChangeTypeId preserves the existing trunk tap and branch connections while the fixed family type gives exact local connector offsets and built-in values. Reuses an already-loaded family if all requested types exist; overwriteParameterValues overwrites existing project type parameter values on reload (default false). Note: Revit reports formula-driven Takeoff Length/Projection parameters as read-only while their values match the target. Combine with align_mep_geometry preserveConnections=true to align connected takeoff transforms without dragging the trunk pipe network. Returns family/type ids, changed items with read-back built-in values and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("elementId", Int("FamilyInstance ElementId of the takeoff fitting")),
                        P("takeoffLengthMm", Num("Fixed Takeoff Length in mm")),
                        P("projectionLengthMm", Num("Fixed Takeoff Length Projection in mm")),
                        P("typeName", Str("Optional new family type name; auto-generated when omitted")),
                    }, "elementId", "takeoffLengthMm", "projectionLengthMm"), "Takeoff fittings to fix"),
                    ["sourceFamilyName"] = Str("Source pipe fitting family name (required)"),
                    ["familyFilePath"] = Str("Output .rfa path for the created fixed takeoff family; the family name is taken from the file name"),
                    ["overwrite"] = Bool("Overwrite an existing .rfa file (default false)"),
                    ["overwriteParameterValues"] = Bool("Overwrite existing type parameter values when the family is reloaded (default false)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items", "sourceFamilyName", "familyFilePath"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["familyFilePath"] = await AuthorizeWriteFileAsync(copy["familyFilePath"] != null ? (string)copy["familyFilePath"] : null, ct).ConfigureAwait(false);
                    return await WriteAsync("fix_legacy_takeoff_fittings", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayWrite(g, "orient_family_instances",
                "Orient existing family instances to a full 3D rotation: items array of {elementId, basisX, basisY, basisZ} (orthonormal unit vectors of the target local axes in model coordinates) or {elementId, rotationDeg} for a rotation around the vertical axis. Rotates each instance around its current origin to match the target basis (useful for pipe fittings/accessories/equipment imported with full transforms). For a level-based family where Revit rejects a 3D tilt, first set the family parameter Always vertical (FAMILY_ALWAYS_VERTICAL=1) on the Family element via set_parameters. Returns oriented, alreadyAligned, and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("elementId", Int("FamilyInstance ElementId")),
                        P("basisX", Vector("Target local X axis unit vector")),
                        P("basisY", Vector("Target local Y axis unit vector")),
                        P("basisZ", Vector("Target local Z axis unit vector")),
                        P("rotationDeg", Num("Rotation around vertical axis, degrees (if basis vectors are omitted)")),
                    }, "elementId"), "Instances to orient"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "mirror_family_instances",
                "Mirror existing family instances in place across a plane through each instance origin. Per item specify axis=\"localX\"|\"localY\"|\"localZ\" (instance local axis as plane normal; default \"localY\") or an explicit planeNormal vector. Mirroring across the local Y plane produces a facing-flipped/mirrored instance (FacingFlipped=true, Mirrored=true) while keeping the instance transform, useful for pipe fittings and other MEP families whose flipFacing method is unavailable. Optional per-item temporaryParameters ({name: rawValue}) are applied before mirroring and restored in a follow-up transaction, which lets parametric fittings whose current parameter combination blocks creating the mirrored type be mirrored and returned to their original values. Items are applied in isolated transactional batches with rollback/bisection, so a type Revit cannot mirror is reported in problems while other instances are still mirrored. Returns mirrored/requested counts and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("elementId", Int("FamilyInstance ElementId")),
                        P("axis", Enum("Local plane normal axis (default localY)", "localX", "localY", "localZ")),
                        P("planeNormal", Vector("Explicit plane normal vector through the instance origin")),
                        P("temporaryParameters", new JObject { ["type"] = "object", ["description"] = "Optional temporary writable instance parameter raw values ({parameterName: rawValue}) applied before mirroring and restored after commit" }),
                    }, "elementId"), "Instances to mirror"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "create_structural_members",
                "Create structural members: kind=column or foundation — at point point on level level; kind=beam or brace — along segment start–end on level level. typeName (“Family: Type” or type name) or typeId of the structural family.",
                ToolArgs.Schema(new JObject
                {
                    ["members"] = Array(Object(new[]
                    {
                        P("kind", Enum("Element kind", "column", "beam", "brace", "foundation")),
                        P("typeName", Str("Type name or “Family: Type”")),
                        P("typeId", Int("ElementId of the type")),
                        P("level", Str("Level name or id")),
                        P("point", Point("Point for column/foundation, mm")),
                        P("start", Point("Start for beam/brace, mm")),
                        P("end", Point("End for beam/brace, mm")),
                    }, "kind", "level"), "Structural members to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "members"));

            yield return GatewayWrite(g, "create_material",
                "Create a material (or copy an existing one with duplicateFrom, or update the existing material with the same name): name, colorR/colorG/colorB (0–255), transparency (0–100), shininess (0–100), smoothness (0–100), description, materialClass, keywords, url, appearanceAssetName or appearanceAssetId (assign an existing AppearanceAssetElement), duplicateAppearanceFrom (existing material name or appearance asset name whose render appearance is duplicated), appearanceAssetDuplicateName (name of the duplicated appearance asset; default derived from the material name), surfaceForegroundPatternName/surfaceBackgroundPatternName/cutForegroundPatternName/cutBackgroundPatternName and surfaceForegroundColor/surfaceBackgroundColor/cutForegroundColor/cutBackgroundColor (#RRGGBB or [r,g,b]) for material display patterns. Pass materialClass and all descriptive fields when recreating project materials, and verify with list_materials. Returns the id, updated flag, appearance asset id and the material fields read back; problems list unsupported/failed fields.",
                ToolArgs.Schema(new JObject
                {
                    ["materials"] = Array(Object(new[]
                    {
                        P("name", Str("Material name")),
                        P("duplicateFrom", Str("Name of an existing material to copy")),
                        P("colorR", Int("Red 0–255")),
                        P("colorG", Int("Green 0–255")),
                        P("colorB", Int("Blue 0–255")),
                        P("transparency", Int("Transparency 0–100")),
                        P("shininess", Int("Shininess 0–100")),
                        P("smoothness", Int("Smoothness 0–100")),
                        P("description", Str("Material description")),
                        P("materialClass", Str("Material class (for example Concrete, Masonry, Metal)")),
                        P("keywords", Str("Material keywords")),
                        P("url", Str("Material URL")),
                        P("appearanceAssetName", Str("Existing AppearanceAssetElement name to assign")),
                        P("appearanceAssetId", Int("Existing AppearanceAssetElement ElementId to assign")),
                        P("duplicateAppearanceFrom", Str("Existing material name or AppearanceAssetElement name to duplicate the render appearance from")),
                        P("appearanceAssetDuplicateName", Str("Name for the duplicated appearance asset (default: material name + « Appearance»)")),
                        P("surfaceForegroundPatternName", Str("Surface foreground fill pattern name")),
                        P("surfaceBackgroundPatternName", Str("Surface background fill pattern name")),
                        P("cutForegroundPatternName", Str("Cut foreground fill pattern name")),
                        P("cutBackgroundPatternName", Str("Cut background fill pattern name")),
                        P("surfaceForegroundColor", Str("Surface foreground pattern color as #RRGGBB or [r,g,b]")),
                        P("surfaceBackgroundColor", Str("Surface background pattern color as #RRGGBB or [r,g,b]")),
                        P("cutForegroundColor", Str("Cut foreground pattern color as #RRGGBB or [r,g,b]")),
                        P("cutBackgroundColor", Str("Cut background pattern color as #RRGGBB or [r,g,b]")),
                        P("useRenderAppearanceForShading", Bool("Use the render appearance for shading (when false, the explicit color/transparency/shininess/smoothness are used; explicit graphics values also set false automatically)")),
                    }, "name"), "Materials to create or update (an existing material with the same name is updated)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "materials"));

            yield return GatewayWrite(g, "manage_host_types",
                "Create or update wall, floor, ceiling and roof type definitions with exact names and compound layer structures. types array of {class: Wall|Floor|Ceiling|Roof, name, baseTypeName or baseTypeId (optional template type of the same category/kind to duplicate when creating; defaults to the first type of that class), layers: [{function, thickness in mm, material name or materialId}], description?}. Existing type with the same name and class is updated in place; otherwise the base type is duplicated and renamed. Sets the compound structure layers, thicknesses, functions and material assignments; for curtain wall types (or types without layers) only the duplicate and rename are performed so grid parameters can be set separately. Returns created/updated type ids, width and layer verification.",
                ToolArgs.Schema(new JObject
                {
                    ["types"] = Array(Object(new[]
                    {
                        P("class", Enum("Host object type class", "Wall", "Floor", "Ceiling", "Roof")),
                        P("name", Str("Type name")),
                        P("baseTypeName", Str("Template type name to duplicate when the type does not exist")),
                        P("baseTypeId", Int("Template type id to duplicate when the type does not exist")),
                        P("layers", Array(Object(new[]
                        {
                            P("function", Str("Layer function: Structure, Substrate, Insulation, Finish1, Finish2, Membrane, StructuralDeck, ...")),
                            P("thickness", Num("Layer thickness in mm")),
                            P("material", Str("Layer material name")),
                            P("materialId", Int("Layer material id")),
                        }, "function", "thickness"), "Compound structure layers from exterior to interior")),
                    }, "class", "name"), "Host type definitions to create or update"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "types"));

            yield return GatewayWrite(g, "assign_material",
                "Assign a material to elements (by elementIds or set set): materialName or materialId. The material is assigned to the whole element; for multilayer constructions (walls, floors) use material parameters or create_material followed by verification.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["materialName"] = Str("Material name"),
                    ["materialId"] = Int("ElementId of the material"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "set_element_phase",
                "Set the created (kind=created) or demolished (kind=demolished) phase for elements (elementIds or set set): phase — phase name or id, or “none” to clear the demolished phase.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of elements (or use set)"),
                    ["phase"] = Str("Phase name or id; for demolition “none” is allowed"),
                    ["kind"] = Enum("Which phase", "created", "demolished"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "phase"));

            yield return GatewayWrite(g, "manage_groups",
                "Manage model groups and group type definitions: action=create creates a placed group named name from elements elementIds; action=defineType creates a group from elementIds and immediately ungroups it, keeping an unplaced GroupType with its hidden definition members; action=place places an instance of a GroupType (groupTypeId or groupTypeName) at point (mm) or origin; action=duplicateType copies a GroupType definition to newName; action=renameType renames a GroupType; action=deleteType deletes an unused GroupType (no placed instances); action=ungroup ungroups a placed group groupId or groupName and leaves elements separate while keeping its GroupType definition.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "defineType", "place", "duplicateType", "renameType", "deleteType", "ungroup"),
                    ["name"] = Str("Group name (create/defineType) or new name (renameType)"),
                    ["newName"] = Str("New GroupType name (duplicateType)"),
                    ["elementIds"] = Ids("ElementId of group elements (create/defineType)"),
                    ["groupId"] = Int("ElementId of the placed group (ungroup)"),
                    ["groupName"] = Str("Group name (ungroup)"),
                    ["groupTypeId"] = Int("ElementId of the GroupType (place/duplicateType/renameType/deleteType)"),
                    ["groupTypeName"] = Str("GroupType name (place/duplicateType/renameType/deleteType)"),
                    ["point"] = Point("Placement point in mm (place)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "manage_assemblies",
                "Manage assembly instances: action=create creates an assembly from elementIds (namingCategory: BuiltInCategory or category name, default category of the first element; optional name sets the AssemblyType name after the creating transaction commits); action=addElements / removeElements / setMembers changes members of assemblyId (setMembers replaces the complete member list); action=rename sets the assembly type name; action=disassemble dissolves assemblyId and releases members.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "addElements", "removeElements", "setMembers", "rename", "disassemble"),
                    ["assemblyId"] = Int("ElementId of the assembly instance"),
                    ["elementIds"] = Ids("Elements for create or addElements"),
                    ["removeElementIds"] = Ids("Elements to remove from the assembly (removeElements)"),
                    ["name"] = Str("Assembly type name (create/rename)"),
                    ["namingCategory"] = Str("Naming category BuiltInCategory name or category name (create)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "recreate_group_type_definitions",
                "Batch recreate unplaced model GroupType definitions from extracted data: definitions array of {name, replaceExisting?, items:[{kind:'family'|'pipe'|'insulation', key?, typeId, level?, point?, basisX?, basisY?, basisZ?, start?, end?, diameter?, hostKey?, thicknessMm?}]}. For each definition the tool creates temporary family instances and pipes (plus hosted pipe insulations by hostKey), groups the temporary family/pipe members, immediately ungroups the group to keep an unplaced GroupType definition with hidden definition members, then deletes the released temporary members (including auto-created center lines) in a second transaction. When targetMemberCount is supplied, extra auto-created center lines are removed before grouping (fitting center lines first) so the definition member count matches the target. Existing GroupType with the same name can be replaced only when it has no placed instances. Each definition is isolated; returns created definitions with groupTypeId/member counts and problems. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["definitions"] = Array(Object(new[]
                    {
                        P("name", Str("GroupType name")),
                        P("replaceExisting", Bool("Replace existing unplaced GroupType with the same name (default false)")),
                        P("targetMemberCount", Int("Optional expected hidden definition member count (used to trim extra auto-created center lines)")),
                        P("items", Array(Object(new[]
                        {
                            P("kind", Enum("Member kind", "family", "pipe", "insulation")),
                            P("key", Int("Optional target member key used by insulations hostKey")),
                            P("typeId", Int("ElementId of FamilySymbol, PipeType or PipeInsulationType")),
                            P("level", Str("Level name or id (family/pipe)")),
                            P("point", Point("Family placement point, mm")),
                            P("basisX", Vector("Family local X axis")),
                            P("basisY", Vector("Family local Y axis")),
                            P("basisZ", Vector("Family local Z axis")),
                            P("start", Point("Pipe start, mm")),
                            P("end", Point("Pipe end, mm")),
                            P("diameter", Num("Pipe diameter, mm")),
                            P("hostKey", Int("Temporary host key (insulation)")),
                            P("thicknessMm", Num("Insulation thickness, mm")),
                            P("typeName", Str("Optional PipeInsulationType name")),
                        }, "kind"), "Temporary members to create")),
                    }, "name", "items"), "GroupType definitions to recreate"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "definitions"));

            yield return GatewayWrite(g, "manage_join",
                "Join or unjoin element geometry: action=join — join the first element with each subsequent one from elementIds (JoinGeometry); action=unjoin — unjoin. All elements must have solid geometry in the model.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "join", "unjoin"),
                    ["elementIds"] = Ids("ElementId of elements: the first is joined with the rest (at least 2)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action", "elementIds"));
        }
    }
}
