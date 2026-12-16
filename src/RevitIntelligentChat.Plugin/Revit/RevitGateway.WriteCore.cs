using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        private sealed class RevitFailureCollector : IFailuresPreprocessor
        {
            public readonly List<string> Warnings = new List<string>();
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                try
                {
                    foreach (var message in accessor.GetFailureMessages())
                    {
                        try
                        {
                            var text = message.GetDescriptionText() ?? "";
                            if (message.GetSeverity() == FailureSeverity.Warning)
                            {
                                Warnings.Add(text);
                                accessor.DeleteWarning(message);
                            }
                            else
                            {
                                try
                                {
                                    var failing = message.GetFailingElementIds();
                                    if (failing != null && failing.Count > 0)
                                        text += " (elements: " + string.Join(", ", failing.Select(IdValue)) + ")";
                                }
                                catch (Exception)
                                {
                                }
                                Errors.Add(text);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                catch (Exception)
                {
                }
                return Errors.Count > 0 ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        /// <summary>Applies a change in a single Revit transaction: warnings are suppressed and returned in the response, errors roll back the transaction.</summary>
        private static T InTransaction<T>(Document doc, string name, Func<T> body, out List<string> warnings)
        {
            warnings = new List<string>();
            using (var tx = new Transaction(doc, name))
            {
                var failures = new RevitFailureCollector();
                var options = tx.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(failures);
                try { options.SetForcedModalHandling(false); } catch (Exception) { }
                tx.SetFailureHandlingOptions(options);
                tx.Start();
                try
                {
                    var result = body();
                    var status = tx.Commit();
                    warnings.AddRange(failures.Warnings.Take(20));
                    if (status != TransactionStatus.Committed)
                    {
                        var reason = failures.Errors.Count > 0 ? string.Join("; ", failures.Errors.Take(3)) : "transaction rolled back by Revit (" + status + ")";
                        throw new ToolFailure("Revit did not apply the change: " + reason);
                    }
                    return result;
                }
                catch (Exception)
                {
                    try
                    {
                        if (tx.GetStatus() == TransactionStatus.Started)
                            tx.RollBack();
                    }
                    catch (Exception)
                    {
                    }
                    throw;
                }
            }
        }

        private RevitWritePlan PrepareWriteOnUiThread(UIApplication app, string tool, JObject args)
        {
            args = args ?? new JObject();
            switch (tool)
            {
                case "set_parameters": return PrepareSetParameters(app, args);
                case "modify_parameters": return PrepareModifyParameters(app, args);
                case "transform_elements": return PrepareTransformElements(app, args);
                case "delete_elements": return PrepareDeleteElements(app, args);
                case "change_element_type": return PrepareChangeElementType(app, args);
                case "create_levels": return PrepareCreateLevels(app, args);
                case "create_grids": return PrepareCreateGrids(app, args);
                case "create_walls": return PrepareCreateWalls(app, args);
                case "create_floors": return PrepareCreateFloors(app, args, false);
                case "create_ceilings": return PrepareCreateFloors(app, args, true);
                case "create_rooms": return PrepareCreateRooms(app, args);
                case "create_spaces": return PrepareCreateSpaces(app, args);
                case "create_family_instances": return PrepareCreateFamilyInstances(app, args);
                case "create_structural_members": return PrepareCreateStructuralMembers(app, args);
                case "create_material": return PrepareCreateMaterial(app, args);
                case "assign_material": return PrepareAssignMaterial(app, args);
                case "set_element_phase": return PrepareSetElementPhase(app, args);
                case "manage_groups": return PrepareManageGroups(app, args);
                case "manage_join": return PrepareManageJoin(app, args);
                case "load_family": return PrepareLoadFamily(app, args);
                case "manage_family_types": return PrepareManageFamilyTypes(app, args);
                case "create_view": return PrepareCreateView(app, args);
                case "duplicate_view": return PrepareDuplicateView(app, args);
                case "apply_view_template": return PrepareApplyViewTemplate(app, args);
                case "create_view_template": return PrepareCreateViewTemplate(app, args);
                case "set_view_properties": return PrepareSetViewProperties(app, args);
                case "manage_view_visibility": return PrepareManageViewVisibility(app, args);
                case "manage_view_filters": return PrepareManageViewFilters(app, args);
                case "copy_view_filters": return PrepareCopyViewFilters(app, args);
                case "isolate_elements": return PrepareIsolateElements(app, args);
                case "override_graphics": return PrepareOverrideGraphics(app, args);
                case "color_by_parameter": return PrepareColorByParameter(app, args);
                case "tag_elements": return PrepareTagElements(app, args);
                case "create_text_notes": return PrepareCreateTextNotes(app, args);
                case "create_detail_lines": return PrepareCreateDetailLines(app, args);
                case "create_filled_regions": return PrepareCreateFilledRegions(app, args);
                case "create_dimensions": return PrepareCreateDimensions(app, args);
                case "create_room_elevations": return PrepareCreateRoomElevations(app, args);
                case "manage_revisions": return PrepareManageRevisions(app, args);
                case "create_sheets": return PrepareCreateSheets(app, args);
                case "update_sheets": return PrepareUpdateSheets(app, args);
                case "duplicate_sheets": return PrepareDuplicateSheets(app, args);
                case "place_views_on_sheet": return PreparePlaceViewsOnSheet(app, args);
                case "align_viewports": return PrepareAlignViewports(app, args);
                case "create_schedule": return PrepareCreateSchedule(app, args);
                case "modify_schedule": return PrepareModifySchedule(app, args);
                case "duplicate_schedule": return PrepareDuplicateSchedule(app, args);
                case "delete_schedule": return PrepareDeleteSchedule(app, args);
                case "create_mep_runs": return PrepareCreateMepRuns(app, args);
                case "connect_mep_elements": return PrepareConnectMepElements(app, args);
                case "manage_links": return PrepareManageLinks(app, args);
                case "delete_cad_imports": return PrepareDeleteCadImports(app, args);
                case "open_document": return PrepareOpenDocument(app, args);
                case "save_document": return PrepareSaveDocument(app, args);
                case "save_document_as": return PrepareSaveDocumentAs(app, args);
                case "close_document": return PrepareCloseDocument(app, args);
                case "sync_with_central": return PrepareSyncWithCentral(app, args);
                case "export_sheets": return PrepareExportSheets(app, args);

                case "export_document": return PrepareExportDocument(app, args);
                case "purge_unused": return PreparePurgeUnused(app, args);
                case "manage_worksets": return PrepareManageWorksets(app, args);
                default:
                    throw new ToolFailure("Tool \"" + tool + "\" is not implemented yet.");
            }
        }

        private JObject ApplyWriteOnUiThread(UIApplication app, string tool, RevitWritePlan plan, System.Threading.CancellationToken cancellation)
        {
            if (plan == null)
                throw new ToolFailure("No write plan provided.");
            var payload = plan.Payload ?? new JObject();
            switch (tool)
            {
                case "set_parameters": return ApplyParameterItems(app, payload);
                case "modify_parameters": return ApplyParameterItems(app, payload);
                case "transform_elements": return ApplyTransformElements(app, payload);
                case "delete_elements": return ApplyDeleteElements(app, payload);
                case "change_element_type": return ApplyChangeElementType(app, payload);
                case "create_levels": return ApplyCreateLevels(app, payload);
                case "create_grids": return ApplyCreateGrids(app, payload);
                case "create_walls": return ApplyCreateWalls(app, payload);
                case "create_floors": return ApplyCreateFloors(app, payload);
                case "create_ceilings": return ApplyCreateFloors(app, payload);
                case "create_rooms": return ApplyCreateRooms(app, payload);
                case "create_spaces": return ApplyCreateSpaces(app, payload);
                case "create_family_instances": return ApplyCreateFamilyInstances(app, payload);
                case "create_structural_members": return ApplyCreateStructuralMembers(app, payload);
                case "create_material": return ApplyCreateMaterial(app, payload);
                case "assign_material": return ApplyAssignMaterial(app, payload);
                case "set_element_phase": return ApplySetElementPhase(app, payload);
                case "manage_groups": return ApplyManageGroups(app, payload);
                case "manage_join": return ApplyManageJoin(app, payload);
                case "load_family": return ApplyLoadFamily(app, payload);
                case "manage_family_types": return ApplyManageFamilyTypes(app, payload);
                case "create_view": return ApplyCreateView(app, payload);
                case "duplicate_view": return ApplyDuplicateView(app, payload);
                case "apply_view_template": return ApplyApplyViewTemplate(app, payload);
                case "create_view_template": return ApplyCreateViewTemplate(app, payload);
                case "set_view_properties": return ApplySetViewProperties(app, payload);
                case "manage_view_visibility": return ApplyManageViewVisibility(app, payload);
                case "manage_view_filters": return ApplyManageViewFilters(app, payload);
                case "copy_view_filters": return ApplyCopyViewFilters(app, payload);
                case "isolate_elements": return ApplyIsolateElements(app, payload);
                case "override_graphics": return ApplyOverrideGraphics(app, payload);
                case "color_by_parameter": return ApplyColorByParameter(app, payload);
                case "tag_elements": return ApplyTagElements(app, payload);
                case "create_text_notes": return ApplyCreateTextNotes(app, payload);
                case "create_detail_lines": return ApplyCreateDetailLines(app, payload);
                case "create_filled_regions": return ApplyCreateFilledRegions(app, payload);
                case "create_dimensions": return ApplyCreateDimensions(app, payload);
                case "create_room_elevations": return ApplyCreateRoomElevations(app, payload);
                case "manage_revisions": return ApplyManageRevisions(app, payload);
                case "create_sheets": return ApplyCreateSheets(app, payload);
                case "update_sheets": return ApplyUpdateSheets(app, payload);
                case "duplicate_sheets": return ApplyDuplicateSheets(app, payload);
                case "place_views_on_sheet": return ApplyPlaceViewsOnSheet(app, payload);
                case "align_viewports": return ApplyAlignViewports(app, payload);
                case "create_schedule": return ApplyCreateSchedule(app, payload);
                case "modify_schedule": return ApplyModifySchedule(app, payload);
                case "duplicate_schedule": return ApplyDuplicateSchedule(app, payload);
                case "delete_schedule": return ApplyDeleteSchedule(app, payload);
                case "create_mep_runs": return ApplyCreateMepRuns(app, payload);
                case "connect_mep_elements": return ApplyConnectMepElements(app, payload);
                case "manage_links": return ApplyManageLinks(app, payload);
                case "delete_cad_imports": return ApplyDeleteCadImports(app, payload);
                case "open_document": return ApplyOpenDocument(app, payload);
                case "save_document": return ApplySaveDocument(app, payload);
                case "save_document_as": return ApplySaveDocumentAs(app, payload);
                case "close_document": return ApplyCloseDocument(app, payload);
                case "sync_with_central": return ApplySyncWithCentral(app, payload);
                case "export_sheets": return ApplyExportSheets(app, payload, cancellation);

                case "export_document": return ApplyExportDocument(app, payload);
                case "purge_unused": return ApplyPurgeUnused(app, payload);
                case "manage_worksets": return ApplyManageWorksets(app, payload);
                default:
                    throw new ToolFailure("Tool \"" + tool + "\" does not support applying changes yet.");
            }
        }

        private static RevitWritePlan Plan(string title, IEnumerable<string> lines, JObject payload, string nothingToDo = null)
        {
            return new RevitWritePlan
            {
                Title = title,
                Lines = (lines ?? Enumerable.Empty<string>()).Where(l => !string.IsNullOrEmpty(l)).ToArray(),
                Payload = payload ?? new JObject(),
                NothingToDo = nothingToDo,
            };
        }

        private static string DescribeElement(Document doc, Element element)
        {
            if (element == null)
                return "";
            var category = CategoryName(element);
            var family = FamilyName(doc, element);
            var type = TypeName(doc, element);
            var name = SafeElementName(element);
            var label = !string.IsNullOrEmpty(family) && !string.IsNullOrEmpty(type) ? family + ": " + type : (!string.IsNullOrEmpty(type) ? type : name);
            if (!string.IsNullOrEmpty(name) && name != label && !string.IsNullOrEmpty(category))
                label = label + " (\"" + name + "\")";
            return "#" + IdValue(element.Id) + " " + category + (string.IsNullOrEmpty(label) ? "" : " " + label);
        }

        private static List<string> DescribeElements(Document doc, IEnumerable<Element> elements, int max = 5)
        {
            var list = elements.Where(e => e != null).ToList();
            var lines = list.Take(max).Select(e => DescribeElement(doc, e)).ToList();
            if (list.Count > max)
                lines.Add("…and " + (list.Count - max) + " more");
            return lines;
        }

        private static List<Element> ResolveElements(Document doc, IEnumerable<long> ids, bool required = true)
        {
            var result = new List<Element>();
            foreach (var id in ids)
            {
                var element = doc.GetElement(MakeId(id));
                if (element == null)
                {
                    if (required)
                        throw new ToolFailure("Element with id " + id + " not found in the active model.");
                    continue;
                }
                if (!result.Any(e => e.Id == element.Id))
                    result.Add(element);
            }
            return result;
        }

        private static List<long> RequiredIds(JObject args, string name = "elementIds")
        {
            var ids = Ids(args, name);
            if (ids.Count == 0)
                throw new ToolFailure("Element list " + name + " is not specified.");
            return ids;
        }

        /// <summary>Finds an element type by typeId or typeName ("Family: Type" or the type name); optionally falls back to the first matching type.</summary>
        private static ElementType ResolveType(Document doc, JObject args, Type requiredBase, Func<ElementType, bool> predicate = null, bool allowDefault = false,
            string typeNameField = "typeName", string typeIdField = "typeId", string what = "type")
        {
            var typeId = OptLong(args, typeIdField);
            if (typeId.HasValue)
            {
                var byId = doc.GetElement(MakeId(typeId.Value)) as ElementType;
                if (byId == null || !requiredBase.IsInstanceOfType(byId) || (predicate != null && !predicate(byId)))
                    throw new ToolFailure("Element " + typeId.Value + " is not a valid " + what + ".");
                return byId;
            }
            var typeName = Str(args, typeNameField);
            var all = new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>()
                .Where(t => requiredBase.IsInstanceOfType(t) && (predicate == null || predicate(t))).ToList();
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                var exact = all.FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(FamilyName(doc, t) + ": " + t.Name, typeName, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                    return exact;
                var partial = all.Where(t => (t.Name ?? "").IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0
                    || (FamilyName(doc, t) + ": " + (t.Name ?? "")).IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (partial.Count == 1)
                    return partial[0];
                if (partial.Count > 1)
                    throw new ToolFailure("Type \"" + typeName + "\" is ambiguous: " + string.Join(", ", partial.Take(8).Select(t => FamilyName(doc, t) + ": " + t.Name)));
                throw new ToolFailure("Type \"" + typeName + "\" not found. Available: " + string.Join(", ", all.Take(12).Select(t => FamilyName(doc, t) + ": " + t.Name)));
            }
            if (allowDefault && all.Count > 0)
                return all.OrderBy(t => FamilyName(doc, t)).ThenBy(t => t.Name).First();
            throw new ToolFailure("Type is not specified (" + typeNameField + " or " + typeIdField + ").");
        }

        private static Level DefaultLevel(Document doc)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            if (levels.Count == 0)
                throw new ToolFailure("The model has no levels: create a level with create_levels.");
            var zero = levels.OrderBy(l => Math.Abs(l.Elevation)).First();
            return zero;
        }

        private static CurveLoop LoopFromPoints(JArray points, double zFeet)
        {
            if (points == null || points.Count < 3)
                throw new ToolFailure("A boundary requires at least three points.");
            var xyz = new List<XYZ>();
            foreach (var token in points)
            {
                var p = ToXyz(token);
                var q = new XYZ(p.X, p.Y, zFeet);
                if (xyz.Count == 0 || !xyz[xyz.Count - 1].IsAlmostEqualTo(q))
                    xyz.Add(q);
            }
            if (xyz.Count > 1 && xyz[0].IsAlmostEqualTo(xyz[xyz.Count - 1]))
                xyz.RemoveAt(xyz.Count - 1);
            if (xyz.Count < 3)
                throw new ToolFailure("The boundary must contain at least three distinct points.");
            var curves = new List<Curve>();
            for (var i = 0; i < xyz.Count; i++)
            {
                var a = xyz[i];
                var b = xyz[(i + 1) % xyz.Count];
                if (a.IsAlmostEqualTo(b))
                    continue;
                curves.Add(Line.CreateBound(a, b));
            }
            return CurveLoop.Create(curves);
        }

        private static Transform RotationTransform(Document doc, XYZ center, XYZ axis, double angleRadians)
        {
            return Transform.CreateRotationAtPoint(axis.Normalize(), angleRadians, center);
        }

        private static JArray ToJArray(IEnumerable<long> ids) => new JArray(ids.Select(id => (object)id));

        private static void AddWarnings(JObject result, List<string> warnings)
        {
            if (warnings != null && warnings.Count > 0)
                result["warnings"] = new JArray(warnings);
        }
    }
}
