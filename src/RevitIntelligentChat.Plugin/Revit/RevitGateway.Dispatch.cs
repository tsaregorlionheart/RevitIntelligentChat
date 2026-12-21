using System;
using System.Collections.Generic;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitIntelligentChat.Core.Revit;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        partial void RegisterReadHandlers()
        {
            _readHandlers["list_paintable_faces"] = ListPaintableFaces;
            _readHandlers["list_mep_types"] = ListMepTypes;
            _readHandlers["check_mep_network_sizes"] = CheckMepNetworkSizes;
            _readHandlers["inspect_family_document"] = InspectFamilyDocument;
            _readHandlers["get_plan_view_range"] = GetPlanViewRange;
            _readHandlers["query_elements"] = QueryElements;
            _readHandlers["get_element"] = GetElementCard;
            _readHandlers["get_parameters"] = GetParameters;
            _readHandlers["get_element_relations"] = GetElementRelationsRead;
            _readHandlers["get_geometry"] = GetGeometry;
            _readHandlers["measure_distance"] = MeasureDistance;
            _readHandlers["clash_detection"] = ClashDetection;
            _readHandlers["capture_view"] = CaptureView;
            _readHandlers["model_statistics"] = ModelStatistics;
            _readHandlers["model_health"] = ModelHealth;
            _readHandlers["parameter_fill_check"] = ParameterFillCheck;
            _readHandlers["find_duplicates"] = FindDuplicates;
            _readHandlers["audit_naming"] = AuditNaming;
            _readHandlers["find_untagged"] = FindUntagged;
            _readHandlers["get_quantities"] = GetQuantities;
            _readHandlers["analyze_sheet_layout"] = AnalyzeSheetLayout;
            _readHandlers["list_families"] = ListFamilies;
            _readHandlers["get_family_details"] = GetFamilyDetails;
            _readHandlers["audit_families"] = AuditFamilies;
            _readHandlers["list_schedulable_fields"] = ListSchedulableFields;
            _readHandlers["list_mep_systems"] = ListMepSystems;
            _readHandlers["get_mep_connectors"] = GetMepConnectors;
            _readHandlers["analyze_mep_network"] = AnalyzeMepNetwork;
            _readHandlers["find_mep_issues"] = FindMepIssues;
            _readHandlers["get_project_parameters"] = GetProjectParameters;
            _readHandlers["get_mep_routing"] = GetMepRouting;
            _readHandlers["get_mep_system_types"] = GetMepSystemTypes;
        }
    }
}
