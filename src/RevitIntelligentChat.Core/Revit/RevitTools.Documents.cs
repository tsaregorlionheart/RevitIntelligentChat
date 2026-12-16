using System.Collections.Generic;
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
                "Close a Revit document: by default the active one or the specified document (part of name/path). saveChanges=true saves changes before closing; false closes without saving (unsaved changes are lost). Always confirmed with a card.",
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

            yield return WriteTool(g, "export_document",
                "Export the model or views/sheets to files: format=pdf|dwg|dxf|ifc|gbxml|image; folder — destination folder (must be allowed to the chat), fileName — base name (default document name), viewIds/sheetIds — what to export (for pdf/dwg/dxf/image; default active view), pixelSize — image size in pixels (for image, default 1600). Always confirmed with a card. Returns the list of created files.",
                ToolArgs.Schema(new JObject
                {
                    ["format"] = Enum("Export format", "pdf", "dwg", "dxf", "ifc", "gbxml", "image"),
                    ["folder"] = Str("Destination folder"),
                    ["fileName"] = Str("Base file name without extension"),
                    ["viewIds"] = Ids("ElementId of views to export"),
                    ["sheetIds"] = Ids("ElementId of sheets to export"),
                    ["pixelSize"] = Int("Image size in pixels (image, default 1600)"),
                }, "format", "folder"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["folder"] = await AuthorizeWriteFolderAsync((string)copy["folder"], ct).ConfigureAwait(false);
                    return await WriteAsync("export_document", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return WriteTool(g, "export_sheets",
                "Batch export selected project sheets as one PDF and one DWG per sheet. Specify sheetIds or a literal sheetNumberPrefix (not both). Files are named 'Sheet number — Sheet name'. Existing files are skipped. Always shows a confirmation card before writing; dryRun returns the plan only. Revit 2022 or newer.",
                ToolArgs.Schema(new JObject
                {
                    ["folder"] = Str("Allowed destination folder for both formats"),
                    ["sheetIds"] = Ids("Explicit ElementIds from list_sheets"),
                    ["sheetNumberPrefix"] = Str("Export all non-placeholder sheets whose number starts with this text"),
                    ["dryRun"] = Bool("Preview the proposed filenames without exporting"),
                }, "folder"),
                async (args, ct) =>
                {
                    var copy = (JObject)args.DeepClone();
                    copy["folder"] = await AuthorizeWriteFolderAsync((string)copy["folder"], ct).ConfigureAwait(false);
                    return await WriteAsync("export_sheets", copy, ct, ToolArgs.Bool(args, "dryRun")).ConfigureAwait(false);
                });

            yield return GatewayWrite(g, "purge_unused",
                "Purge unused families and types from the model (those with no instances in the model). Always confirmed with a card; dryRun shows the list and count. Does not delete views, materials or levels — only families and types.",
                ToolArgs.Schema(new JObject
                {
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
