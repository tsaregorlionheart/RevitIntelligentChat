using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using static RevitIntelligentChat.Core.Revit.RevitSchema;

namespace RevitIntelligentChat.Core.Revit
{
    public sealed partial class RevitTools
    {
        private IEnumerable<ToolEntry> MepEntries()
        {
            const string g = RevitToolGroups.Mep;

            yield return ReadTool(g, "list_mep_systems",
                "MEP systems and zones in the model: domain=all|mechanical|piping|electrical (default all). Returns a set sN: id, name, domain, systemType, elementsCount, elements (first ids).",
                ToolArgs.Schema(new JObject
                {
                    ["domain"] = Enum("System domain", "all", "mechanical", "piping", "electrical"),
                }),
                (args, ct) => ReadFromGateway("list_mep_systems", args, ct));

            yield return ReadTool(g, "get_mep_connectors",
                "Connectors of MEP elements (elementIds, up to 50): elementId, connectorId, domain (HVAC/Piping/Electrical), shape, dimensions in mm, origin and direction in mm, flow, system, connected element and connector. Returns a JSON array per element.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("ElementId of MEP elements (up to 50)"),
                }, "elementIds"),
                (args, ct) => ReadFromGateway("get_mep_connectors", args, ct));

            yield return ReadTool(g, "analyze_mep_network",
                "Trace an MEP network from element elementId through connected connectors (depth maxDepth, default 6): list of network elements, their connectors and detected breaks (unconnected connectors). Returns JSON.",
                ToolArgs.Schema(new JObject
                {
                    ["elementId"] = Int("ElementId of the MEP element to start from"),
                    ["maxDepth"] = Int("Traversal depth (default 6)"),
                }, "elementId"),
                (args, ct) => ReadFromGateway("analyze_mep_network", args, ct));

            yield return ReadTool(g, "find_mep_issues",
                "Find MEP network issues: unconnected connectors, dead ends, elements in broken systems. Returns a set sN: elementId, category, system, issue, connectorId, detail.",
                ToolArgs.Schema(new JObject
                {
                    ["domain"] = Enum("Domain", "all", "mechanical", "piping", "electrical"),
                    ["limit"] = Int("Number of issues to show (default 200)"),
                }),
                (args, ct) => ReadFromGateway("find_mep_issues", args, ct));

