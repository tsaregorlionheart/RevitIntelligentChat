using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using RevitIntelligentChat.Plugin.Hosting;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway : IRevitGateway
    {
        private readonly RevitApiExecutor _executor;

        // Additional read tools are registered from partial files.
        private readonly Dictionary<string, Func<UIApplication, JObject, RevitReadResult>> _readHandlers = new Dictionary<string, Func<UIApplication, JObject, RevitReadResult>>(StringComparer.Ordinal);

        public RevitGateway(RevitApiExecutor executor)
        {
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            RegisterReadHandlers();
        }

        partial void RegisterReadHandlers();

        public Task<RevitReadResult> ReadAsync(string tool, JObject arguments, CancellationToken cancellation) =>
            _executor.InvokeAsync(app => ReadOnUiThread(app, tool, arguments), cancellation);

        public Task<RevitWritePlan> PrepareWriteAsync(string tool, JObject arguments, CancellationToken cancellation) =>
            _executor.InvokeAsync(app => PrepareWriteOnUiThread(app, tool, arguments), cancellation);

        public Task<JObject> ApplyWriteAsync(string tool, RevitWritePlan plan, CancellationToken cancellation) =>
            _executor.InvokeAsync(app => ApplyWriteOnUiThread(app, tool, plan, cancellation), cancellation);

        private RevitReadResult ReadOnUiThread(UIApplication app, string tool, JObject args)
        {
            args = args ?? new JObject();
            switch (tool)
            {
                case "get_model_info": return GetModelInfo(app);
                case "get_active_context": return GetActiveContext(app);
                case "list_documents": return ListDocuments(app);
                case "list_categories": return ListCategories(app, args);
                case "list_levels": return ListLevels(app);
                case "list_grids": return ListGrids(app);
                case "list_views": return ListViews(app, args);
                case "list_view_templates": return ListViewTemplates(app);
                case "list_sheets": return ListSheets(app, args);
                case "get_sheet_content": return GetSheetContent(app, args);
                case "list_revisions": return ListRevisions(app);
                case "list_phases": return ListPhases(app);
                case "get_project_info": return GetProjectInfo(app);
                case "list_keynotes": return ListKeynotes(app);
                case "list_schedules": return ListSchedules(app);
                case "get_schedule_data": return GetScheduleData(app, args);
                case "get_schedule_definition": return GetScheduleDefinition(app, args);
                case "list_materials": return ListMaterials(app, args);
                case "list_rooms": return ListRooms(app, args);
                case "get_room_boundaries": return GetRoomBoundaries(app, args);
                case "list_warnings": return ListWarnings(app, args);
                case "list_worksets": return ListWorksets(app, args);
                case "list_links": return ListLinks(app, args);
                case "shared_coordinates": return SharedCoordinates(app);
                case "list_view_filters": return ListViewFilters(app, args);
                case "inspect_view_graphics": return InspectViewGraphics(app, args);
                case "select_elements": return SelectElements(app, args);
                case "get_material_layers": return GetMaterialLayers(app, args);
                default:
                    if (_readHandlers.TryGetValue(tool, out var handler))
                        return handler(app, args);
                    throw new ToolFailure("Tool \"" + tool + "\" is not implemented yet.");
            }
        }


    }
}
