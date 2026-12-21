using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using static RevitIntelligentChat.Core.Revit.RevitSchema;

namespace RevitIntelligentChat.Core.Revit
{
    public sealed partial class RevitTools
    {
        private IEnumerable<ToolEntry> DocumentEntries()
        {
            const string g = RevitToolGroups.Documents;

            yield return WriteTool(g, "open_document",
                "Open a Revit model by full path path in the current Revit. The file must be in a folder allowed to the chat. Opening is always confirmed with a card: a model saved in a newer Revit version may require an upgrade; upgrading is irreversible. Returns the id, name and path of the opened document.",
                ToolArgs.Schema(new JObject
                {
                    ["path"] = Str("Full path to the .rvt or .rfa file"),
                }, "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["path"] = await AuthorizeReadFileAsync((string)copy["path"], ct).ConfigureAwait(false);
                    return await WriteAsync("open_document", copy, ct, false).ConfigureAwait(false);
                });

            yield return WriteTool(g, "create_project",
                "Create a new project document from a Revit project template (.rte) and save it as an .rvt file at path. template is optional: a full .rte path, a file name in the Revit templates folder, or empty for the default metric template. The file must be in a folder allowed to the chat; with overwrite=true it replaces an existing file. Use open_document to open the created file. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["path"] = Str("Full path to the new .rvt file"),
                    ["template"] = Str("Optional project template path or file name; default is the metric default template"),
                    ["overwrite"] = Bool("Overwrite an existing file (default false)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["path"] = await AuthorizeWriteFileAsync((string)copy["path"], ct).ConfigureAwait(false);
                    var template = copy["template"] != null && copy["template"].Type == JTokenType.String ? (string)copy["template"] : null;
                    var rooted = RevitTemplatePaths.IsRooted(template);
                    RevitTemplatePaths.ValidateTemplateArgument(template, rooted);
                    if (!string.IsNullOrWhiteSpace(template) && rooted)
                        copy["template"] = await AuthorizeReadFileAsync(template, ct).ConfigureAwait(false);
                    return await WriteAsync("create_project", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayWrite(g, "set_project_info",
                "Update project information fields shown in title blocks and schedules (fields omitted stay unchanged): name, number, status, clientName, address, author, issueDate, organizationName, organizationDescription, buildingName.",
                ToolArgs.Schema(new JObject
                {
                    ["name"] = Str("Project name"),
                    ["number"] = Str("Project number"),
                    ["status"] = Str("Project status"),
                    ["clientName"] = Str("Client / owner name"),
                    ["address"] = Str("Project address"),
                    ["author"] = Str("Author"),
                    ["issueDate"] = Str("Issue date"),
                    ["organizationName"] = Str("Organization name"),
                    ["organizationDescription"] = Str("Organization description"),
                    ["buildingName"] = Str("Building name"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }));

            yield return GatewayWrite(g, "save_document",
                "Save the active Revit document to its file. Always confirmed with a card, even in “No confirmations” mode. Returns the path, time and file size. Do not save without an explicit user request.",
                ToolArgs.Schema(new JObject()));

            yield return WriteTool(g, "save_document_as",
                "Save the active Revit document as a new file path (Save As). The file must be in a folder allowed to the chat; with overwrite=true it overwrites an existing file. Always confirmed with a card. Returns the path and file size.",
                ToolArgs.Schema(new JObject
                {
                    ["path"] = Str("Full path to the new .rvt file"),
                    ["overwrite"] = Bool("Overwrite an existing file (default false)"),
                }, "path"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["path"] = await AuthorizeWriteFileAsync((string)copy["path"], ct).ConfigureAwait(false);
                    return await WriteAsync("save_document_as", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayWrite(g, "close_document",
                "Close a Revit document: by default the active one or the specified document (part of name/path). saveChanges=true saves changes before closing; false closes without saving (unsaved changes are lost). Closing the active document switches Revit to another open document first; the last remaining open document cannot be closed. Always confirmed with a card.",
                ToolArgs.Schema(new JObject
                {
                    ["document"] = Str("Name or part of the path of the document to close; default active"),
                    ["saveChanges"] = Bool("Save changes before closing (default false)"),
                }));

            yield return GatewayWrite(g, "sync_with_central",
                "Synchronize the active workshared model with the central file (Revit Server / BIM 360 / file share) with an optional comment. Always confirmed with a card; for a non-workshared model returns an error. Do not synchronize without an explicit user request.",
                ToolArgs.Schema(new JObject
                {
                    ["comment"] = Str("Synchronization comment"),
                }));

            yield return GatewayRead(g, "list_export_setups",
                "List saved DWG, DXF and DGN export setup names from the current model, for use as exportSetup with export_document.",
                ToolArgs.Schema(new JObject()));

            yield return WriteTool(g, "export_document",
                "Export the model or views/sheets to files: format=pdf|dwg|dxf|dgn|dwf|dwfx|sat|fbx|nwc|stl|obj|step|ifc|gbxml|image; folder — destination folder (must be allowed to the chat), fileName — base name (default document name), viewIds/sheetIds — what to export (for view-based formats; default active view; NWC accepts one 3D view; STL/OBJ/STEP require one 3D view), exportSetup — optional saved DWG/DXF/DGN export setup (DGN usually needs a configured seed); pixelSize — image size in pixels (for image, default 1600). Always confirmed with a card. Returns the list of created files.",
                ToolArgs.Schema(new JObject
                {
                    ["format"] = Enum("Export format", "pdf", "dwg", "dxf", "dgn", "dwf", "dwfx", "sat", "fbx", "nwc", "stl", "obj", "step", "ifc", "gbxml", "image"),
                    ["folder"] = Str("Destination folder"),
                    ["fileName"] = Str("Base file name without extension"),
                    ["viewIds"] = Ids("ElementId of views to export"),
                    ["sheetIds"] = Ids("ElementId of sheets to export"),
                    ["pixelSize"] = Int("Image size in pixels (image, default 1600)"),
                    ["exportSetup"] = Str("Saved export setup name for DWG, DXF or DGN"),
                    ["dryRun"] = Bool("Show the export plan without writing files"),
                }, "format", "folder"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["folder"] = await AuthorizeWriteFolderAsync((string)copy["folder"], ct).ConfigureAwait(false);
                    return await WriteAsync("export_document", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayWrite(g, "purge_unused",
                "Purge unused project assets left from a template. targets: array of {types (unused family types, including types referenced only by railing balusters/posts and rail profiles), materials (materials not referenced by geometry, layers, parameters, categories or paints), fillPatterns (fill patterns not referenced by materials, filled regions, parameters, color fill scheme entries, view filter/category/element overrides), linePatterns (line patterns not referenced by object styles/categories, parameters or view filter/category/element overrides), viewTemplates (view templates not applied to any view or view family type), views (non-template views not placed on any sheet, not active, without dependent views; explicit target only), filters (view filters not applied to any view), schedules (non-revision, non-template schedules not placed on any sheet; key schedules are skipped; explicit target only), all (the default safe set: types, materials, fillPatterns, linePatterns, viewTemplates, filters; excludes views and schedules)}; default [\"types\"]. On Revit 2024+ Revit's Document.GetUnusedElements is used for types/materials/patterns/view templates, with the reference checks above as fallback on older versions. Always confirmed with a card; dryRun shows the plan without changing the model. The plan lists candidate counts and up to 25 names per target (full ids are in the payload/result); the result reports deleted counts/ids, cascade-deleted elements and skipped items with reasons.",
                ToolArgs.Schema(new JObject
                {
                    ["targets"] = Strs("Asset kinds to purge: types, materials, fillPatterns, linePatterns, viewTemplates, views, filters, schedules, all (default [\"types\"])"),
                    ["dryRun"] = Bool("Show what will be deleted without changing the model"),
                }));

            yield return GatewayWrite(g, "manage_worksets",
                "Manage worksets of a workshared model: action=create (name), rename (worksetId or name, newName), delete (worksetId or name, moveTo — where to move elements), move_elements (elementIds, worksetId or name), set_active (worksetId or name — the user's active workset). The change is confirmed with a card; for a non-workshared model returns an error.",
                ToolArgs.Schema(new JObject
                {
                    ["action"] = Enum("Operation", "create", "rename", "delete", "move_elements", "set_active"),
                    ["name"] = Str("Workset name"),
                    ["newName"] = Str("New name (rename)"),
                    ["worksetId"] = Int("Workset id"),
                    ["moveTo"] = Str("Name or id of the workset to move elements to (delete)"),
                    ["elementIds"] = Ids("ElementId of elements (move_elements; or set)"),
                    ["dryRun"] = Bool("Show the plan without changing the model"),
                }, "action"));
        }
    }
}