            yield return GatewayWrite(g, "create_mep_runs",
                "Create MEP runs: kind=duct|pipe|flexpipe|conduit|cableTray, start and end in mm, level (name or id), typeName/typeId - run type (duct/pipe/flexpipe/cable tray/conduit), systemTypeName/systemTypeId - system type (if omitted, the first available). kind=flexpipe creates a flexible pipe from the optional points array (path including end point, mm; defaults to start and end) using typeId as FlexPipeType; when typeName is not found, a new FlexPipeType is duplicated from the first available FlexPipeType with that name. Optional diameter (mm, for pipe/flexpipe/conduit), width/height (mm, for duct/cableTray) are set via a parameter if the type has it. Returns ids of created elements and warnings.",
                ToolArgs.Schema(new JObject
                {
                    ["runs"] = Array(Object(new[]
                    {
                        P("kind", Enum("Run type", "duct", "pipe", "flexpipe", "conduit", "cableTray")),
                        P("start", Point("Start of the run, mm")),
                        P("end", Point("End of the run, mm")),
                        P("points", Points("Flexible pipe path points in mm, including the end point (kind=flexpipe; default start and end)")),
                        P("level", Str("Level name or id")),
                        P("typeName", Str("Run type name")),
                        P("typeId", Int("ElementId of the run type")),
                        P("systemTypeName", Str("System type name")),
                        P("systemTypeId", Int("ElementId of the system type")),
                        P("diameter", Num("Diameter, mm (pipe, conduit)")),
                        P("width", Num("Width, mm (duct, cableTray)")),
                        P("height", Num("Height, mm (duct, cableTray)")),
                    }, "kind", "start", "end", "level"), "Runs to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "runs"));

            yield return GatewayWrite(g, "connect_mep_elements",
                "Connect MEP elements and create fittings: connections - an array of {elementId, connectorId?, otherElementId, otherConnectorId?, thirdElementId?, thirdConnectorId?, fourthElementId?, fourthConnectorId?, fitting?}. Two elements connect with an elbow, union or transition fitting based on the angle/radius (or one fitting=elbow|union|transition|connect); three elements create a tee fitting and four elements a cross fitting (fitting=tee|cross). Pipe-to-fixture/equipment connections use a direct connector connection. If connector ids are omitted, the nearest matching connectors at a common point are selected. Returns the outcome for each connection.",
                ToolArgs.Schema(new JObject
                {
                    ["connections"] = Array(Object(new[]
                    {
                        P("elementId", Int("ElementId of the first element")),
                        P("connectorId", Int("Connector id of the first element")),
                        P("otherElementId", Int("ElementId of the second element")),
                        P("otherConnectorId", Int("Connector id of the second element")),
                        P("thirdElementId", Int("ElementId of the third element (tee/cross)")),
                        P("thirdConnectorId", Int("Connector id of the third element")),
                        P("fourthElementId", Int("ElementId of the fourth element (cross)")),
                        P("fourthConnectorId", Int("Connector id of the fourth element")),
                        P("fitting", Enum("Fitting type", "auto", "elbow", "union", "transition", "tee", "cross", "connect")),
                    }, "elementId", "otherElementId"), "Connections"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "connections"));

            yield return ReadTool(g, "get_mep_routing",
                "View MEP routing preferences of pipe and duct types: preferred junction type and ordered rules per group. Filter by kind=all|pipe|duct, typeId, typeName (part of the name), group (Elbows, Junctions, Transitions, Unions, Crosses, Segments, Caps, MechanicalJoints, TransitionsRectangularToRound, TransitionsRectangularToOval, TransitionsOvalToRound); includeEmptyGroups=true also shows empty groups; includeAvailableParts=true lists loaded pipe/duct fitting symbols and pipe segments usable as partId. Returns JSON: types[id, kind, name, class, preferredJunctionType, groups[group, count, rules[index, partId, description, part{id, exists, class, category, name, familyName, familyId, typeName}, criteria[kind, minSizeMm, maxSizeMm]]]].",
                ToolArgs.Schema(new JObject
                {
                    ["kind"] = Enum("Type kind filter", "all", "pipe", "duct"),
                    ["typeId"] = Int("Pipe or duct type ElementId"),
                    ["typeName"] = Str("Type name or part of the name"),
                    ["group"] = Str("Limit to one rule group name (default all groups)"),
                    ["includeEmptyGroups"] = Bool("Include rule groups with no rules (default false)"),
                    ["includeAvailableParts"] = Bool("List loaded pipe/duct fittings and pipe segments usable as partId (default false)"),
                }),
                (args, ct) => ReadFromGateway("get_mep_routing", args, ct));

            yield return GatewayWrite(g, "set_mep_routing",
                "Configure MEP routing preferences for pipe and/or duct types. Target types: pipeTypeName/pipeTypeId and ductTypeName/ductTypeId (optional; when a kind's selectors are omitted, its operations apply to all types of that kind). Shortcut fields pipeElbowTypeId, pipeTeeTypeId, pipeTransitionTypeId, pipeUnionTypeId, pipeCrossTypeId and duct equivalents replace the corresponding group's rules with one rule each. rules — ordered rules for any group: {kind: pipe|duct, group, partId, description?, minSizeMm?, maxSizeMm?}; partId is an ElementId of a loaded family symbol or PipeSegment (from load_family, list_families or get_mep_routing includeAvailableParts); minSizeMm+maxSizeMm add a PrimarySizeCriterion (specify both or neither). mode=replace (default) clears each (kind, group) listed in rules before adding its rules; mode=append adds to existing rules. preferredJunctionType=Tee|Tap sets the preferred junction for the affected types. Use get_mep_routing to inspect the result.",
                ToolArgs.Schema(new JObject
                {
                    ["pipeTypeName"] = Str("Pipe type name (default all pipe types)"),
                    ["pipeTypeId"] = Int("Pipe type ElementId"),
                    ["ductTypeName"] = Str("Duct type name (default all duct types)"),
                    ["ductTypeId"] = Int("Duct type ElementId"),
                    ["pipeElbowTypeId"] = Int("Loaded pipe fitting type id for elbows"),
                    ["pipeTeeTypeId"] = Int("Loaded pipe fitting type id for tees/junctions"),
                    ["pipeTransitionTypeId"] = Int("Loaded pipe fitting type id for transitions"),
                    ["pipeUnionTypeId"] = Int("Loaded pipe fitting type id for unions"),
                    ["pipeCrossTypeId"] = Int("Loaded pipe fitting type id for crosses"),
                    ["ductElbowTypeId"] = Int("Loaded duct fitting type id for elbows"),
                    ["ductTeeTypeId"] = Int("Loaded duct fitting type id for tees/junctions"),
                    ["ductTransitionTypeId"] = Int("Loaded duct fitting type id for transitions"),
                    ["ductUnionTypeId"] = Int("Loaded duct fitting type id for unions"),
                    ["ductCrossTypeId"] = Int("Loaded duct fitting type id for crosses"),
                    ["rules"] = Array(Object(new[]
                    {
                        P("kind", Enum("Type kind for this rule", "pipe", "duct")),
                        P("group", Str("Routing group: Elbows, Junctions, Transitions, Unions, Crosses, Segments, Caps, MechanicalJoints, TransitionsRectangularToRound, TransitionsRectangularToOval, TransitionsOvalToRound")),
                        P("partId", Int("ElementId of a loaded family symbol or PipeSegment type for this rule")),
                        P("description", Str("Rule description shown in Revit")),
                        P("minSizeMm", Num("Minimum primary size criterion, mm")),
                        P("maxSizeMm", Num("Maximum primary size criterion, mm")),
                    }, "kind", "group", "partId"), "Ordered routing rules"),
                    ["mode"] = Enum("How rules are applied: replace clears listed groups first, append adds to existing rules", "replace", "append"),
                    ["preferredJunctionType"] = Enum("Preferred junction type for affected types", "Tee", "Tap"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "manage_mep_routing",
                "Edit MEP routing preferences incrementally (use get_mep_routing to view and select types): action=duplicateType — create a new pipe/duct type from source typeId/typeName named newName and copy all routing rules; addRule — add a rule {group, partId, description?, minSizeMm?, maxSizeMm?, index?} to the selected kind types; removeRule — remove rule {group, index}; moveRule — move rule {group, index -> toIndex}; clearGroup — remove all rules in {group}; clearAllGroups — remove all rules in every routing group of the selected types; setPreferredJunction — set preferredJunctionType=Tee|Tap for the selected kind types. kind=pipe|duct; optional typeId/typeName selects one target type (when omitted, all types of the kind are targeted); partId is a loaded family symbol or PipeSegment ElementId.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "duplicateType", "addRule", "removeRule", "moveRule", "clearGroup", "clearAllGroups", "setPreferredJunction"),
                    ["kind"] = Enum("MEP type kind", "pipe", "duct"),
                    ["typeId"] = Int("Target pipe/duct type ElementId (source for duplicateType)"),
                    ["typeName"] = Str("Target pipe/duct type name (source for duplicateType)"),
                    ["newName"] = Str("New type name (duplicateType)"),
                    ["group"] = Str("Routing group name (see get_mep_routing)"),
                    ["partId"] = Int("ElementId of a loaded family symbol or PipeSegment type (addRule)"),
                    ["description"] = Str("Rule description (addRule)"),
                    ["minSizeMm"] = Num("Minimum primary size criterion, mm (addRule)"),
                    ["maxSizeMm"] = Num("Maximum primary size criterion, mm (addRule)"),
                    ["index"] = Int("Zero-based rule index (addRule insertion index, removeRule/moveRule source index)"),
                    ["toIndex"] = Int("Destination index for moveRule"),
                    ["preferredJunctionType"] = Enum("Preferred junction type", "Tee", "Tap"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action", "kind"));

            yield return ReadTool(g, "get_mep_system_types",
                "List MEP system types (PipingSystemType and MechanicalSystemType): kind=all|pipe|duct, optional name filter (part of the name). Returns JSON: types[id, kind, name, classification, abbreviation, class].",
                ToolArgs.Schema(new JObject
                {
                    ["kind"] = Enum("Kind filter", "all", "pipe", "duct"),
                    ["name"] = Str("Part of the system type name"),
                }),
                (args, ct) => ReadFromGateway("get_mep_system_types", args, ct));

            yield return GatewayWrite(g, "manage_mep_system_types",
                "Manage MEP system types: action=create creates a PipingSystemType (kind=pipe) or MechanicalSystemType (kind=duct) with classification (e.g. DomesticColdWater, DomesticHotWater, Sanitary, SupplyHydronic, ReturnHydronic, SupplyAir, ExhaustAir), name and optional abbreviation; action=duplicate copies source typeId/typeName to newName; action=update changes abbreviation; action=delete deletes an unused type typeId/typeName.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "duplicate", "update", "delete"),
                    ["kind"] = Enum("System kind", "pipe", "duct"),
                    ["typeId"] = Int("System type ElementId (source/target)"),
                    ["typeName"] = Str("System type name (source/target)"),
                    ["name"] = Str("New system type name (create)"),
                    ["newName"] = Str("New name (duplicate)"),
                    ["classification"] = Str("MEPSystemClassification value (create), e.g. DomesticHotWater or SupplyAir"),
                    ["abbreviation"] = Str("System abbreviation (create/update/duplicate), e.g. Т3 or В1"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action", "kind"));

            yield return GatewayWrite(g, "manage_mep_connections",
                "Explicitly connect or disconnect existing MEP connector pairs by element and connector id: action=connect calls Connector.ConnectTo, action=disconnect calls Connector.DisconnectFrom. pairs array items {elementId, connectorId, otherElementId, otherConnectorId}; connectors must exist, be in the same domain and not pair with themselves. Pairs are processed in isolated transactional batches with rollback/bisection, so rejected pairs are reported in problems while valid pairs are applied. Returns requested, connected/disconnected, skipped (already connected/not connected) and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "connect", "disconnect"),
                    ["pairs"] = Array(Object(new[]
                    {
                        P("elementId", Int("ElementId of the first connector's owner")),
                        P("connectorId", Int("Connector id on the first element")),
                        P("otherElementId", Int("ElementId of the second connector's owner")),
                        P("otherConnectorId", Int("Connector id on the second element")),
                    }, "elementId", "connectorId", "otherElementId", "otherConnectorId"), "Connector pairs"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action", "pairs"));

            yield return GatewayWrite(g, "bridge_mep_connectors",
                "Replace existing straight pipes with a new pipe created directly between two connectors: items array {pipeId, startElementId, startConnectorId, endElementId, endConnectorId}. Deletes pipeId inside a transaction, calls Pipe.Create with the same pipe type and reference level between the two open connectors (connector-to-connector overload, which automatically connects both ends), verifies both connectors are connected and returns oldPipeId/newPipeId/lengthMm. Useful for short or vertical pipes where Connector.ConnectTo is rejected with the opposite-direction error. Each item is an isolated transaction; problems are reported per item.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("pipeId", Int("ElementId of the existing straight pipe to replace")),
                        P("startElementId", Int("ElementId of the element owning the first open connector")),
                        P("startConnectorId", Int("Connector id at the start")),
                        P("endElementId", Int("ElementId of the element owning the second open connector")),
                        P("endConnectorId", Int("Connector id at the end")),
                    }, "pipeId", "startElementId", "startConnectorId", "endElementId", "endConnectorId"), "Pipes to bridge"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "recreate_mep_takeoffs",
                "Recreate MEP takeoff fittings together with the pipe curve/tap connector they create: items array {fittingId, trunkPipeId, branchElementId?, branchConnectorId?}. For each item detaches the branch MEP curve connector from the existing takeoff fitting (when branchElementId and branchConnectorId are supplied), deletes that fitting, calls Document.Create.NewTakeoffFitting(branchConnector, trunkPipe) (which creates the takeoff fitting and adds the connected curve connector to the trunk pipe) and copies saved writable instance parameters to the new fitting by name. If the initial NewTakeoffFitting fails on a skew/offset historical takeoff, the tool temporarily moves the trunk endpoint onto the branch axis, recreates the takeoff, restores both pipe curves, reapplies parameters and reconnects the trunk neighbour; if branch fields are omitted (dead-end takeoff), it creates and later removes a temporary aligned branch pipe copied from a donor pipe. Each item is an isolated transaction; returns oldFittingId/newFittingId/family/type/trunkConnectorCount/mode and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("fittingId", Int("ElementId of the existing takeoff fitting to replace")),
                        P("branchElementId", Int("Optional ElementId of the branch MEP curve connected to the takeoff (omit for dead-end takeoffs)")),
                        P("branchConnectorId", Int("Optional connector id of the branch MEP curve connector")),
                        P("trunkPipeId", Int("ElementId of the trunk Pipe")),
                    }, "fittingId", "trunkPipeId"), "Takeoff fittings to recreate"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayWrite(g, "manage_flex_pipe_types",
                "Manage flexible pipe types (FlexPipeType): action=ensure creates the FlexPipeType names listed in names that do not exist by duplicating the first available FlexPipeType (existing names are kept); action=delete deletes an unused FlexPipeType specified by typeId or typeName. Returns created/existing names or deleted type info and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "ensure", "delete"),
                    ["names"] = Strs("FlexPipeType names to ensure (action=ensure)"),
                    ["typeId"] = Int("FlexPipeType ElementId (action=delete)"),
                    ["typeName"] = Str("FlexPipeType name (action=delete)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "manage_pipe_segments",
                "Create, duplicate or delete pipe segments (routing preference segment types). action=create: segments array of {materialName, scheduleName, sizes:[{nominalMm, innerDiameterMm?, outerDiameterMm?, usedInSizeLists?, usedInSizing?}]}; missing materials and pipe schedule types are created automatically. action=duplicate: copy a segment (sourceSegmentId or sourceSegmentName) with optional newName and sizes override; when duplicating with the same name as the source, Revit's copy mechanism creates an exact same-name PipeSegment and PipeScheduleType duplicate (Revit 2022 normally enforces unique PipeSegment names and appends (1) on Create); otherwise a new PipeScheduleType copy with the same name is created. action=delete: segmentId or segmentName.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "duplicate", "delete"),
                    ["segments"] = Array(Object(new[]
                    {
                        P("materialName", Str("Material name (created if missing)")),
                        P("scheduleName", Str("Pipe schedule type name (created if missing)")),
                        P("sizes", Array(Object(new[]
                        {
                            P("nominalMm", Num("Nominal diameter, mm")),
                            P("innerDiameterMm", Num("Inner diameter, mm (default nominal)")),
                            P("outerDiameterMm", Num("Outer diameter, mm (default nominal)")),
                            P("usedInSizeLists", Bool("Include in size lists (default true)")),
                            P("usedInSizing", Bool("Use in sizing (default true)")),
                        }, "nominalMm"), "Sizes of the pipe segment")),
                    }, "materialName", "scheduleName", "sizes"), "Pipe segments to create (create)"),
                    ["sourceSegmentId"] = Int("Source pipe segment ElementId (duplicate)"),
                    ["sourceSegmentName"] = Str("Source pipe segment name (duplicate)"),
                    ["newName"] = Str("Optional name for the duplicate segment (duplicate; default same as source)"),
                    ["sizes"] = Array(Object(new[]
                    {
                        P("nominalMm", Num("Nominal diameter, mm")),
                        P("innerDiameterMm", Num("Inner diameter, mm (default nominal)")),
                        P("outerDiameterMm", Num("Outer diameter, mm (default nominal)")),
                        P("usedInSizeLists", Bool("Include in size lists (default true)")),
                        P("usedInSizing", Bool("Use in sizing (default true)")),
                    }, "nominalMm"), "Sizes override for the duplicate segment (duplicate)"),
                    ["segmentId"] = Int("Pipe segment ElementId (delete)"),
                    ["segmentName"] = Str("Pipe segment name (delete)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));

            yield return GatewayWrite(g, "connect_mep_by_proximity",
                "Connect MEP elements whose connectors coincide within toleranceMm (default 1.0 mm) in the same domain: scans selected elementIds or all pipes/ducts, fittings, accessories, terminals and MEP equipment. Candidate pairs are sorted nearest-first and connected via Connector.ConnectTo in transactional batches with automatic rollback and retry (rejected pairs are reported instead of losing the whole run). Direct pipe-to-pipe pairs are skipped by default (skipPipeToPipe=false to include them) to avoid Revit direction errors on overlapping duplicate pipe runs. Returns connected pair count, candidatePairs, openRemaining and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["elementIds"] = Ids("Optional MEP element ids to scan (default all MEP piping/HVAC categories)"),
                    ["toleranceMm"] = Num("Coordinate tolerance, mm (default 1.0)"),
                    ["skipPipeToPipe"] = Bool("Skip direct pipe-to-pipe pairs (default true)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "create_pipe_insulations",
                "Create pipe insulation on pipes, fittings and accessories: items array of {hostId, thicknessMm, typeId?, typeName?}; when type is omitted, Revit's default PipeInsulationType is used, falling back to the first available PipeInsulationType (an error is reported if the project has no pipe insulation type). Returns created insulation ids and problems.",
                ToolArgs.Schema(new JObject
                {
                    ["items"] = Array(Object(new[]
                    {
                        P("hostId", Int("ElementId of a pipe, pipe fitting or pipe accessory")),
                        P("thicknessMm", Num("Insulation thickness, mm")),
                        P("typeId", Int("Optional PipeInsulationType ElementId")),
                        P("typeName", Str("Optional PipeInsulationType name")),
                    }, "hostId", "thicknessMm"), "Pipe insulation items"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "items"));

            yield return GatewayRead(g, "list_mep_types",
                "List loaded duct, pipe, conduit and cable tray types and mechanical/piping system types, including duct shape and system classification. Use ids to choose the correct run and system type before creating MEP runs.",
                ToolArgs.Schema(new JObject
                {
                    ["kind"] = Enum("Type group (default all)", "all", "duct", "pipe", "conduit", "cableTray", "mechanicalSystem", "pipingSystem"),
                    ["name"] = Str("Optional name substring"),
                }));

            yield return GatewayRead(g, "check_mep_network_sizes",
                "Audit the physically connected duct or pipe network starting at elementId. Checks tees and taps for a branch larger than the run, oversized tees behind reducers, isolated narrowing/widening, unexpected changes along known flow, disconnected ends and connector size/gap mismatches. Supports round, rectangular and flat oval sections. Does not resize elements. Classification and flow direction can be unknown; nearby equipment/accessories are reported as exceptions, not silently ignored. Inspect skipped, truncated and limitations.",
                ToolArgs.Schema(new JObject
                {
                    ["elementId"] = Int("Id of a duct, pipe, fitting or connected MEP component in the network"),
                    ["domain"] = Enum("Choose duct or pipe for equipment with both domains; auto requires an unambiguous domain", "auto", "duct", "pipe"),
                    ["maxElements"] = Int("Maximum network elements to inspect, default 2000, maximum 10000"),
                    ["limit"] = Int("Maximum detailed issues and exceptions returned, default 200, maximum 1000"),
                    ["tolerancePercent"] = Num("Relative cross-sectional area tolerance in percent, default 5"),
                    ["accessoryDistanceMm"] = Num("A short connecting duct/pipe up to this length is considered near equipment/accessory, default 1000 mm"),
                    ["flowPolicy"] = Enum("auto infers supply/collecting orientation from system classification; unknown directions remain unverified", "auto", "increaseAlongFlow", "decreaseAlongFlow", "off"),
                    ["stopAtEquipment"] = Bool("Stop traversal at equipment and terminals to avoid joining unrelated networks; default true"),
                }, "elementId"));

            yield return GatewayWrite(g, "create_mep_fittings",
                "Create physical MEP fittings between explicit free end connectors: elbow, transition and union require two connectors; tee requires three, with the branch connector last; takeoff requires one branch connector and mainElementId of the main duct or pipe. First inspect connectors and geometry. Revit routing preferences and loaded fitting families must support the fitting. Each item reports its created id or an error.",
                ToolArgs.Schema(new JObject
                {
                    ["fittings"] = Array(Object(new[]
                    {
                        P("kind", Enum("Fitting type", "elbow", "transition", "union", "tee", "takeoff")),
                        P("connectors", Array(Object(new[]
                        {
                            P("elementId", Int("Owner element id")),
                            P("connectorId", Int("Free end connector id")),
                        }, "elementId", "connectorId"), "Two connectors; three for a tee, branch last; one branch connector for a takeoff")),
                        P("mainElementId", Int("Main duct or pipe id for a takeoff")),
                    }, "kind", "connectors"), "Fittings to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "fittings"));

            yield return GatewayWrite(g, "create_spaces_from_linked_rooms",
                "Create MEP spaces from an explicit list of placed rooms in a room-bounding Revit link. Supply the host level and phase explicitly. Room locations are transformed into host coordinates; duplicate spaces and area mismatches abort the whole transaction. Space numbers are assigned by Revit. No airflows are inferred.",
                ToolArgs.Schema(new JObject
                {
                    ["linkInstanceId"] = Int("Host RevitLinkInstance id"),
                    ["roomIds"] = Ids("Explicit room ids in the linked document, 1–100"),
                    ["level"] = Str("Host level name or id"),
                    ["phaseId"] = Int("Host phase element id"),
                    ["worksetName"] = Str("Optional existing host workset name"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "linkInstanceId", "roomIds", "level", "phaseId"));

            yield return GatewayWrite(g, "create_spaces",
                "Create MEP spaces on level level at points point (x, y in mm inside a closed loop): optional name and number. Returns ids and placement status.",
                ToolArgs.Schema(new JObject
                {
                    ["spaces"] = Array(Object(new[]
                    {
                        P("level", Str("Level name or id")),
                        P("point", Point("Point inside the future space, mm")),
                        P("name", Str("Space name")),
                        P("number", Str("Space number")),
                    }, "level", "point"), "Spaces to create"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "spaces"));
        }
    }
}
