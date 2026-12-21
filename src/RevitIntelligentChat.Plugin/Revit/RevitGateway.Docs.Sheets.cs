using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
        private static ElementId ResolveTitleBlockType(Document doc, JObject args)
        {
            var typeId = OptLong(args, "titleBlockTypeId");
            if (typeId.HasValue)
            {
                var byId = doc.GetElement(MakeId(typeId.Value)) as FamilySymbol;
                if (byId == null || byId.Category == null || IdValue(byId.Category.Id) != (long)(int)BuiltInCategory.OST_TitleBlocks)
                    throw new ToolFailure("Element " + typeId.Value + " is not a title block type.");
                return byId.Id;
            }
            var name = Str(args, "titleBlockName");
            var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
            if (all.Count == 0)
                throw new ToolFailure("No title blocks are loaded in the project. Load a title block family via load_family.");
            if (string.IsNullOrWhiteSpace(name))
                return all[0].Id;
            var exact = all.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals((t.Family != null ? t.Family.Name : "") + ": " + t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact.Id;
            var partial = all.Where(t => (t.Name ?? "").IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1)
                return partial[0].Id;
            throw new ToolFailure("Title block type «" + name + "» " + (partial.Count == 0 ? "not found." : "is ambiguous: " + string.Join(", ", partial.Take(8).Select(t => t.Name))));
        }

        // ---- create_sheets ----

        private RevitWritePlan PrepareCreateSheets(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "sheets").ToList();
            if (items.Count == 0) throw new ToolFailure("No sheets (sheets) specified.");
            var payloadItems = new JArray();
            var lines = new List<string>();
            var existingNumbers = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Select(s => s.SheetNumber ?? ""), StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var number = RequiredStr(item, "number");
                var name = RequiredStr(item, "name");
                if (existingNumbers.Contains(number))
                    throw new ToolFailure("A sheet with number «" + number + "» already exists in the project.");
                ElementId titleBlockId;
                if (item["titleBlockTypeId"] != null && item["titleBlockTypeId"].Type == JTokenType.Integer && item["titleBlockTypeId"].Value<long>() == -1)
                    titleBlockId = ElementId.InvalidElementId;
                else
                    titleBlockId = ResolveTitleBlockType(doc, item);
                var titleBlock = titleBlockId == ElementId.InvalidElementId ? null : doc.GetElement(titleBlockId) as FamilySymbol;
                payloadItems.Add(new JObject { ["number"] = number, ["name"] = name, ["titleBlockTypeId"] = IdValue(titleBlockId) });
                lines.Add("Sheet " + number + " «" + name + "», title block «" + (titleBlock?.Name ?? "none") + "»");
            }
            return Plan("Create sheets: " + payloadItems.Count, lines, new JObject { ["sheets"] = payloadItems });
        }

        private JObject ApplyCreateSheets(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var items = (payload["sheets"] as JArray) ?? new JArray();
            var created = new JArray();
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: create sheets", () =>
            {
                foreach (JObject item in items)
                {
                    try
                    {
                        var tbTid = MakeId((long)item["titleBlockTypeId"]);
                        var sheet = ViewSheet.Create(doc, IdValue(tbTid) == -1 ? ElementId.InvalidElementId : tbTid);
                        if (sheet == null)
                        {
                            problems.Add(new JObject { ["number"] = (string)item["number"], ["reason"] = "Revit did not create the sheet" });
                            continue;
                        }
                        var number = (string)item["number"];
                        if (!string.Equals(sheet.SheetNumber ?? "", number, StringComparison.OrdinalIgnoreCase))
                            sheet.SheetNumber = number;
                        var name = (string)item["name"];
                        if (!string.Equals(sheet.Name ?? "", name, StringComparison.Ordinal))
                            sheet.Name = name;
                        created.Add(new JObject { ["id"] = IdValue(sheet.Id), ["number"] = sheet.SheetNumber ?? "", ["name"] = sheet.Name ?? "" });
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["number"] = (string)item["number"], ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // ---- update_sheets ----

        private RevitWritePlan PrepareUpdateSheets(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "sheets").ToList();
            if (items.Count == 0) throw new ToolFailure("No sheets (sheets) specified.");
            var payloadItems = new JArray();
            var lines = new List<string>();
            foreach (var item in items)
            {
                var id = OptLong(item, "sheetId");
                if (!id.HasValue) throw new ToolFailure("Sheet is missing sheetId.");
                var sheet = doc.GetElement(MakeId(id.Value)) as ViewSheet;
                if (sheet == null) throw new ToolFailure("Sheet with id " + id.Value + " not found.");
                var number = Str(item, "number");
                var name = Str(item, "name");
                if (string.IsNullOrWhiteSpace(number) && string.IsNullOrWhiteSpace(name))
                    throw new ToolFailure("No new number or name specified for sheet " + id.Value + ".");
                var entry = new JObject { ["sheetId"] = id.Value };
                var changes = new List<string>();
                if (!string.IsNullOrWhiteSpace(number) && number != sheet.SheetNumber) { entry["number"] = number; changes.Add("number «" + sheet.SheetNumber + "» → «" + number + "»"); }
                if (!string.IsNullOrWhiteSpace(name) && name != sheet.Name) { entry["name"] = name; changes.Add("name «" + sheet.Name + "» → «" + name + "»"); }
                if (changes.Count > 0)
                {
                    payloadItems.Add(entry);
                    lines.Add("Sheet «" + sheet.SheetNumber + " " + sheet.Name + "»: " + string.Join(", ", changes));
                }
            }
            if (payloadItems.Count == 0)
                return Plan("Modify sheets", new[] { "No changes." }, new JObject(), "Sheet numbers and names already match the specified values.");
            return Plan("Modify sheets: " + payloadItems.Count, lines, new JObject { ["sheets"] = payloadItems });
        }

        private JObject ApplyUpdateSheets(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var items = (payload["sheets"] as JArray) ?? new JArray();
            var changed = new JArray();
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: update sheets", () =>
            {
                foreach (JObject item in items)
                {
                    var sheet = doc.GetElement(MakeId((long)item["sheetId"])) as ViewSheet;
                    if (sheet == null) { problems.Add(new JObject { ["sheetId"] = item["sheetId"], ["reason"] = "sheet not found" }); continue; }
                    try
                    {
                        if (item["number"] != null) sheet.SheetNumber = (string)item["number"];
                        if (item["name"] != null) sheet.Name = (string)item["name"];
                        changed.Add(new JObject { ["id"] = IdValue(sheet.Id), ["number"] = sheet.SheetNumber ?? "", ["name"] = sheet.Name ?? "" });
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["sheetId"] = item["sheetId"], ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = changed.Count > 0, ["changed"] = changed };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // ---- duplicate_sheets ----

        private static BoundingBoxXYZ SheetViewportBounds(Document doc, ViewSheet sheet) =>
            TrySheetViewportBounds(doc, sheet) ??
            new BoundingBoxXYZ { Min = new XYZ(0, 0, 0), Max = new XYZ(FromMm(420), FromMm(297), 0) };

        private static BoundingBoxXYZ TrySheetViewportBounds(Document doc, ViewSheet sheet)
        {
            try
            {
                var titleBlock = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstElement();
                var bb = titleBlock?.get_BoundingBox(sheet);
                if (bb != null && Math.Abs(bb.Max.X - bb.Min.X) > 1e-3 && Math.Abs(bb.Max.Y - bb.Min.Y) > 1e-3)
                    return bb;
            }
            catch (Exception)
            {
            }
            return null;
        }

        private RevitWritePlan PrepareDuplicateSheets(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var ids = RequiredIds(args, "sheetIds");
            var sheets = new List<ViewSheet>();
            foreach (var id in ids)
            {
                var sheet = doc.GetElement(MakeId(id)) as ViewSheet;
                if (sheet == null) throw new ToolFailure("Sheet with id " + id + " not found.");
                sheets.Add(sheet);
            }
            var copies = Math.Max(1, Math.Min(50, Int(args, "copies", 1)));
            var lines = new List<string>
            {
                "Sheets: " + sheets.Count + ", copies per sheet: " + copies,
                "Views: " + (Bool(args, "duplicateViews", true) ? "duplicate with detailing" : "place the same views on new sheets"),
            };
            lines.AddRange(sheets.Take(5).Select(s => "Sheet «" + s.SheetNumber + " " + s.Name + "»"));
            return Plan("Duplicate sheets: " + (sheets.Count * copies), lines, new JObject
            {
                ["sheetIds"] = ToJArray(sheets.Select(s => IdValue(s.Id))),
                ["copies"] = copies,
                ["duplicateViews"] = Bool(args, "duplicateViews", true),
                ["numberPrefix"] = Str(args, "numberPrefix", "") ?? "",
                ["numberSuffix"] = Str(args, "numberSuffix", "") ?? "",
                ["viewNameSuffix"] = Str(args, "viewNameSuffix", "") ?? "",
            });
        }

        private static bool IsBuiltInParameter(Parameter parameter)
        {
            var definition = parameter?.Definition as InternalDefinition;
            return definition != null && definition.BuiltInParameter != BuiltInParameter.INVALID;
        }

        private static void CopyWritableParameters(Element source, Element target)
        {
            if (source == null || target == null) return;
            foreach (Parameter src in source.Parameters)
            {
                // Built-in sheet parameters (number, name, dates, signatures) belong to the sheet, not the title block:
                // copying them, for example, attempts to overwrite another sheet's Sheet Number and rolls back the transaction.
                // Copy only custom title block parameters.
                if (src?.Definition == null || src.IsReadOnly || IsBuiltInParameter(src)) continue;
                var tgt = target.LookupParameter(src.Definition.Name);
                if (tgt == null || tgt.IsReadOnly) continue;
                try
                {
                    switch (src.StorageType)
                    {
                        case StorageType.String:
                            var s = src.AsString();
                            if (s != null) tgt.Set(s);
                            break;
                        case StorageType.Integer:
                            tgt.Set(src.AsInteger());
                            break;
                        case StorageType.Double:
                            tgt.Set(src.AsDouble());
                            break;
                        case StorageType.ElementId:
                            tgt.Set(src.AsElementId());
                            break;
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        private JObject ApplyDuplicateSheets(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var copies = (int)payload["copies"];
            var duplicateViews = payload["duplicateViews"] == null || (bool)payload["duplicateViews"];
            var numberPrefix = (string)payload["numberPrefix"] ?? "";
            var numberSuffix = (string)payload["numberSuffix"] ?? "";
            var viewNameSuffix = (string)payload["viewNameSuffix"] ?? "";
            var created = new JArray();
            var problems = new JArray();
            var usedNumbers = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Select(s => s.SheetNumber ?? ""), StringComparer.OrdinalIgnoreCase);
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: duplicate sheets", () =>
            {
                foreach (var sheetId in Ids(payload, "sheetIds"))
                {
                    var source = doc.GetElement(MakeId(sheetId)) as ViewSheet;
                    if (source == null) { problems.Add(new JObject { ["sheetId"] = sheetId, ["reason"] = "sheet not found" }); continue; }
                    try
                    {
                        var titleBlockInstance = new FilteredElementCollector(doc, source.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstElement();
                        var titleBlockTypeId = titleBlockInstance != null ? titleBlockInstance.GetTypeId() :
                            (new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilySymbol)).FirstElement()?.Id ?? ElementId.InvalidElementId);
                        if (titleBlockTypeId == ElementId.InvalidElementId)
                        {
                            problems.Add(new JObject { ["sheetId"] = sheetId, ["reason"] = "no title block type" });
                            continue;
                        }
                        var viewports = new FilteredElementCollector(doc, source.Id).OfClass(typeof(Viewport)).Cast<Viewport>()
                            .Select(vp => new { ViewId = vp.ViewId, Center = vp.GetBoxCenter() }).ToList();
                        // Internal schedules (title block revisions, keynote schedules) are not copied manually:
                        // the new title block creates them itself, and Revit does not allow adding them to a sheet.
                        var schedules = new FilteredElementCollector(doc, source.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                            .Where(si => !si.IsTitleblockRevisionSchedule)
                            .Where(si =>
                            {
                                var s = doc.GetElement(si.ScheduleId) as ViewSchedule;
                                return s != null && !s.IsInternalKeynoteSchedule;
                            })
                            .Select(si => new { ScheduleId = si.ScheduleId, Point = si.Point }).ToList();
                        for (var i = 0; i < copies; i++)
                        {
                            var baseNumber = numberPrefix + (source.SheetNumber ?? "") + numberSuffix + (copies > 1 || string.IsNullOrEmpty(numberSuffix) ? "-" + (i + 1) : "");
                            var number = baseNumber;
                            var bump = 2;
                            while (usedNumbers.Contains(number))
                                number = baseNumber + "-" + (bump++);
                            usedNumbers.Add(number);
                            var newSheet = ViewSheet.Create(doc, titleBlockTypeId);
                            if (newSheet == null) { problems.Add(new JObject { ["sheetId"] = sheetId, ["reason"] = "Revit did not create the sheet" }); continue; }
                            // Revit may have assigned a number through auto-numbering: setting the same number again
                            // raises the error «Sheet Number is already in use». Assign only if the number differs.
                            if (!string.Equals(newSheet.SheetNumber ?? "", number, StringComparison.OrdinalIgnoreCase))
                            {
                                try { newSheet.SheetNumber = number; } catch (Exception) { }
                            }
                            try { newSheet.Name = source.Name; } catch (Exception) { }
                            if (titleBlockInstance != null)
                            {
                                var newTitleBlock = new FilteredElementCollector(doc, newSheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstElement();
                                CopyWritableParameters(titleBlockInstance, newTitleBlock);
                            }
                            var newViewIds = new JArray();
                            foreach (var vp in viewports)
                            {
                                var view = doc.GetElement(vp.ViewId) as View;
                                if (view == null) continue;
                                var targetViewId = vp.ViewId;
                                if (duplicateViews && view.ViewType != ViewType.Legend)
                                {
                                    try
                                    {
                                        var dupId = view.Duplicate(ViewDuplicateOption.WithDetailing);
                                        var dup = doc.GetElement(dupId) as View;
                                        if (dup != null)
                                        {
                                            if (!string.IsNullOrEmpty(viewNameSuffix))
                                            {
                                                try { dup.Name = view.Name + viewNameSuffix; } catch (Exception) { }
                                            }
                                            targetViewId = dupId;
                                            newViewIds.Add(IdValue(dupId));
                                        }
                                    }
                                    catch (Exception)
                                    {
                                        targetViewId = vp.ViewId;
                                    }
                                }
                                try
                                {
                                    if (Viewport.CanAddViewToSheet(doc, newSheet.Id, targetViewId))
                                    {
                                        var newVp = Viewport.Create(doc, newSheet.Id, targetViewId, vp.Center);
                                        if (newVp != null && targetViewId != vp.ViewId)
                                            newViewIds.Add(IdValue(newVp.Id));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    problems.Add(new JObject { ["sheetId"] = sheetId, ["reason"] = "view not placed: " + ex.Message });
                                }
                            }
                            foreach (var si in schedules)
                            {
                                try { ScheduleSheetInstance.Create(doc, newSheet.Id, si.ScheduleId, si.Point); }
                                catch (Exception ex) { problems.Add(new JObject { ["sheetId"] = sheetId, ["reason"] = "schedule not placed: " + ex.Message }); }
                            }
                            created.Add(new JObject { ["sourceSheetId"] = sheetId, ["id"] = IdValue(newSheet.Id), ["number"] = newSheet.SheetNumber ?? "", ["name"] = newSheet.Name ?? "", ["newElements"] = newViewIds });
                        }
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["sheetId"] = sheetId, ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // ---- place_views_on_sheet / align_viewports ----

        private RevitWritePlan PreparePlaceViewsOnSheet(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var placements = Objects(args, "placements").ToList();
            if (placements.Count == 0) throw new ToolFailure("No placements (placements) specified.");
            var payloadItems = new JArray();
            var lines = new List<string>();
            foreach (var item in placements)
            {
                var sheetId = OptLong(item, "sheetId");
                var viewId = OptLong(item, "viewId");
                if (!sheetId.HasValue || !viewId.HasValue) throw new ToolFailure("Each placement must have sheetId and viewId.");
                var sheet = doc.GetElement(MakeId(sheetId.Value)) as ViewSheet;
                if (sheet == null) throw new ToolFailure("Sheet with id " + sheetId.Value + " not found.");
                var view = doc.GetElement(MakeId(viewId.Value)) as View;
                if (view == null) throw new ToolFailure("View with id " + viewId.Value + " not found.");
                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
                    throw new ToolFailure("View «" + view.Name + "» cannot be placed on sheet «" + sheet.SheetNumber + " " + sheet.Name + "» (already placed or incompatible view type).");
                var entry = new JObject { ["sheetId"] = sheetId.Value, ["viewId"] = viewId.Value };
                if (item["point"] != null && item["point"].Type != JTokenType.Null)
                {
                    ToXyz(item["point"]);
                    entry["point"] = item["point"].DeepClone();
                }
                payloadItems.Add(entry);
                lines.Add("View «" + view.Name + "» to sheet «" + sheet.SheetNumber + " " + sheet.Name + "»" + (entry["point"] != null ? " at point " + item["point"].ToString(Newtonsoft.Json.Formatting.None) : " (auto placement)"));
            }
            return Plan("Place views on sheets: " + payloadItems.Count, lines.Take(20), new JObject { ["placements"] = payloadItems });
        }

        private JObject ApplyPlaceViewsOnSheet(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var items = (payload["placements"] as JArray) ?? new JArray();
            var created = new JArray();
            var problems = new JArray();
            var affectedSheets = new HashSet<long>();
            var autoWarnings = new List<string>();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: place views on sheets", () =>
            {
                foreach (JObject item in items)
                {
                    try
                    {
                        var sheetId = (long)item["sheetId"];
                        var sheet = doc.GetElement(MakeId(sheetId)) as ViewSheet;
                        var viewId = MakeId((long)item["viewId"]);
                        if (sheet == null) { problems.Add(new JObject { ["reason"] = "sheet not found" }); continue; }
                        if (!Viewport.CanAddViewToSheet(doc, sheet.Id, viewId))
                        {
                            problems.Add(new JObject { ["sheetId"] = sheetId, ["viewId"] = item["viewId"], ["reason"] = "view cannot be placed on the sheet" });
                            continue;
                        }
                        var explicitPoint = item["point"] != null && item["point"].Type != JTokenType.Null;
                        var sheetBounds = SheetViewportBounds(doc, sheet);
                        XYZ point;
                        if (explicitPoint)
                            point = ToXyz(item["point"]);
                        else
                            point = new XYZ((sheetBounds.Min.X + sheetBounds.Max.X) / 2.0, (sheetBounds.Min.Y + sheetBounds.Max.Y) / 2.0, 0);
                        var vp = Viewport.Create(doc, sheet.Id, viewId, point);
                        if (vp == null)
                        {
                            problems.Add(new JObject { ["sheetId"] = sheetId, ["viewId"] = item["viewId"], ["reason"] = "Revit did not create the viewport" });
                            continue;
                        }
                        if (!explicitPoint)
                        {
                            try
                            {
                                var outline = vp.GetBoxOutline();
                                var width = outline.MaximumPoint.X - outline.MinimumPoint.X;
                                var height = outline.MaximumPoint.Y - outline.MinimumPoint.Y;
                                var margin = FromMm(5);
                                var gap = FromMm(5);
                                var minX = sheetBounds.Min.X + margin;
                                var maxX = sheetBounds.Max.X - margin;
                                var minY = sheetBounds.Min.Y + margin;
                                var maxY = sheetBounds.Max.Y - margin;
                                if (width > maxX - minX || height > maxY - minY)
                                {
                                    autoWarnings.Add("Viewport for view #" + item["viewId"] + " (" + Round(width * 304.8, 1) + " x " + Round(height * 304.8, 1) + " mm) does not fit inside sheet " + sheet.SheetNumber + "; placed at sheet center");
                                }
                                else
                                {
                                    var occupied = new List<BoundingBoxXYZ>();
                                    foreach (Viewport other in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
                                    {
                                        if (other.Id == vp.Id) continue;
                                        try
                                        {
                                            var oo = other.GetBoxOutline();
                                            if (oo == null) continue;
                                            occupied.Add(new BoundingBoxXYZ { Min = new XYZ(oo.MinimumPoint.X - gap, oo.MinimumPoint.Y - gap, 0), Max = new XYZ(oo.MaximumPoint.X + gap, oo.MaximumPoint.Y + gap, 0) });
                                        }
                                        catch (Exception)
                                        {
                                        }
                                    }
                                    var step = FromMm(10);
                                    XYZ target = null;
                                    for (var cy = maxY - height / 2.0; cy >= minY + height / 2.0 - 1e-9 && target == null; cy -= step)
                                    {
                                        for (var cx = minX + width / 2.0; cx <= maxX - width / 2.0 + 1e-9; cx += step)
                                        {
                                            var candidate = new BoundingBoxXYZ { Min = new XYZ(cx - width / 2.0, cy - height / 2.0, 0), Max = new XYZ(cx + width / 2.0, cy + height / 2.0, 0) };
                                            var blocked = false;
                                            foreach (var box in occupied)
                                            {
                                                if (Math.Min(candidate.Max.X, box.Max.X) - Math.Max(candidate.Min.X, box.Min.X) > 1e-6
                                                    && Math.Min(candidate.Max.Y, box.Max.Y) - Math.Max(candidate.Min.Y, box.Min.Y) > 1e-6)
                                                {
                                                    blocked = true;
                                                    break;
                                                }
                                            }
                                            if (!blocked) { target = new XYZ(cx, cy, 0); break; }
                                        }
                                    }
                                    if (target != null)
                                    {
                                        var current = vp.GetBoxCenter();
                                        var delta = new XYZ(target.X - current.X, target.Y - current.Y, 0);
                                        if (delta.GetLength() > 1e-6)
                                            ElementTransformUtils.MoveElement(doc, vp.Id, delta);
                                    }
                                    else
                                    {
                                        autoWarnings.Add("No free position found on sheet " + sheet.SheetNumber + " for view #" + item["viewId"] + "; placed at sheet center (may overlap)");
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                autoWarnings.Add("Auto placement warning for view #" + item["viewId"] + ": " + ex.Message);
                            }
                        }
                        affectedSheets.Add(sheetId);
                        created.Add(new JObject { ["viewportId"] = IdValue(vp.Id), ["sheetId"] = sheetId, ["viewId"] = (long)item["viewId"], ["center"] = PointJson(vp.GetBoxCenter()) });
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            warnings = warnings ?? new List<string>();
            warnings.AddRange(autoWarnings);
            foreach (var sid in affectedSheets)
            {
                try
                {
                    var sheet = doc.GetElement(MakeId(sid)) as ViewSheet;
                    if (sheet != null) warnings.AddRange(SheetLayoutWarnings(doc, sheet));
                }
                catch (Exception)
                {
                }
            }
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings.Distinct().ToList());
            return result;
        }

        private RevitWritePlan PrepareMoveSheetItems(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "items").ToList();
            if (items.Count == 0 || items.Count > 100) throw new ToolFailure("Specify between 1 and 100 sheet items.");
            var ids = new HashSet<long>();
            var payload = new JArray();
            var lines = new List<string>();
            foreach (var item in items)
            {
                var id = OptLong(item, "itemId");
                if (!id.HasValue || item["point"] == null) throw new ToolFailure("Each item requires itemId and point.");
                if (!ids.Add(id.Value)) throw new ToolFailure("Duplicate itemId: " + id.Value);
                var element = doc.GetElement(MakeId(id.Value));
                var viewport = element as Viewport;
                var schedule = element as ScheduleSheetInstance;
                if (viewport == null && schedule == null) throw new ToolFailure("Element " + id.Value + " is not a viewport or schedule instance.");
                if (schedule != null && schedule.IsTitleblockRevisionSchedule) throw new ToolFailure("Title block revision schedules cannot be moved with this tool.");
                var point = ToXyz(item["point"]);
                if (Math.Abs(point.Z) > 1e-9) throw new ToolFailure("A sheet point must have z=0.");
                var before = viewport != null ? viewport.GetBoxCenter() : schedule.Point;
                payload.Add(new JObject { ["itemId"] = id.Value, ["point"] = item["point"].DeepClone() });
                lines.Add((viewport != null ? "Viewport " : "Schedule ") + id.Value + ": " + PointJson(before).ToString(Newtonsoft.Json.Formatting.None) + " → " + PointJson(point).ToString(Newtonsoft.Json.Formatting.None) + " mm");
            }
            return Plan("Move sheet items: " + payload.Count, lines.Take(20), new JObject { ["items"] = payload });
        }

        private JObject ApplyMoveSheetItems(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var moved = new JArray();
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: move sheet items", () =>
            {
                foreach (JObject item in (JArray)payload["items"])
                {
                    var id = (long)item["itemId"];
                    using (var sub = new SubTransaction(doc))
                    {
                        sub.Start();
                        try
                        {
                            var element = doc.GetElement(MakeId(id));
                            var viewport = element as Viewport;
                            var schedule = element as ScheduleSheetInstance;
                            var point = ToXyz(item["point"]);
                            if (viewport != null) viewport.SetBoxCenter(point);
                            else if (schedule != null && !schedule.IsTitleblockRevisionSchedule) schedule.Point = point;
                            else throw new ToolFailure("Viewport or movable schedule instance not found.");
                            doc.Regenerate();
                            var actual = viewport != null ? viewport.GetBoxCenter() : schedule.Point;
                            if (actual.DistanceTo(point) > 1e-6) throw new ToolFailure("Revit did not place the item at the requested point.");
                            if (sub.Commit() != TransactionStatus.Committed) throw new ToolFailure("Revit rolled back this move.");
                            moved.Add(new JObject { ["itemId"] = id, ["point"] = PointJson(actual) });
                        }
                        catch (Exception ex)
                        {
                            if (sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                            problems.Add(new JObject { ["itemId"] = id, ["reason"] = ex.Message });
                        }
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = moved.Count > 0, ["moved"] = moved, ["problems"] = problems };
            AddWarnings(result, warnings);
            return result;
        }

        private RevitWritePlan PrepareAlignViewports(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var sheetId = OptLong(args, "sheetId");
            var sourceId = OptLong(args, "sourceViewportId");
            if (!sheetId.HasValue || !sourceId.HasValue) throw new ToolFailure("sheetId and sourceViewportId are required.");
            var sheet = doc.GetElement(MakeId(sheetId.Value)) as ViewSheet;
            if (sheet == null) throw new ToolFailure("Sheet with id " + sheetId.Value + " not found.");
            var source = doc.GetElement(MakeId(sourceId.Value)) as Viewport;
            if (source == null || source.SheetId != sheet.Id) throw new ToolFailure("Source viewport " + sourceId.Value + " not found on the sheet.");
            var targets = Ids(args, "targetViewportIds").Select(id => doc.GetElement(MakeId(id)) as Viewport).Where(v => v != null && v.SheetId == sheet.Id).ToList();
            if (targets.Count == 0) throw new ToolFailure("Target viewports (targetViewportIds) not found on the sheet.");
            var align = (RequiredStr(args, "align") ?? "").ToLowerInvariant();
            if (align != "left" && align != "right" && align != "top" && align != "bottom" && align != "centerhorizontal" && align != "centervertical" && align != "center")
                throw new ToolFailure("align must be left, right, top, bottom, centerHorizontal, centerVertical, or center.");
            return Plan("Align viewports: " + targets.Count, new[]
            {
                "Sheet «" + sheet.SheetNumber + " " + sheet.Name + "»",
                "Source viewport: #" + sourceId.Value + ", alignment: " + align,
                "Target viewports: " + string.Join(", ", targets.Select(t => "#" + IdValue(t.Id))),
            }, new JObject
            {
                ["sheetId"] = IdValue(sheet.Id),
                ["sourceViewportId"] = IdValue(source.Id),
                ["targetViewportIds"] = ToJArray(targets.Select(t => IdValue(t.Id))),
                ["align"] = align,
            });
        }

        private JObject ApplyAlignViewports(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var source = doc.GetElement(MakeId((long)payload["sourceViewportId"])) as Viewport;
            if (source == null) throw new ToolFailure("Source viewport not found.");
            var align = (string)payload["align"];
            var sourceCenter = source.GetBoxCenter();
            var moved = 0;
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: align viewports", () =>
            {
                foreach (var id in Ids(payload, "targetViewportIds"))
                {
                    var vp = doc.GetElement(MakeId(id)) as Viewport;
                    if (vp == null) continue;
                    var center = vp.GetBoxCenter();
                    var delta = XYZ.Zero;
                    if (align == "left") delta = new XYZ(sourceCenter.X - source.GetBoxOutline().MinimumPoint.X, 0, 0) - new XYZ(center.X - vp.GetBoxOutline().MinimumPoint.X, 0, 0);
                    else if (align == "right") delta = new XYZ(sourceCenter.X + source.GetBoxOutline().MaximumPoint.X - sourceCenter.X, 0, 0) - new XYZ(center.X + vp.GetBoxOutline().MaximumPoint.X - center.X, 0, 0);
                    else if (align == "top") delta = new XYZ(0, source.GetBoxOutline().MaximumPoint.Y - sourceCenter.Y - (vp.GetBoxOutline().MaximumPoint.Y - center.Y), 0);
                    else if (align == "bottom") delta = new XYZ(0, source.GetBoxOutline().MinimumPoint.Y - sourceCenter.Y - (vp.GetBoxOutline().MinimumPoint.Y - center.Y), 0);
                    else if (align == "centerhorizontal") delta = new XYZ(sourceCenter.X - center.X, 0, 0);
                    else if (align == "centervertical") delta = new XYZ(0, sourceCenter.Y - center.Y, 0);
                    else delta = sourceCenter - center;
                    if (delta.GetLength() > 1e-6)
                    {
                        ElementTransformUtils.MoveElement(doc, vp.Id, delta);
                        moved++;
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = moved > 0, ["moved"] = moved };
            AddWarnings(result, warnings);
            return result;
        }

        // ---- schedules ----

        private static Autodesk.Revit.DB.ScheduleFilterType MapScheduleFilterType(string op)
        {
            switch (NormalizeOp(op))
            {
                case "equals": return Autodesk.Revit.DB.ScheduleFilterType.Equal;
                case "not_equals": return Autodesk.Revit.DB.ScheduleFilterType.NotEqual;
                case "contains": return Autodesk.Revit.DB.ScheduleFilterType.Contains;
                case "not_contains": return Autodesk.Revit.DB.ScheduleFilterType.NotContains;
                case "starts_with": return Autodesk.Revit.DB.ScheduleFilterType.BeginsWith;
                case "ends_with": return Autodesk.Revit.DB.ScheduleFilterType.EndsWith;
                case "gt": return Autodesk.Revit.DB.ScheduleFilterType.GreaterThan;
                case "gte": return Autodesk.Revit.DB.ScheduleFilterType.GreaterThanOrEqual;
                case "lt": return Autodesk.Revit.DB.ScheduleFilterType.LessThan;
                case "lte": return Autodesk.Revit.DB.ScheduleFilterType.LessThanOrEqual;
                case "has_value": return Autodesk.Revit.DB.ScheduleFilterType.HasValue;
                case "no_value": return Autodesk.Revit.DB.ScheduleFilterType.HasNoValue;
                default: throw new ToolFailure("Unknown schedule filter condition: " + op);
            }
        }

        private static ScheduleFilter BuildScheduleFilter(ScheduleFieldId fieldId, string op, string value)
        {
            var type = MapScheduleFilterType(op);
            if (type == Autodesk.Revit.DB.ScheduleFilterType.HasValue || type == Autodesk.Revit.DB.ScheduleFilterType.HasNoValue)
                return new ScheduleFilter(fieldId, type);
            return new ScheduleFilter(fieldId, type, value ?? "");
        }

        private static ScheduleSortGroupField BuildScheduleSort(ScheduleFieldId fieldId, JObject item)
        {
            var sort = new ScheduleSortGroupField(fieldId);
            sort.SortOrder = item["descending"] != null && (bool)item["descending"] ? ScheduleSortOrder.Descending : ScheduleSortOrder.Ascending;
            if (item["header"] != null) sort.ShowHeader = (bool)item["header"];
            if (item["footer"] != null) sort.ShowFooter = (bool)item["footer"];
            return sort;
        }

        private static ScheduleField FindScheduleField(ScheduleDefinition definition, Document doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            for (var i = 0; i < definition.GetFieldCount(); i++)
            {
                var field = definition.GetField(i);
                if (field == null) continue;
                if (string.Equals(field.GetName() ?? "", name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(field.ColumnHeading ?? "", name, StringComparison.OrdinalIgnoreCase))
                    return field;
            }
            return null;
        }

        private static SchedulableField FindSchedulableField(ScheduleDefinition definition, Document doc, string name)
        {
            foreach (var field in definition.GetSchedulableFields())
            {
                if (string.Equals(field.GetName(doc) ?? "", name, StringComparison.OrdinalIgnoreCase))
                    return field;
            }
            return null;
        }

        private static ElementId ResolveScheduleCategoryId(Document doc, string text)
        {
            var raw = (text ?? "").Trim();
            if (raw.Length == 0 || string.Equals(raw, "multi", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase) || raw == "-1" || string.Equals(raw, "invalid", StringComparison.OrdinalIgnoreCase))
                return ElementId.InvalidElementId;
            long num;
            if (long.TryParse(raw, out num))
            {
                if (num == -1 || num == -100) return ElementId.InvalidElementId;
                if (num < 0 && Enum.IsDefined(typeof(BuiltInCategory), (int)num))
                    return CategoryId(doc, (BuiltInCategory)(int)num);
                return new ElementId((int)num);
            }
            BuiltInCategory bic;
            if (TryResolveCategory(doc, raw, out bic))
                return CategoryId(doc, bic);
            throw new ToolFailure("Category <" + raw + "> was not found.");
        }

        private static ScheduleFieldType? ParseScheduleFieldType(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            ScheduleFieldType ft;
            if (Enum.TryParse(text.Trim(), true, out ft)) return ft;
            return null;
        }

        private static SchedulableField FindSchedulableForSpec(ScheduleDefinition definition, Document doc, JObject spec, out string reason)
        {
            reason = "";
            var name = Str(spec, "name") ?? "";
            if (string.IsNullOrWhiteSpace(name)) name = Str(spec, "parameterName") ?? "";
            long? paramId = OptLong(spec, "paramId");
            var wantedType = ParseScheduleFieldType(Str(spec, "fieldType"));
            var all = new List<SchedulableField>();
            foreach (var sf in definition.GetSchedulableFields()) all.Add(sf);
            Func<SchedulableField, string> nm = sf => { try { return sf.GetName(doc) ?? ""; } catch (Exception) { return ""; } };
            Func<SchedulableField, int> pid = sf => { try { return sf.ParameterId != null ? (int)IdValue(sf.ParameterId) : 0; } catch (Exception) { return 0; } };
            Func<SchedulableField, ScheduleFieldType> ft = sf => { try { return sf.FieldType; } catch (Exception) { return ScheduleFieldType.Instance; } };
            var matches = new List<SchedulableField>();
            if (!string.IsNullOrWhiteSpace(name))
            {
                matches = all.Where(sf => string.Equals(nm(sf).Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count > 1 && wantedType.HasValue)
                {
                    var typed = matches.Where(sf => ft(sf) == wantedType.Value).ToList();
                    if (typed.Count > 0) matches = typed;
                }
                if (matches.Count > 1 && paramId.HasValue && paramId.Value < 0)
                {
                    var same = matches.Where(sf => pid(sf) == paramId.Value).ToList();
                    if (same.Count > 0) matches = same;
                }
            }
            if (matches.Count == 0 && paramId.HasValue && paramId.Value < 0)
            {
                matches = all.Where(sf => pid(sf) == paramId.Value).ToList();
                if (matches.Count > 1 && wantedType.HasValue)
                {
                    var typed = matches.Where(sf => ft(sf) == wantedType.Value).ToList();
                    if (typed.Count > 0) matches = typed;
                }
            }
            if (matches.Count == 0)
            {
                reason = "Field <" + (name.Length > 0 ? name : ("paramId " + (paramId.HasValue ? paramId.Value.ToString() : ""))) + "> (" + (wantedType.HasValue ? wantedType.Value.ToString() : "any") + ") is not available for this schedule.";
                return null;
            }
            if (wantedType.HasValue)
            {
                var exact = matches.FirstOrDefault(sf => ft(sf) == wantedType.Value);
                if (exact != null) return exact;
            }
            return matches[0];
        }

        private static void TryApplyFieldProperty(Action action, JArray problems, string what)
        {
            try { action(); }
            catch (Exception ex) { problems.Add(new JObject { ["what"] = what, ["reason"] = ex.Message }); }
        }

        private static void ApplyScheduleFieldProperties(Document doc, ScheduleField field, JObject spec, JArray problems)
        {
            if (field == null || spec == null) return;
            var heading = Str(spec, "columnHeading");
            if (!string.IsNullOrEmpty(heading) && !string.Equals(field.ColumnHeading ?? "", heading, StringComparison.Ordinal))
                TryApplyFieldProperty(() => field.ColumnHeading = heading, problems, "columnHeading");
            if (spec["hidden"] != null && spec["hidden"].Type == JTokenType.Boolean)
            {
                var hidden = (bool)spec["hidden"];
                TryApplyFieldProperty(() => field.IsHidden = hidden, problems, "hidden");
            }
            var disp = Str(spec, "displayType");
            ScheduleFieldDisplayType dpt;
            if (!string.IsNullOrWhiteSpace(disp) && Enum.TryParse(disp, true, out dpt))
                TryApplyFieldProperty(() => { if (field.DisplayType != dpt) field.DisplayType = dpt; }, problems, "displayType");
            var align = Str(spec, "align");
            ScheduleHorizontalAlignment hal;
            if (!string.IsNullOrWhiteSpace(align) && Enum.TryParse(align, true, out hal))
                TryApplyFieldProperty(() => { if (field.HorizontalAlignment != hal) field.HorizontalAlignment = hal; }, problems, "align");
            var hd = Str(spec, "headingOrient");
            ScheduleHeadingOrientation ho;
            if (!string.IsNullOrWhiteSpace(hd) && Enum.TryParse(hd, true, out ho))
                TryApplyFieldProperty(() => { if (field.HeadingOrientation != ho) field.HeadingOrientation = ho; }, problems, "headingOrient");
            var sw = OptNum(spec, "sheetWidthMm");
            if (sw.HasValue && sw.Value > 0.05)
                TryApplyFieldProperty(() => { if (Math.Abs(field.SheetColumnWidth - FromMm(sw.Value)) > 1e-5) field.SheetColumnWidth = FromMm(sw.Value); }, problems, "sheetWidthMm");
            var gw = OptNum(spec, "gridWidthMm");
            if (gw.HasValue && gw.Value > 0.05)
                TryApplyFieldProperty(() => { if (Math.Abs(field.GridColumnWidth - FromMm(gw.Value)) > 1e-5) field.GridColumnWidth = FromMm(gw.Value); }, problems, "gridWidthMm");
            if (spec["totalByAssembly"] != null && spec["totalByAssembly"].Type == JTokenType.Boolean)
            {
                var tba = (bool)spec["totalByAssembly"];
                if (tba) TryApplyFieldProperty(() => field.TotalByAssemblyType = tba, problems, "totalByAssembly");
            }
#if REVIT2022_OR_LATER
            var mv = Str(spec, "multiDisp");
            ScheduleFieldMultipleValuesDisplayType mvd;
            if (!string.IsNullOrWhiteSpace(mv) && Enum.TryParse(mv, true, out mvd))
                TryApplyFieldProperty(() => { if (field.MultipleValuesDisplayType != mvd) field.MultipleValuesDisplayType = mvd; }, problems, "multiDisp");
            var mvc = Str(spec, "multiCustom");
            if (!string.IsNullOrEmpty(mvc))
                TryApplyFieldProperty(() => field.MultipleValuesCustomText = mvc, problems, "multiCustom");
#endif
            if (spec["fmt"] is JObject fmtObj)
            {
                TryApplyFieldProperty(() =>
                {
                    var fo = field.GetFormatOptions();
                    if (fo == null) return;
                    var useDefault = fmtObj["useDefault"] != null ? (bool)fmtObj["useDefault"] : false;
                    fo.UseDefault = useDefault;
                    if (useDefault) { field.SetFormatOptions(fo); return; }
                    if (fmtObj["accuracy"] != null) fo.Accuracy = (double)fmtObj["accuracy"];
                    if (fmtObj["digitGrouping"] != null) fo.UseDigitGrouping = (bool)fmtObj["digitGrouping"];
                    if (fmtObj["suppressTrailing"] != null) fo.SuppressTrailingZeros = (bool)fmtObj["suppressTrailing"];
                    if (fmtObj["suppressLeading"] != null) fo.SuppressLeadingZeros = (bool)fmtObj["suppressLeading"];
                    if (fmtObj["suppressSpaces"] != null) fo.SuppressSpaces = (bool)fmtObj["suppressSpaces"];
                    if (fmtObj["plusPrefix"] != null) fo.UsePlusPrefix = (bool)fmtObj["plusPrefix"];
                    var rm = Str(fmtObj, "rounding");
                    RoundingMethod rmVal;
                    if (!string.IsNullOrWhiteSpace(rm) && Enum.TryParse(rm, true, out rmVal)) fo.RoundingMethod = rmVal;
                    field.SetFormatOptions(fo);
                }, problems, "format");
            }
        }

        private static ScheduleField AddScheduleFieldFromSpec(Document doc, ScheduleDefinition definition, JObject spec, JArray problems)
        {
            if (spec == null) return null;
            var fieldTypeText = Str(spec, "fieldType") ?? "";
            if (string.Equals(fieldTypeText, "Formula", StringComparison.OrdinalIgnoreCase) || (spec["isCalculated"] != null && spec["isCalculated"].Type == JTokenType.Boolean && (bool)spec["isCalculated"]))
                throw new ToolFailure("Calculated fields (Formula) cannot be created through the Revit API.");
            if (spec["combined"] is JArray comb && comb.Count > 0)
            {
                var list = new List<TableCellCombinedParameterData>();
                string ignoreReason = "";
                foreach (JObject c in comb)
                {
                    var pname = Str(c, "paramName") ?? "";
                    var ppid = OptLong(c, "paramId");
                    ElementId paramId = null;
                    SchedulableField target = null;
                    if (!string.IsNullOrWhiteSpace(pname))
                        target = FindSchedulableForSpec(definition, doc, new JObject { ["name"] = pname, ["paramId"] = ppid.HasValue ? (JToken)ppid.Value : null, ["fieldType"] = Str(c, "fieldType") ?? "" }, out ignoreReason);
                    if (target == null && ppid.HasValue)
                    {
                        var found = FindSchedulableForSpec(definition, doc, new JObject { ["paramId"] = ppid.Value, ["name"] = pname, ["fieldType"] = Str(c, "fieldType") ?? "" }, out ignoreReason);
                        target = found;
                    }
                    if (target != null) paramId = target.ParameterId;
                    else if (ppid.HasValue && ppid.Value < 0) paramId = new ElementId((int)ppid.Value);
                    else throw new ToolFailure("Combined parameter field <" + pname + "> is not available for this schedule.");
                    var data = TableCellCombinedParameterData.Create();
                    data.ParamId = paramId;
                    var catId = OptLong(c, "categoryId");
                    data.CategoryId = new ElementId((int)(catId.HasValue ? catId.Value : -100));
                    data.Separator = Str(c, "separator") ?? "";
                    data.Prefix = Str(c, "prefix") ?? "";
                    data.Suffix = Str(c, "suffix") ?? "";
                    list.Add(data);
                }
                var heading = Str(spec, "columnHeading");
                if (string.IsNullOrWhiteSpace(heading)) heading = Str(spec, "name") ?? "Combined";
                var index = definition.GetFieldCount();
                var combinedField = definition.InsertCombinedParameterField(list, heading, index);
                if (combinedField == null) throw new ToolFailure("Revit did not create combined parameter field <" + heading + ">.");
                ApplyScheduleFieldProperties(doc, combinedField, spec, problems);
                return combinedField;
            }
            var sf = FindSchedulableForSpec(definition, doc, spec, out string reason);
            if (sf == null) throw new ToolFailure(reason);
            ScheduleField field = null;
            try { field = definition.InsertField(sf, definition.GetFieldCount()); }
            catch (Exception)
            {
                var sfName = "";
                try { sfName = sf.GetName(doc) ?? ""; } catch (Exception) { }
                foreach (var fid in definition.GetFieldOrder())
                {
                    var existing = definition.GetField(fid);
                    if (existing == null) continue;
                    string ename = "";
                    try { ename = existing.GetName() ?? ""; } catch (Exception) { }
                    var sameParam = false;
                    try { sameParam = existing.HasSchedulableField && existing.ParameterId != null && sf.ParameterId != null && IdValue(existing.ParameterId) == IdValue(sf.ParameterId); } catch (Exception) { }
                    if (sameParam || (existing.FieldType == sf.FieldType && string.Equals(ename.Trim(), sfName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        field = existing;
                        break;
                    }
                }
                if (field == null) throw;
            }
            if (field == null) throw new ToolFailure("Revit did not add schedule field <" + (Str(spec, "name") ?? "") + ">.");
            ApplyScheduleFieldProperties(doc, field, spec, problems);
            return field;
        }

        private static ScheduleField ResolveScheduleFieldForSpec(ScheduleDefinition definition, JObject spec)
        {
            var name = Str(spec, "field");
            if (string.IsNullOrWhiteSpace(name)) name = Str(spec, "fieldName") ?? "";
            var wantedType = ParseScheduleFieldType(Str(spec, "fieldType"));
            var occurrence = OptInt(spec, "fieldOccurrence") ?? 0;
            var matches = new List<ScheduleField>();
            foreach (var fid in definition.GetFieldOrder())
            {
                var f = definition.GetField(fid);
                if (f == null) continue;
                string fname;
                try { fname = f.GetName() ?? ""; } catch (Exception) { continue; }
                if (!string.Equals(fname.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (wantedType.HasValue && f.FieldType != wantedType.Value) continue;
                matches.Add(f);
            }
            if (matches.Count == 0)
            {
                foreach (var fid in definition.GetFieldOrder())
                {
                    var f = definition.GetField(fid);
                    if (f == null) continue;
                    string fname;
                    try { fname = f.GetName() ?? ""; } catch (Exception) { continue; }
                    if (string.Equals(fname.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) matches.Add(f);
                }
            }
            if (matches.Count == 0) return null;
            return matches[Math.Min(Math.Max(occurrence, 0), matches.Count - 1)];
        }

        private static ScheduleFilterType MapScheduleFilterTypeEx(string op)
        {
            if (!string.IsNullOrWhiteSpace(op))
            {
                ScheduleFilterType direct;
                if (Enum.TryParse(op.Trim(), true, out direct) && direct != ScheduleFilterType.Invalid) return direct;
            }
            var n = NormalizeOp(op ?? "");
            if (n == "has_parameter") return ScheduleFilterType.HasParameter;
            if (n == "not_begins_with") return ScheduleFilterType.NotBeginsWith;
            if (n == "not_ends_with") return ScheduleFilterType.NotEndsWith;
            return MapScheduleFilterType(op);
        }

        private static ScheduleFilter BuildScheduleFilterEx(Document doc, ScheduleField field, JObject item)
        {
            var type = MapScheduleFilterTypeEx(Str(item, "filterType") ?? Str(item, "op") ?? "equals");
            if (type == ScheduleFilterType.HasValue || type == ScheduleFilterType.HasNoValue || type == ScheduleFilterType.HasParameter)
                return new ScheduleFilter(field.FieldId, type);
            var kind = (Str(item, "valKind") ?? "").ToLowerInvariant();
            var token = item["value"];
            if (kind.Length == 0)
            {
                if (token == null || token.Type == JTokenType.Null) return new ScheduleFilter(field.FieldId, type);
                if (token.Type == JTokenType.Integer) kind = "int";
                else if (token.Type == JTokenType.Float) kind = "double";
                else if (token.Type == JTokenType.Boolean) kind = "int";
                else kind = "string";
            }
            if (kind == "null") return new ScheduleFilter(field.FieldId, type);
            if (kind == "string") return new ScheduleFilter(field.FieldId, type, token != null ? token.ToString() : "");
            if (kind == "int") return new ScheduleFilter(field.FieldId, type, token != null ? token.Value<int>() : 0);
            if (kind == "double") return new ScheduleFilter(field.FieldId, type, token != null ? token.Value<double>() : 0.0);
            if (kind == "elemid") return new ScheduleFilter(field.FieldId, type, new ElementId(token != null ? token.Value<int>() : -1));
            throw new ToolFailure("Unknown schedule filter value kind: " + kind);
        }

        private static ScheduleSortGroupField BuildScheduleSortEx(ScheduleField field, JObject item)
        {
            var sort = new ScheduleSortGroupField(field.FieldId);
            var order = Str(item, "sortOrder");
            if (!string.IsNullOrWhiteSpace(order))
            {
                ScheduleSortOrder so;
                if (Enum.TryParse(order, true, out so)) sort.SortOrder = so;
            }
            else if (item["descending"] != null && (bool)item["descending"]) sort.SortOrder = ScheduleSortOrder.Descending;
            if (item["showHeader"] != null) sort.ShowHeader = (bool)item["showHeader"];
            else if (item["header"] != null) sort.ShowHeader = (bool)item["header"];
            if (item["showBlankLine"] != null) sort.ShowBlankLine = (bool)item["showBlankLine"];
            if (item["showFooter"] != null) sort.ShowFooter = (bool)item["showFooter"];
            else if (item["footer"] != null) sort.ShowFooter = (bool)item["footer"];
            if (sort.ShowFooter)
            {
                if (item["showFooterTitle"] != null) sort.ShowFooterTitle = (bool)item["showFooterTitle"];
                if (item["showFooterCount"] != null) sort.ShowFooterCount = (bool)item["showFooterCount"];
            }
            return sort;
        }

        private static void ApplyScheduleProperties(Document doc, ViewSchedule schedule, JObject payload, JArray problems)
        {
            var definition = schedule.Definition;
            Action<Action, string> safe = (a, what) => TryApplyFieldProperty(a, problems, "schedule." + what);
            if (payload["itemized"] != null) { var v = (bool)payload["itemized"]; safe(() => definition.IsItemized = v, "itemized"); }
            if (payload["showTitle"] != null) { var v = (bool)payload["showTitle"]; safe(() => definition.ShowTitle = v, "showTitle"); }
            if (payload["showHeaders"] != null) { var v = (bool)payload["showHeaders"]; safe(() => definition.ShowHeaders = v, "showHeaders"); }
            if (payload["showGridLines"] != null) { var v = (bool)payload["showGridLines"]; safe(() => definition.ShowGridLines = v, "showGridLines"); }
            if (payload["showGrandTotal"] != null) { var v = (bool)payload["showGrandTotal"]; safe(() => definition.ShowGrandTotal = v, "showGrandTotal"); }
            if (definition.ShowGrandTotal)
            {
                if (payload["showGrandTotalTitle"] != null) { var v = (bool)payload["showGrandTotalTitle"]; safe(() => definition.ShowGrandTotalTitle = v, "showGrandTotalTitle"); }
                if (payload["showGrandTotalCount"] != null) { var v = (bool)payload["showGrandTotalCount"]; safe(() => definition.ShowGrandTotalCount = v, "showGrandTotalCount"); }
                var gtt = Str(payload, "grandTotalTitle");
                if (gtt != null) safe(() => definition.GrandTotalTitle = gtt, "grandTotalTitle");
            }
            if (payload["includeLinks"] != null)
            {
                var v = (bool)payload["includeLinks"];
                safe(() => { if (definition.CanIncludeLinkedFiles()) definition.IncludeLinkedFiles = v; }, "includeLinks");
            }
#if REVIT2022_OR_LATER
            if (payload["striped"] != null) { var v = (bool)payload["striped"]; safe(() => schedule.HasStripedRows = v, "striped"); }
            if (payload["stripedOnSheets"] != null) { var v = (bool)payload["stripedOnSheets"]; safe(() => schedule.UseStripedRowsOnSheets = v, "stripedOnSheets"); }
#endif
#if !REVIT2025_OR_LATER
            var irh = OptNum(payload, "imageRowHeightMm");
            if (irh.HasValue && irh.Value > 0) safe(() => schedule.ImageRowHeight = FromMm(irh.Value), "imageRowHeightMm");
#endif
            var body = Str(payload, "bodyTextType");
            if (!string.IsNullOrWhiteSpace(body)) safe(() => schedule.BodyTextTypeId = ScheduleTextTypeId(doc, schedule, body, "body text"), "bodyTextType");
            var header = Str(payload, "headerTextType");
            if (!string.IsNullOrWhiteSpace(header)) safe(() => schedule.HeaderTextTypeId = ScheduleTextTypeId(doc, schedule, header, "header text"), "headerTextType");
            var title = Str(payload, "titleTextType");
            if (!string.IsNullOrWhiteSpace(title)) safe(() => schedule.TitleTextTypeId = ScheduleTextTypeId(doc, schedule, title, "title text"), "titleTextType");
            if (payload["columnWidths"] is JArray widths && widths.Count > 0)
            {
                safe(() =>
                {
                    var table = schedule.GetTableData();
                    foreach (var section in new[] { SectionType.Body, SectionType.Header })
                    {
                        var data = table.GetSectionData(section);
                        if (data == null) continue;
                        for (var i = 0; i < widths.Count && i < data.NumberOfColumns; i++)
                            data.SetColumnWidth(i, FromMm(widths[i].Value<double>()));
                    }
                }, "columnWidths");
            }
        }

        private RevitWritePlan PrepareCreateSchedule(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var name = RequiredStr(args, "name");
            var categoryText = Str(args, "category") ?? "";
            var type = (Str(args, "scheduleType", "regular") ?? "regular").ToLowerInvariant();
            if (type != "regular" && type != "materialtakeoff" && type != "key" && type != "viewlist" && type != "sheetlist" && type != "keynotelegend" && type != "noteblock")
                throw new ToolFailure("scheduleType must be regular, materialTakeOff, key, viewList, sheetList, keynoteLegend, or noteBlock.");
            var fields = args["fields"] as JArray;
            if (fields == null || fields.Count == 0)
            {
                if (!Bool(args, "asTemplate", false))
                    throw new ToolFailure("Specify fields - field specs from list_schedulable_fields.");
            }
            var filters = Objects(args, "filters").ToList();
            var sorts = Objects(args, "sort").ToList();
            var lines = new List<string>
            {
                "Schedule <" + name + "> (" + type + ") for category " + (categoryText.Length > 0 ? categoryText : "multi"),
                "Fields: " + (fields != null ? fields.Count : 0),
            };
            if (filters.Count > 0) lines.Add("Filters: " + filters.Count);
            if (sorts.Count > 0) lines.Add("Sorting/grouping: " + sorts.Count);
            if (Bool(args, "asTemplate", false)) lines.Add("Create as view template: yes");
            var payload = (JObject)args.DeepClone();
            payload.Remove("dryRun");
            payload["category"] = categoryText;
            payload["scheduleType"] = type;
            if (type == "noteblock")
            {
                Family family = null;
                var familyId = OptLong(args, "noteBlockFamilyId");
                var familyName = Str(args, "noteBlockFamilyName");
                if (familyId.HasValue) family = doc.GetElement(MakeId(familyId.Value)) as Family;
                else if (!string.IsNullOrWhiteSpace(familyName))
                    family = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => string.Equals(f.Name ?? "", familyName, StringComparison.OrdinalIgnoreCase));
                if (family == null) throw new ToolFailure("noteBlock schedule requires noteBlockFamilyId or noteBlockFamilyName of a loaded note block family (a generic annotation family).");
                payload["familyId"] = IdValue(family.Id);
                lines.Add("Note block family: «" + (family.Name ?? "") + "» (#" + IdValue(family.Id) + ")");
            }
            if (fields != null) payload["fields"] = fields.DeepClone();
            payload["filters"] = new JArray(filters.Select(f => f.DeepClone()));
            payload["sort"] = new JArray(sorts.Select(f => f.DeepClone()));
            return Plan("Create schedule <" + name + ">", lines, payload);
        }

        private JObject ApplyCreateSchedule(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var lenient = payload["lenient"] != null && payload["lenient"].Type == JTokenType.Boolean && (bool)payload["lenient"];
            var problems = new JArray();
            long scheduleId = -1;
            string finalName = "";
            int fieldCount = 0;
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: create schedule", () =>
            {
                var scheduleType = (string)payload["scheduleType"];
                ViewSchedule schedule;
                try
                {
                    if (scheduleType == "noteblock")
                    {
                        schedule = ViewSchedule.CreateNoteBlock(doc, MakeId((long)payload["familyId"]));
                    }
                    else
                    {
                    var categoryId = ResolveScheduleCategoryId(doc, (string)payload["category"]);
                    if (scheduleType == "materialtakeoff") schedule = ViewSchedule.CreateMaterialTakeoff(doc, categoryId);
                    else if (scheduleType == "key") schedule = ViewSchedule.CreateKeySchedule(doc, categoryId);
                    else if (scheduleType == "viewlist") schedule = ViewSchedule.CreateViewList(doc);
                    else if (scheduleType == "sheetlist") schedule = ViewSchedule.CreateSheetList(doc);
                    else if (scheduleType == "keynotelegend") schedule = ViewSchedule.CreateKeynoteLegend(doc);
                    else if (categoryId != null && IdValue(categoryId) == (long)(int)BuiltInCategory.OST_Areas)
                    {
                        ElementId schemeId = ElementId.InvalidElementId;
                        var schemeIdArg = OptLong(payload, "areaSchemeId");
                        var schemeName = Str(payload, "areaScheme");
                        if (schemeIdArg.HasValue) schemeId = MakeId(schemeIdArg.Value);
                        else if (!string.IsNullOrWhiteSpace(schemeName))
                        {
                            foreach (var a in new FilteredElementCollector(doc).WhereElementIsNotElementType().OfType<AreaScheme>())
                                if (string.Equals(a.Name ?? "", schemeName, StringComparison.OrdinalIgnoreCase)) { schemeId = a.Id; break; }
                            if (schemeId == ElementId.InvalidElementId) throw new ToolFailure("Area scheme <" + schemeName + "> was not found.");
                        }
                        if (schemeId == ElementId.InvalidElementId) throw new ToolFailure("The Areas category was specified but an area scheme ID was not provided.");
                        schedule = ViewSchedule.CreateSchedule(doc, categoryId, schemeId);
                    }
                    else schedule = ViewSchedule.CreateSchedule(doc, categoryId);
                    }
                }
                catch (ToolFailure) { throw; }
                catch (Exception ex) { throw new ToolFailure("Schedule creation failed: " + ex.Message); }
                if (schedule == null) throw new ToolFailure("Revit did not create the schedule (a schedule may not be available for this category/type).");
                var name = (string)payload["name"];
                schedule.Name = name;
                var definition = schedule.Definition;
                if (scheduleType == "key")
                {
                    var keyParam = Str(payload, "keyParameter");
                    if (!string.IsNullOrWhiteSpace(keyParam)) schedule.KeyScheduleParameterName = keyParam;
                }
                try { if (definition.CanFilter()) definition.ClearFilters(); } catch (InvalidOperationException) { }
                try { definition.ClearSortGroupFields(); } catch (InvalidOperationException) { }
                if (payload["fields"] is JArray fields)
                {
                    foreach (var token in fields)
                    {
                        JObject spec = token as JObject;
                        if (spec == null) spec = new JObject { ["name"] = token.ToString() };
                        try { AddScheduleFieldFromSpec(doc, definition, spec, problems); }
                        catch (Exception ex)
                        {
                            if (!lenient) throw;
                            problems.Add(new JObject { ["what"] = "field", ["name"] = Str(spec, "name") ?? "", ["reason"] = ex.Message });
                        }
                    }
                }
                foreach (JObject filterItem in Objects(payload, "filters"))
                {
                    try
                    {
                        var field = ResolveScheduleFieldForSpec(definition, filterItem);
                        if (field == null) throw new ToolFailure("Filter field <" + (Str(filterItem, "field") ?? "") + "> not found in the schedule.");
                        definition.AddFilter(BuildScheduleFilterEx(doc, field, filterItem));
                    }
                    catch (Exception ex)
                    {
                        if (!lenient) throw;
                        problems.Add(new JObject { ["what"] = "filter", ["field"] = Str(filterItem, "field") ?? "", ["reason"] = ex.Message });
                    }
                }
                foreach (JObject sortItem in Objects(payload, "sort"))
                {
                    try
                    {
                        var field = ResolveScheduleFieldForSpec(definition, sortItem);
                        if (field == null) throw new ToolFailure("Sort field <" + (Str(sortItem, "field") ?? "") + "> not found in the schedule.");
                        definition.AddSortGroupField(BuildScheduleSortEx(field, sortItem));
                    }
                    catch (Exception ex)
                    {
                        if (!lenient) throw;
                        problems.Add(new JObject { ["what"] = "sort", ["field"] = Str(sortItem, "field") ?? "", ["reason"] = ex.Message });
                    }
                }
                ApplyScheduleProperties(doc, schedule, payload, problems);
                fieldCount = definition.GetFieldCount();
                var asTemplate = payload["asTemplate"] != null && payload["asTemplate"].Type == JTokenType.Boolean && (bool)payload["asTemplate"];
                if (asTemplate)
                {
                    var templateName = Str(payload, "templateName");
                    if (string.IsNullOrWhiteSpace(templateName)) templateName = name;
                    var tpl = schedule.CreateViewTemplate();
                    if (tpl == null) throw new ToolFailure("Revit did not create a schedule template from the schedule.");
                    tpl.Name = templateName;
                    doc.Delete(schedule.Id);
                    schedule = tpl as ViewSchedule;
                    if (schedule == null) throw new ToolFailure("Created template is not a ViewSchedule.");
                }
                finalName = schedule.Name ?? "";
                scheduleId = IdValue(schedule.Id);
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["scheduleId"] = scheduleId, ["name"] = finalName, ["fieldCount"] = fieldCount };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(60));
            AddWarnings(result, warnings);
            return result;
        }

        private RevitWritePlan PrepareModifySchedule(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var schedule = ResolveSchedule(doc, args);
            var payload = new JObject { ["scheduleId"] = IdValue(schedule.Id) };
            var lines = new List<string> { "Schedule: «" + schedule.Name + "» (id " + IdValue(schedule.Id) + ")" };
            var addFields = Strings(args, "addFields");
            var addFilters = Objects(args, "addFilters").ToList();
            var addSort = Objects(args, "addSort").ToList();
            var clearFilters = Bool(args, "clearFilters", false);
            var clearSort = Bool(args, "clearSort", false);
            if (addFields.Count > 0) { payload["addFields"] = new JArray(addFields); lines.Add("Add fields: " + string.Join(", ", addFields)); }
            if (addFilters.Count > 0) { payload["addFilters"] = new JArray(addFilters.Select(f => f.DeepClone())); lines.Add("Add filters: " + addFilters.Count); }
            if (addSort.Count > 0) { payload["addSort"] = new JArray(addSort.Select(f => f.DeepClone())); lines.Add("Add sorting/grouping: " + addSort.Count); }
            if (clearFilters) { payload["clearFilters"] = true; lines.Add("Clear filters"); }
            if (clearSort) { payload["clearSort"] = true; lines.Add("Clear sorting and grouping"); }
            if (args["columnWidths"] is JArray widths && widths.Count > 0)
            {
                var values = widths.Select(t => t.Value<double>()).ToList();
                payload["columnWidths"] = new JArray(values.Cast<object>().ToArray());
                lines.Add("Column widths, mm: " + string.Join(", ", values.Select(v => v.ToString("0.###", CultureInfo.InvariantCulture))));
            }
            if (args["showGridLines"] != null && args["showGridLines"].Type != JTokenType.Null)
            {
                var value = Bool(args, "showGridLines");
                payload["showGridLines"] = value;
                lines.Add("Show grid lines: " + (value ? "yes" : "no"));
            }
            var bodyTextStyle = Str(args, "bodyTextStyle");
            if (!string.IsNullOrWhiteSpace(bodyTextStyle))
            {
                payload["bodyTextStyle"] = bodyTextStyle.Trim();
                lines.Add("Body text style: <" + bodyTextStyle.Trim() + ">");
            }
            var headerTextStyle = Str(args, "headerTextStyle");
            if (!string.IsNullOrWhiteSpace(headerTextStyle))
            {
                payload["headerTextStyle"] = headerTextStyle.Trim();
                lines.Add("Header text style: <" + headerTextStyle.Trim() + ">");
            }
            var titleTextStyle = Str(args, "titleTextStyle");
            if (!string.IsNullOrWhiteSpace(titleTextStyle))
            {
                payload["titleTextStyle"] = titleTextStyle.Trim();
                lines.Add("Title text style: <" + titleTextStyle.Trim() + ">");
            }
            if (args["itemize"] != null && args["itemize"].Type != JTokenType.Null)
            {
                var itemize = Bool(args, "itemize");
                payload["itemize"] = itemize;
                lines.Add("Itemize every instance: " + (itemize ? "yes" : "no"));
            }
            if (lines.Count == 1) throw new ToolFailure("No schedule changes specified.");
            return Plan("Modify schedule «" + schedule.Name + "»", lines, payload);
        }

        private static ElementId ScheduleTextTypeId(Document doc, ViewSchedule schedule, string name, string what)
        {
            var textTypes = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().ToList();
            var match = textTypes.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                throw new ToolFailure("Text type <" + name + "> for " + what + " was not found. Available text types: " + string.Join(", ", textTypes.Select(t => t.Name).OrderBy(x => x).Take(30)) + ".");
            if (!schedule.IsValidTextTypeId(match.Id))
                throw new ToolFailure("Text type <" + name + "> cannot be used in the schedule.");
            return match.Id;
        }

        private JObject ApplyModifySchedule(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var schedule = doc.GetElement(MakeId((long)payload["scheduleId"])) as ViewSchedule;
            if (schedule == null) throw new ToolFailure("Schedule not found.");
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: modify schedule", () =>
            {
                var definition = schedule.Definition;
                if (payload["clearFilters"] != null && (bool)payload["clearFilters"])
                    definition.ClearFilters();
                if (payload["clearSort"] != null && (bool)payload["clearSort"])
                    definition.ClearSortGroupFields();
                if (payload["addFields"] is JArray addFields)
                {
                    foreach (var fieldName in addFields.Select(f => (string)f))
                    {
                        if (FindScheduleField(definition, doc, fieldName) != null) continue;
                        var sf = FindSchedulableField(definition, doc, fieldName);
                        if (sf == null) throw new ToolFailure("Field «" + fieldName + "» is not available for the schedule.");
                        definition.AddField(sf);
                    }
                }
                if (payload["addFilters"] is JArray addFilters)
                {
                    foreach (JObject filterItem in addFilters)
                    {
                        var field = FindScheduleField(definition, doc, RequiredStr(filterItem, "field"));
                        if (field == null) throw new ToolFailure("Filter field not found in the schedule: " + RequiredStr(filterItem, "field"));
                        definition.AddFilter(BuildScheduleFilter(field.FieldId, Str(filterItem, "op", "equals"), Str(filterItem, "value", "") ?? ""));
                    }
                }
                if (payload["addSort"] is JArray addSort)
                {
                    foreach (JObject sortItem in addSort)
                    {
                        var field = FindScheduleField(definition, doc, RequiredStr(sortItem, "field"));
                        if (field == null) throw new ToolFailure("Sort field not found in the schedule: " + RequiredStr(sortItem, "field"));
                        definition.AddSortGroupField(BuildScheduleSort(field.FieldId, sortItem));
                    }
                }
                if (payload["columnWidths"] is JArray widths)
                {
                    var table = schedule.GetTableData();
                    foreach (var section in new[] { SectionType.Body, SectionType.Header })
                    {
                        var data = table.GetSectionData(section);
                        if (data == null) continue;
                        var columns = data.NumberOfColumns;
                        for (var i = 0; i < widths.Count && i < columns; i++)
                            data.SetColumnWidth(i, FromMm(widths[i].Value<double>()));
                    }
                }
                if (payload["showGridLines"] != null)
                    definition.ShowGridLines = (bool)payload["showGridLines"];
                if (payload["bodyTextStyle"] != null)
                    schedule.BodyTextTypeId = ScheduleTextTypeId(doc, schedule, (string)payload["bodyTextStyle"], "body text");
                if (payload["headerTextStyle"] != null)
                    schedule.HeaderTextTypeId = ScheduleTextTypeId(doc, schedule, (string)payload["headerTextStyle"], "header text");
                if (payload["titleTextStyle"] != null)
                    schedule.TitleTextTypeId = ScheduleTextTypeId(doc, schedule, (string)payload["titleTextStyle"], "title text");
                if (payload["itemize"] != null)
                    definition.IsItemized = (bool)payload["itemize"];
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["scheduleId"] = IdValue(schedule.Id) };
            AddWarnings(result, warnings);
            return result;
        }

        private RevitWritePlan PrepareDuplicateSchedule(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var schedule = ResolveSchedule(doc, args);
            var newName = RequiredStr(args, "newName");
            return Plan("Duplicate schedule «" + schedule.Name + "»", new[] { "New name: «" + newName + "»" }, new JObject
            {
                ["scheduleId"] = IdValue(schedule.Id),
                ["newName"] = newName,
            });
        }

        private JObject ApplyDuplicateSchedule(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var schedule = doc.GetElement(MakeId((long)payload["scheduleId"])) as ViewSchedule;
            if (schedule == null) throw new ToolFailure("Schedule not found.");
            List<string> warnings;
            ViewSchedule duplicate = null;
            InTransaction(doc, "RevitIntelligentChat: duplicate schedule", () =>
            {
                var newId = schedule.Duplicate(ViewDuplicateOption.Duplicate);
                duplicate = newId != null && newId != ElementId.InvalidElementId ? doc.GetElement(newId) as ViewSchedule : null;
                if (duplicate == null) throw new ToolFailure("Revit could not duplicate the schedule.");
                duplicate.Name = (string)payload["newName"];
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["scheduleId"] = IdValue(duplicate.Id), ["name"] = duplicate.Name ?? "" };
            AddWarnings(result, warnings);
            return result;
        }

        private RevitWritePlan PrepareDeleteSchedule(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var schedule = ResolveSchedule(doc, args);
            return Plan("Delete schedule «" + schedule.Name + "»", new[] { "Schedule: «" + schedule.Name + "» (id " + IdValue(schedule.Id) + ")" }, new JObject
            {
                ["scheduleId"] = IdValue(schedule.Id),
            });
        }

        private JObject ApplyDeleteSchedule(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: delete schedule", () =>
            {
                doc.Delete(MakeId((long)payload["scheduleId"]));
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true };
            AddWarnings(result, warnings);
            return result;
        }
    }
}
