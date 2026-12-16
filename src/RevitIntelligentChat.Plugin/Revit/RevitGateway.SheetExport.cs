using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        private RevitWritePlan PrepareExportSheets(UIApplication app, JObject args)
        {
#if !REVIT2022_OR_LATER
            throw new ToolFailure("PDF + DWG sheet export requires Revit 2022 or newer. Use export_document for DWG only.");
#else
            var doc = RequireDoc(app);
            if (doc.IsFamilyDocument)
                throw new ToolFailure("Sheet export requires a Revit project, not a family.");
            var folder = RequiredStr(args, "folder");
            var prefix = Str(args, "sheetNumberPrefix")?.Trim();
            var explicitIds = Ids(args, "sheetIds").Distinct().ToList();
            if ((explicitIds.Count == 0) == string.IsNullOrEmpty(prefix))
                throw new ToolFailure("Specify exactly one of sheetIds or sheetNumberPrefix.");
            var ids = explicitIds.Count > 0 ? explicitIds :
                new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .Where(s => !s.IsPlaceholder && s.SheetNumber.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase).Select(s => IdValue(s.Id)).ToList();
            if (ids.Count == 0)
                throw new ToolFailure("No sheets match the specified sheet number prefix.");
            var items = new JArray();
            var lines = new List<string> { "Destination: " + folder, "PDF + DWG per sheet. Existing files are skipped; the model is not changed." };
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                var sheet = doc.GetElement(MakeId(id)) as ViewSheet;
                if (sheet == null || sheet.IsPlaceholder || !sheet.CanBePrinted)
                    throw new ToolFailure("Element " + id + " is not a printable project sheet.");
                var baseName = SheetExportFiles.BaseName(sheet.SheetNumber, sheet.Name);
                if (!names.Add(baseName))
                    throw new ToolFailure("Two selected sheets have the same output name: " + baseName + ". Export them to different folders.");
                var pdf = baseName + ".pdf";
                var dwg = baseName + ".dwg";
                var skipPdf = SheetExportFiles.Occupied(Path.Combine(folder, pdf));
                var skipDwg = SheetExportFiles.Occupied(Path.Combine(folder, dwg));
                items.Add(new JObject
                {
                    ["sheet"] = sheet.UniqueId, ["baseName"] = baseName, ["number"] = sheet.SheetNumber,
                    ["skipPdf"] = skipPdf, ["skipDwg"] = skipDwg,
                });
                lines.Add(pdf + (skipPdf ? " [exists; skip]" : "") + " | " + dwg + (skipDwg ? " [exists; skip]" : ""));
            }
            return Plan("Export " + ids.Count + " sheets to PDF and DWG", lines, new JObject
            {
                ["folder"] = folder,
                ["projectId"] = doc.ProjectInformation.UniqueId,
                ["projectPath"] = doc.PathName,
                ["items"] = items,
            });
#endif
        }

        private JObject ApplyExportSheets(UIApplication app, JObject payload, CancellationToken cancellation)
        {
#if !REVIT2022_OR_LATER
            throw new ToolFailure("PDF + DWG sheet export requires Revit 2022 or newer.");
#else
            var doc = RequireDoc(app);
            if (doc.IsFamilyDocument || doc.ProjectInformation?.UniqueId != (string)payload["projectId"]
                || !string.Equals(doc.PathName, (string)payload["projectPath"], StringComparison.OrdinalIgnoreCase))
                throw new ToolFailure("The active project changed after preview. Run the export again in the intended project.");

            var folder = (string)payload["folder"];
            var created = new JArray();
            var skipped = new JArray();
            var errors = new JArray();
            Directory.CreateDirectory(folder);
            foreach (var item in (JArray)payload["items"])
            {
                if (cancellation.IsCancellationRequested)
                    break;
                var sheet = doc.GetElement((string)item["sheet"]) as ViewSheet;
                var baseName = (string)item["baseName"];
                if (sheet == null || sheet.IsPlaceholder || !sheet.CanBePrinted
                    || SheetExportFiles.BaseName(sheet.SheetNumber, sheet.Name) != baseName)
                {
                    errors.Add(new JObject { ["sheet"] = (string)item["number"], ["error"] = "The sheet changed after preview." });
                    continue;
                }
                var viewIds = new List<ElementId> { sheet.Id };
                ExportSheetFile("pdf", stage =>
                {
                    using (var options = new PDFExportOptions { FileName = "sheet", Combine = true, StopOnError = true })
                        return doc.Export(stage, viewIds, options);
                });
                if (cancellation.IsCancellationRequested)
                    break;
                ExportSheetFile("dwg", stage =>
                {
                    using (var options = new DWGExportOptions { MergedViews = true })
                        return doc.Export(stage, "sheet", viewIds, options);
                });

                void ExportSheetFile(string format, Func<string, bool> render)
                {
                    var path = Path.Combine(folder, baseName + "." + format);
                    if ((bool)item[format == "pdf" ? "skipPdf" : "skipDwg"] || SheetExportFiles.Occupied(path))
                    {
                        skipped.Add(path);
                        return;
                    }
                    try
                    {
                        SheetExportFiles.ExportOne(path, render);
                        created.Add(path);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(new JObject { ["sheet"] = sheet.SheetNumber, ["file"] = path, ["error"] = ex.Message });
                    }
                }
            }
            return new JObject
            {
                ["folder"] = folder, ["files"] = created, ["skippedExisting"] = skipped, ["errors"] = errors,
                ["cancelled"] = cancellation.IsCancellationRequested,
            };
#endif
        }
    }
}
