using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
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
        private readonly Document _chatDocument;

        // Additional read tools are registered from partial files.
        private readonly Dictionary<string, Func<UIApplication, JObject, RevitReadResult>> _readHandlers = new Dictionary<string, Func<UIApplication, JObject, RevitReadResult>>(StringComparer.Ordinal);

        public RevitGateway(RevitApiExecutor executor, Document chatDocument)
        {
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _chatDocument = chatDocument;
            RegisterReadHandlers();
        }

        partial void RegisterReadHandlers();

        public Task<RevitReadResult> ReadAsync(string tool, JObject arguments, CancellationToken cancellation) =>
            InvokeInChatDocumentAsync((app, ct) => ReadOnUiThread(app, tool, arguments, ct), cancellation);

        public Task<RevitWritePlan> PrepareWriteAsync(string tool, JObject arguments, CancellationToken cancellation) =>
            InvokeInChatDocumentAsync((app, ct) => PrepareWriteOnUiThread(app, tool, arguments, ct), cancellation);

        public Task<JObject> ApplyWriteAsync(string tool, RevitWritePlan plan, CancellationToken cancellation) =>
            InvokeInChatDocumentAsync((app, ct) => ApplyWriteOnUiThread(app, tool, plan, ct), cancellation);

        private Task<T> InvokeInChatDocumentAsync<T>(Func<UIApplication, CancellationToken, T> work, CancellationToken cancellation) =>
            _executor.InvokeAsync((app, ct) =>
            {
                if ((_chatDocument != null && !_chatDocument.IsValidObject) ||
                    !Equals(_chatDocument, app.ActiveUIDocument?.Document))
                    throw new ToolFailure("The active document changed. Continue in the chat for the current model.");
                return work(app, ct);
            }, cancellation);

        private RevitReadResult ReadOnUiThread(UIApplication app, string tool, JObject args, CancellationToken ct)
        {
            args = args ?? new JObject();
            switch (tool)
            {
                case "get_model_info": return GetModelInfo(app);
                case "get_active_context": return GetActiveContext(app);
                case "list_export_setups": return ListExportSetups(app);
                case "list_documents": return ListDocuments(app);
                case "compare_models": return CompareModels(app, args, ct);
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
                case "get_family_definition": return GetFamilyDefinition(app, args, ct);
                case "get_curtain_grid": return GetCurtainGrid(app, args);
                case "list_color_fill_schemes": return ListColorFillSchemes(app, args);
                case "list_appearance_assets": return ListAppearanceAssets(app, args);
                default:
                    if (_readHandlers.TryGetValue(tool, out var handler))
                        return handler(app, args);
                    throw new ToolFailure("Tool \"" + tool + "\" is not implemented yet.");
            }
        }


    }
}
