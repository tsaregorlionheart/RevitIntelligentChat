using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Data;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        // ---- model_statistics ----

        private RevitReadResult ModelStatistics(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var by = (Str(args, "by", "category") ?? "category").ToLowerInvariant();
            var categories = ResolveCategories(doc, Strings(args, "categories"));
            var limit = Math.Max(1, Math.Min(5000, Int(args, "limit", 200)));
            FilteredElementCollector collector = new FilteredElementCollector(doc).WhereElementIsNotElementType();
            if (categories.Count > 0)
            {
                var ids = categories.Select(c => CategoryId(doc, c)).Where(id => id != ElementId.InvalidElementId).ToList();
                if (ids.Count == 0)
                    return RevitReadResult.FromTable(new RevitTable("Model statistics", new[] { "group", "instances", "types" }, new List<object[]>()));
                collector.WherePasses(new ElementMulticategoryFilter(ids));
            }
            var typeSets = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (Element e in collector)
            {
                string key;
                switch (by)
                {
                    case "family": key = FamilyName(doc, e); break;
                    case "type": key = TypeName(doc, e); break;
                    case "level": key = LevelName(doc, e); break;
                    default: key = CategoryName(e); break;
                }
                if (string.IsNullOrEmpty(key))
                    key = "(unnamed)";
                int n;
                counts.TryGetValue(key, out n);
                counts[key] = n + 1;
                HashSet<long> set;
                if (!typeSets.TryGetValue(key, out set))
                {
                    set = new HashSet<long>();
                    typeSets[key] = set;
                }
                try
                {
                    var typeId = e.GetTypeId();
                    if (typeId != null && typeId != ElementId.InvalidElementId)
                        set.Add(IdValue(typeId));
                }
                catch (Exception)
                {
                }
            }
            var rows = counts.OrderByDescending(kv => kv.Value).Take(limit)
                .Select(kv => new object[] { kv.Key, kv.Value, typeSets.TryGetValue(kv.Key, out var s) ? s.Count : 0 }).ToList();
            return RevitReadResult.FromTable(new RevitTable("Model statistics", new[] { "group", "instances", "types" }, rows));
        }

        // ---- model_health ----

        private RevitReadResult ModelHealth(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var warnings = new List<FailureMessage>();
            try { warnings = doc.GetWarnings().ToList(); } catch (Exception) { }
            var warningGroups = warnings.GroupBy(w => w.GetDescriptionText() ?? "").OrderByDescending(g => g.Count()).Take(10)
                .Select(g => new JObject { ["warning"] = g.Key, ["count"] = g.Count() }).ToList();
            var inPlace = new List<string>();
            var importedCad = 0;
            var unusedSymbols = 0;
            try
            {
                var instances = new HashSet<long>();
                foreach (FamilyInstance fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
                {
                    try
                    {
                        var symId = fi.GetTypeId();
                        if (symId != null && symId != ElementId.InvalidElementId)
                            instances.Add(IdValue(symId));
                    }
                    catch (Exception)
                    {
                    }
                    try
                    {
                        if (fi.Symbol != null && fi.Symbol.Family != null && fi.Symbol.Family.IsInPlace)
                        {
                            var name = fi.Symbol.Family.Name ?? "";
                            if (!inPlace.Contains(name))
                                inPlace.Add(name);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                foreach (FamilySymbol symbol in new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>())
                {
                    if (!instances.Contains(IdValue(symbol.Id)))
                        unusedSymbols++;
                }
            }
            catch (Exception)
            {
            }
            try
            {
                importedCad = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).GetElementCount();
            }
            catch (Exception)
            {
            }
            var linksUnloaded = 0;
            var linksTotal = 0;
            try
            {
                foreach (RevitLinkType linkType in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>())
                {
                    linksTotal++;
                    try
                    {
                        if (linkType.GetLinkedFileStatus() != LinkedFileStatus.Loaded)
                            linksUnloaded++;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            var viewsNotOnSheets = 0;
            try
            {
                var onSheets = new HashSet<long>(SheetNumbersByView(doc).Keys);
                foreach (View view in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
                {
                    if (view.IsTemplate)
                        continue;
                    var vt = view.ViewType;
                    if (vt == ViewType.FloorPlan || vt == ViewType.CeilingPlan || vt == ViewType.Section || vt == ViewType.Elevation || vt == ViewType.Elevation || vt == ViewType.ThreeD)
                    {
                        if (!onSheets.Contains(IdValue(view.Id)))
                            viewsNotOnSheets++;
                    }
                }
            }
            catch (Exception)
            {
            }
            long Count(Type type)
            {
                try { return new FilteredElementCollector(doc).OfClass(type).GetElementCount(); } catch (Exception) { return -1; }
            }
            var result = new JObject
            {
                ["document"] = doc.Title ?? "",
                ["warningsTotal"] = warnings.Count,
                ["topWarnings"] = new JArray(warningGroups),
                ["inPlaceFamilies"] = new JArray(inPlace.Take(30)),
                ["inPlaceFamiliesCount"] = inPlace.Count,
                ["importedCadCount"] = importedCad,
                ["unusedFamilyTypes"] = unusedSymbols,
                ["linksTotal"] = linksTotal,
                ["linksUnloaded"] = linksUnloaded,
                ["viewsNotOnSheets"] = viewsNotOnSheets,
                ["views"] = Count(typeof(View)),
                ["sheets"] = Count(typeof(ViewSheet)),
                ["schedules"] = Count(typeof(ViewSchedule)),
                ["isWorkshared"] = doc.IsWorkshared,
            };
            if (doc.IsWorkshared)
            {
                try
                {
                    result["worksets"] = new FilteredWorksetCollector(doc).WherePasses(new WorksetKindFilter(WorksetKind.UserWorkset)).ToWorksets().Count;
                }
                catch (Exception)
                {
                }
            }
            return RevitReadResult.FromJson(result);
        }

        // ---- parameter_fill_check ----

        private RevitReadResult ParameterFillCheck(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var categoryNames = Strings(args, "categories");
            if (categoryNames.Count == 0)
                throw new ToolFailure("Specify categories for the parameter fill check.");
            var categories = ResolveCategories(doc, categoryNames);
            var parameterNames = Strings(args, "parameters");
            var levelFilter = Str(args, "level");
            bool truncated;
            var query = new JObject { ["categories"] = new JArray(categoryNames), ["level"] = levelFilter };
            var elements = CollectMatchingElements(doc, query, 5000, out truncated);
            var rows = new List<object[]>();
            foreach (var bic in categories)
            {
                var catElements = elements.Where(e => e.Category != null && IdValue(e.Category.Id) == (long)(int)bic).ToList();
                if (catElements.Count == 0)
                    continue;
                var names = new List<string>();
                if (parameterNames.Count > 0)
                    names.AddRange(parameterNames);
                else
                {
                    var sample = catElements[0];
                    foreach (Parameter p in sample.Parameters)
                    {
                        if (p?.Definition != null && !p.IsReadOnly)
                            names.Add(p.Definition.Name);
                    }
                    var type = TypeOf(doc, sample);
                    if (type != null && type.Id != sample.Id)
                    {
                        foreach (Parameter p in type.Parameters)
                        {
                            if (p?.Definition != null && !p.IsReadOnly && !names.Contains(p.Definition.Name, StringComparer.OrdinalIgnoreCase))
                                names.Add(p.Definition.Name);
                        }
                    }
                    names = names.Take(40).ToList();
                }
                foreach (var name in names)
                {
                    var filled = 0;
                    foreach (var element in catElements)
                    {
                        var match = FindParameter(doc, element, name);
                        if (match.Parameter != null && !string.IsNullOrWhiteSpace(ParameterText(match.Parameter)))
                            filled++;
                    }
                    var percent = catElements.Count == 0 ? 0 : Math.Round(100.0 * filled / catElements.Count, 1);
                    rows.Add(new object[] { CategoryName(catElements[0]), name, catElements.Count, filled, percent });
                }
            }
            return RevitReadResult.FromTable(new RevitTable("Parameter fill rate", new[] { "category", "parameter", "total", "filled", "percent" }, rows,
                truncated ? "Only the first 5000 elements of the categories were checked: values are calculated from this sample." : null));
        }

        // ---- find_duplicates ----

        private RevitReadResult FindDuplicates(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var parameter = RequiredStr(args, "parameter");
            var categories = Strings(args, "categories");
            var ignoreEmpty = Bool(args, "ignoreEmpty", true);
            var limit = Math.Max(1, Math.Min(2000, Int(args, "limit", 100)));
            bool truncated;
            var query = new JObject { ["categories"] = new JArray(categories) };
            var elements = CollectMatchingElements(doc, query, 20000, out truncated);
            var groups = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in elements)
            {
                var match = FindParameter(doc, element, parameter);
                if (match.Parameter == null)
                    continue;
                var value = (ParameterText(match.Parameter) ?? "").Trim();
                if (value.Length == 0 && ignoreEmpty)
                    continue;
                List<long> list;
                if (!groups.TryGetValue(value, out list))
                {
                    list = new List<long>();
                    groups[value] = list;
                }
                list.Add(IdValue(element.Id));
            }
            var rows = groups.Where(g => g.Value.Count > 1)
                .OrderByDescending(g => g.Value.Count)
                .Take(limit)
                .Select(g => new object[] { g.Key, g.Value.Count, string.Join(",", g.Value.Take(50)) + (g.Value.Count > 50 ? "…" : "") })
                .ToList();
            return RevitReadResult.FromTable(new RevitTable("Duplicates of parameter '" + parameter + "'", new[] { "value", "count", "elementIds" }, rows));
        }

        // ---- audit_naming ----

        private RevitReadResult AuditNaming(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var kind = (RequiredStr(args, "kind") ?? "").ToLowerInvariant();
            var pattern = Str(args, "pattern");
            var limit = Math.Max(1, Math.Min(2000, Int(args, "limit", 200)));
            Regex regex = null;
            if (!string.IsNullOrEmpty(pattern))
            {
                try { regex = new Regex(pattern, RegexOptions.CultureInvariant); }
                catch (Exception ex) { throw new ToolFailure("pattern is not a valid regular expression: " + ex.Message); }
            }
            var items = new List<Tuple<long, string>>();
            if (kind == "sheet")
            {
                foreach (ViewSheet s in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
                    items.Add(Tuple.Create(IdValue(s.Id), (s.SheetNumber ?? "") + " — " + (s.Name ?? "")));
            }
            else if (kind == "view")
            {
                foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate))
                    items.Add(Tuple.Create(IdValue(v.Id), v.Name ?? ""));
            }
            else if (kind == "level")
            {
                foreach (Level l in new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>())
                    items.Add(Tuple.Create(IdValue(l.Id), l.Name ?? ""));
            }
            else if (kind == "grid")
            {
                foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
                    items.Add(Tuple.Create(IdValue(g.Id), g.Name ?? ""));
            }
            else if (kind == "family")
            {
                foreach (Family f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>())
                    items.Add(Tuple.Create(IdValue(f.Id), f.Name ?? ""));
            }
            else if (kind == "type")
            {
                foreach (ElementType t in new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<ElementType>())
                    items.Add(Tuple.Create(IdValue(t.Id), t.Name ?? ""));
            }
            else
                throw new ToolFailure("kind must be sheet, view, level, grid, family, or type.");

            var issues = new List<Tuple<long, string, string>>();
            var duplicates = items.GroupBy(i => i.Item2, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g);
            var duplicateIds = new HashSet<long>(duplicates.Select(i => i.Item1));
            foreach (var item in items)
            {
                var name = item.Item2 ?? "";
                if (duplicateIds.Contains(item.Item1))
                    issues.Add(Tuple.Create(item.Item1, name, "duplicate"));
                if (name.Trim().Length == 0)
                    issues.Add(Tuple.Create(item.Item1, name, "empty"));
                if (name.Contains("  "))
                    issues.Add(Tuple.Create(item.Item1, name, "doubleSpace"));
                if (name.Length > 0 && name != name.Trim())
                    issues.Add(Tuple.Create(item.Item1, name, "leadingOrTrailingSpace"));
                if (regex != null && !regex.IsMatch(name))
                    issues.Add(Tuple.Create(item.Item1, name, "patternMismatch"));
            }
            var rows = issues.Distinct().Take(limit).Select(i => new object[] { kind, i.Item1, i.Item2, i.Item3 }).ToList();
            return RevitReadResult.FromTable(new RevitTable("Naming audit (" + kind + ")", new[] { "kind", "id", "name", "issue" }, rows));
        }

        // ---- find_untagged ----

        private static List<ElementId> TaggedIdsOnView(Document doc, View view)
        {
            var result = new List<ElementId>();
            try
            {
                var tags = view == null ? new FilteredElementCollector(doc) : new FilteredElementCollector(doc, view.Id);
                foreach (IndependentTag tag in tags.OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
                {
#if REVIT2022_OR_LATER
                    var ids = tag.GetTaggedLocalElementIds();
                    if (ids != null)
                        result.AddRange(ids);
#else
                    var id = tag.TaggedLocalElementId;
                    if (id != null && id != ElementId.InvalidElementId)
                        result.Add(id);
#endif
                }
            }
            catch (Exception)
            {
            }
            try
            {
                // RoomTag/AreaTag/SpaceTag are not each part of the native object model — use their common base SpatialElementTag.
                var spatialTags = view == null ? new FilteredElementCollector(doc) : new FilteredElementCollector(doc, view.Id);
                foreach (SpatialElementTag tag in spatialTags.OfClass(typeof(SpatialElementTag)).Cast<SpatialElementTag>())
                {
                    if (tag is RoomTag roomTag && roomTag.Room != null)
                        result.Add(roomTag.Room.Id);
                    else if (tag is AreaTag areaTag && areaTag.Area != null)
                        result.Add(areaTag.Area.Id);
                    else if (tag is SpaceTag spaceTag && spaceTag.Space != null)
                        result.Add(spaceTag.Space.Id);
                }
            }
            catch (Exception)
            {
            }
            return result;
        }

        private RevitReadResult FindUntagged(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var view = ResolveView(doc, args);
            if (view == null)
                throw new ToolFailure("Could not determine the view.");
            var categories = ResolveCategories(doc, Strings(args, "categories"));
            var catIds = new HashSet<long>(categories.Select(c => (long)(int)c));
            var limit = Math.Max(1, Math.Min(5000, Int(args, "limit", 500)));
            var tagged = new HashSet<long>(TaggedIdsOnView(doc, view).Select(IdValue));
            var rows = new List<object[]>();
            foreach (Element e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
            {
                if (e.Category == null)
                    continue;
                var catId = IdValue(e.Category.Id);
                if (catIds.Count > 0 && !catIds.Contains(catId))
                    continue;
                if (catIds.Count == 0)
                {
                    try
                    {
                        if (e.Category.CategoryType != CategoryType.Model)
                            continue;
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (e is View || e is ViewSheet || e is ElementType)
                        continue;
                }
                if (tagged.Contains(IdValue(e.Id)))
                    continue;
                rows.Add(new object[] { IdValue(e.Id), CategoryName(e), SafeElementName(e) });
                if (rows.Count >= limit)
                    break;
            }
            return RevitReadResult.FromTable(new RevitTable("Untagged elements in view '" + view.Name + "'", new[] { "elementId", "category", "name" }, rows));
        }

        // ---- get_quantities ----

        private static void ElementQuantities(Element element, out double volumeFt3, out double areaFt2, out double lengthFt)
        {
            volumeFt3 = 0;
            areaFt2 = 0;
            lengthFt = 0;
            try
            {
                foreach (var materialId in element.GetMaterialIds(false))
                {
                    try { volumeFt3 += element.GetMaterialVolume(materialId); } catch (Exception) { }
                    try { areaFt2 += element.GetMaterialArea(materialId, false); } catch (Exception) { }
                }
            }
            catch (Exception)
            {
            }
            try
            {
                if (element.Location is LocationCurve lc && lc.Curve != null)
                    lengthFt = lc.Curve.Length;
            }
            catch (Exception)
            {
            }
        }

        private RevitReadResult GetQuantities(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var groupBy = (Str(args, "groupBy", "category") ?? "category").ToLowerInvariant();
            bool truncated;
            var elements = CollectMatchingElements(doc, args, 20000, out truncated);
            var stats = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            var elementSets = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            void add(string key, long id, double volumeFt3, double areaFt2, double lengthFt)
            {
                if (string.IsNullOrEmpty(key))
                    key = "(unnamed)";
                double[] s;
                if (!stats.TryGetValue(key, out s))
                {
                    s = new double[3];
                    stats[key] = s;
                    elementSets[key] = new HashSet<long>();
                }
                s[0] += volumeFt3;
                s[1] += areaFt2;
                s[2] += lengthFt;
                elementSets[key].Add(id);
            }
            foreach (var element in elements)
            {
                double v, a, l;
                ElementQuantities(element, out v, out a, out l);
                if (groupBy == "material")
                {
                    try
                    {
                        var materials = element.GetMaterialIds(false);
                        if (materials != null && materials.Count > 0)
                        {
                            foreach (var materialId in materials)
                            {
                                var material = doc.GetElement(materialId) as Material;
                                if (material == null)
                                    continue;
                                double mv = 0, ma = 0;
                                try { mv = element.GetMaterialVolume(materialId); } catch (Exception) { }
                                try { ma = element.GetMaterialArea(materialId, false); } catch (Exception) { }
                                add(material.Name ?? "", IdValue(element.Id), mv, ma, 0);
                            }
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                    }
                    add("(no material)", IdValue(element.Id), v, a, l);
                    continue;
                }
                string key;
                switch (groupBy)
                {
                    case "type": key = TypeName(doc, element); break;
                    case "level": key = LevelName(doc, element); break;
                    default: key = CategoryName(element); break;
                }
                add(key, IdValue(element.Id), v, a, l);
            }
            var rows = stats.OrderByDescending(kv => kv.Value[0]).ThenByDescending(kv => kv.Value[1])
                .Select(kv => new object[]
                {
                    kv.Key, elementSets[kv.Key].Count,
                    Round(kv.Value[0] * 0.028316846592, 4),
                    Round(kv.Value[1] * 0.09290304, 4),
                    Round(ToMm(kv.Value[2]), 1),
                }).ToList();
            return RevitReadResult.FromTable(new RevitTable("Volumes and areas", new[] { "group", "elements", "volume_m3", "area_m2", "length_m" }, rows,
                truncated ? "Only the first 20000 elements were processed: narrow the filter criteria." : null));
        }

        // ---- analyze_sheet_layout ----

        private RevitReadResult AnalyzeSheetLayout(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var sheetId = OptLong(args, "sheetId");
            var limit = Math.Max(1, Math.Min(2000, Int(args, "limit", 300)));
            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !sheetId.HasValue || IdValue(s.Id) == sheetId.Value).ToList();
            var rows = new List<object[]>();
            foreach (var sheet in sheets)
            {
                if (rows.Count >= limit)
                    break;
                var viewports = new List<Tuple<long, long, BoundingBoxXYZ, XYZ>>();
                try
                {
                    foreach (Viewport vp in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
                    {
                        BoundingBoxXYZ box = null;
                        try
                        {
                            var outline = vp.GetBoxOutline();
                            if (outline != null)
                                box = new BoundingBoxXYZ { Min = outline.MinimumPoint, Max = outline.MaximumPoint };
                        }
                        catch (Exception)
                        {
                        }
                        if (box == null)
                            continue;
                        viewports.Add(Tuple.Create(IdValue(vp.Id), IdValue(vp.ViewId), box, vp.GetBoxCenter()));
                    }
                }
                catch (Exception)
                {
                }
                if (viewports.Count == 0)
                    rows.Add(new object[] { IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "", "noViewports", 0L, 0L, "The sheet has no viewports" });
                var sheetBounds = TrySheetViewportBounds(doc, sheet);
                if (sheetBounds == null && rows.Count < limit)
                    rows.Add(new object[] { IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "",
                        "sheetBoundsUnavailable", 0L, 0L, "No usable title block. Outside-sheet checks were skipped." });
                for (var i = 0; i < viewports.Count && rows.Count < limit; i++)
                {
                    var box = viewports[i].Item3;
                    var eps = 1e-4;
                    if (sheetBounds != null && (box.Min.X < sheetBounds.Min.X - eps || box.Min.Y < sheetBounds.Min.Y - eps
                        || box.Max.X > sheetBounds.Max.X + eps || box.Max.Y > sheetBounds.Max.Y + eps))
                    {
                        var view = doc.GetElement(MakeId(viewports[i].Item2)) as View;
                        rows.Add(new object[]
                        {
                            IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "", "outsideSheet",
                            viewports[i].Item1, viewports[i].Item2,
                            "Viewport '" + (view?.Name ?? "") + "' extends outside the sheet bounds",
                        });
                    }
                    for (var j = i + 1; j < viewports.Count && rows.Count < limit; j++)
                    {
                        var a = viewports[i].Item3;
                        var b = viewports[j].Item3;
                        var overlapX = Math.Min(a.Max.X, b.Max.X) - Math.Max(a.Min.X, b.Min.X);
                        var overlapY = Math.Min(a.Max.Y, b.Max.Y) - Math.Max(a.Min.Y, b.Min.Y);
                        if (overlapX > 1e-4 && overlapY > 1e-4)
                        {
                            var va = doc.GetElement(MakeId(viewports[i].Item2)) as View;
                            var vb = doc.GetElement(MakeId(viewports[j].Item2)) as View;
                            rows.Add(new object[]
                            {
                                IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "", "overlapViewports",
                                viewports[i].Item1, viewports[i].Item2,
                                "Overlaps with view '" + (vb?.Name ?? "") + "' (viewport " + viewports[j].Item1 + ") by " +
                                Round(ToMm(Math.Min(overlapX, overlapY)), 1) + " mm",
                            });
                        }
                    }
                }
                var schedules = new List<(long Id, long ViewId, BoundingBoxXYZ Bounds)>();
                foreach (var schedule in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
                {
                    if (rows.Count >= limit) break;
                    if (schedule.IsTitleblockRevisionSchedule) continue;
                    BoundingBoxXYZ bounds = null;
                    try { bounds = schedule.get_BoundingBox(sheet); }
                    catch (Exception) { }
                    if (bounds == null)
                    {
                        rows.Add(new object[] { IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "",
                            "scheduleBoundsUnavailable", IdValue(schedule.Id), IdValue(schedule.ScheduleId), "Schedule bounds unavailable; inspect the sheet manually." });
                        continue;
                    }
                    schedules.Add((IdValue(schedule.Id), IdValue(schedule.ScheduleId), bounds));
                }
                for (var i = 0; i < schedules.Count && rows.Count < limit; i++)
                {
                    var item = schedules[i];
                    var box = item.Bounds;
                    if (sheetBounds != null && (box.Min.X < sheetBounds.Min.X - 1e-4 || box.Min.Y < sheetBounds.Min.Y - 1e-4
                        || box.Max.X > sheetBounds.Max.X + 1e-4 || box.Max.Y > sheetBounds.Max.Y + 1e-4))
                        rows.Add(new object[] { IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "",
                            "outsideSheet", item.Id, item.ViewId, "Schedule extends outside the title block bounds." });

                    var neighbors = viewports.Select(v => (Kind: "viewport", Id: v.Item1, Bounds: v.Item3))
                        .Concat(schedules.Skip(i + 1).Select(other => (Kind: "schedule", other.Id, other.Bounds)));
                    foreach (var other in neighbors)
                    {
                        if (rows.Count >= limit) break;
                        var overlapX = Math.Min(box.Max.X, other.Bounds.Max.X) - Math.Max(box.Min.X, other.Bounds.Min.X);
                        var overlapY = Math.Min(box.Max.Y, other.Bounds.Max.Y) - Math.Max(box.Min.Y, other.Bounds.Min.Y);
                        if (overlapX > 1e-4 && overlapY > 1e-4)
                            rows.Add(new object[] { IdValue(sheet.Id), sheet.SheetNumber ?? "", sheet.Name ?? "",
                                "overlapSchedule", item.Id, item.ViewId, "Schedule overlaps " + other.Kind + " " + other.Id +
                                " by " + Round(ToMm(Math.Min(overlapX, overlapY)), 1) + " mm" });
                    }
                }
            }
            if (!sheetId.HasValue)
            {
                var onSheets = new HashSet<long>(SheetNumbersByView(doc).Keys);
                foreach (View view in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
                {
                    if (rows.Count >= limit)
                        break;
                    if (view.IsTemplate)
                        continue;
                    try
                    {
                        if (view.CanBePrinted && !view.ViewType.ToString().Contains("Schedule") && !onSheets.Contains(IdValue(view.Id)) && view.ViewType != ViewType.ProjectBrowser && view.ViewType != ViewType.SystemBrowser && view.ViewType != ViewType.Undefined)
                        {
                            rows.Add(new object[] { 0L, "", "", "unplacedView", 0L, IdValue(view.Id), "View '" + (view.Name ?? "") + "' (" + ViewTypeName(view) + ") is not placed on any sheet" });
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            return RevitReadResult.FromTable(new RevitTable("Sheet layout check", new[] { "sheetId", "sheetNumber", "sheetName", "issue", "viewportId", "viewId", "detail" }, rows));
        }

        private static List<string> SheetLayoutWarnings(Document doc, ViewSheet sheet)
        {
            var result = new List<string>();
            if (sheet == null) return result;
            var bounds = SheetViewportBounds(doc, sheet);
            if (bounds == null) return result;
            var eps = 1e-4;
            var boxes = new List<Tuple<long, string, BoundingBoxXYZ>>();
            try
            {
                foreach (Viewport vp in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
                {
                    try
                    {
                        var outline = vp.GetBoxOutline();
                        if (outline == null) continue;
                        var box = new BoundingBoxXYZ { Min = outline.MinimumPoint, Max = outline.MaximumPoint };
                        var name = (doc.GetElement(vp.ViewId) as View)?.Name ?? "";
                        if (box.Min.X < bounds.Min.X - eps || box.Min.Y < bounds.Min.Y - eps
                            || box.Max.X > bounds.Max.X + eps || box.Max.Y > bounds.Max.Y + eps)
                            result.Add("Viewport #" + IdValue(vp.Id) + " '" + name + "' extends outside sheet " + sheet.SheetNumber + " bounds");
                        boxes.Add(Tuple.Create(IdValue(vp.Id), name, box));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            for (var i = 0; i < boxes.Count; i++)
            {
                for (var j = i + 1; j < boxes.Count; j++)
                {
                    var a = boxes[i].Item3;
                    var b = boxes[j].Item3;
                    var overlapX = Math.Min(a.Max.X, b.Max.X) - Math.Max(a.Min.X, b.Min.X);
                    var overlapY = Math.Min(a.Max.Y, b.Max.Y) - Math.Max(a.Min.Y, b.Min.Y);
                    if (overlapX > 1e-4 && overlapY > 1e-4)
                        result.Add("Viewport #" + boxes[i].Item1 + " '" + boxes[i].Item2 + "' overlaps viewport #" + boxes[j].Item1 + " '" + boxes[j].Item2 + "' on sheet " + sheet.SheetNumber);
                }
            }
            return result;
        }

        // ---- families ----

        private static List<FamilySymbol> AllFamilySymbols(Document doc)
        {
            return new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().OrderBy(s => s.Family?.Name ?? "").ThenBy(s => s.Name ?? "").ToList();
        }

        private static Dictionary<long, int> FamilyInstanceCounts(Document doc)
        {
            var counts = new Dictionary<long, int>();
            foreach (FamilyInstance fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                try
                {
                    var typeId = fi.GetTypeId();
                    if (typeId == null || typeId == ElementId.InvalidElementId)
                        continue;
                    var id = IdValue(typeId);
                    int n;
                    counts.TryGetValue(id, out n);
                    counts[id] = n + 1;
                }
                catch (Exception)
                {
                }
            }
            return counts;
        }

        private RevitReadResult ListFamilies(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var categoryText = Str(args, "category");
            BuiltInCategory? category = null;
            if (!string.IsNullOrWhiteSpace(categoryText))
                category = ResolveCategory(doc, categoryText);
            var nameFilter = Str(args, "name");
            var includeTypes = Bool(args, "includeTypes", true);
            var counts = FamilyInstanceCounts(doc);
            var symbols = AllFamilySymbols(doc);
            var rows = new List<object[]>();
            if (includeTypes)
            {
                foreach (var symbol in symbols)
                {
                    if (category.HasValue && (symbol.Category == null || IdValue(symbol.Category.Id) != (long)(int)category.Value))
                        continue;
                    var family = symbol.Family?.Name ?? "";
                    if (!string.IsNullOrEmpty(nameFilter)
                        && family.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0
                        && (symbol.Name ?? "").IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    int count;
                    counts.TryGetValue(IdValue(symbol.Id), out count);
                    var inPlace = false;
                    try { inPlace = symbol.Family != null && symbol.Family.IsInPlace; } catch (Exception) { }
                    rows.Add(new object[] { family, CategoryName(symbol), symbol.Name ?? "", IdValue(symbol.Id), count, inPlace });
                }
                return RevitReadResult.FromTable(new RevitTable("Families and types", new[] { "family", "category", "type", "typeId", "instances", "inPlace" }, rows));
            }
            foreach (var group in symbols.GroupBy(s => (s.Family?.Name ?? "") + "|" + CategoryName(s), StringComparer.OrdinalIgnoreCase))
            {
                var first = group.First();
                if (category.HasValue && (first.Category == null || IdValue(first.Category.Id) != (long)(int)category.Value))
                    continue;
                var family = first.Family?.Name ?? "";
                if (!string.IsNullOrEmpty(nameFilter) && family.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                var total = 0;
                foreach (var s in group)
                {
                    int n;
                    if (counts.TryGetValue(IdValue(s.Id), out n))
                        total += n;
                }
                var inPlace = false;
                try { inPlace = first.Family != null && first.Family.IsInPlace; } catch (Exception) { }
                rows.Add(new object[] { family, CategoryName(first), group.Count(), total, inPlace });
            }
            return RevitReadResult.FromTable(new RevitTable("Families", new[] { "family", "category", "types", "instances", "inPlace" }, rows));
        }

        private RevitReadResult GetFamilyDetails(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            Family family = null;
            var familyId = OptLong(args, "familyId");
            if (familyId.HasValue)
                family = doc.GetElement(MakeId(familyId.Value)) as Family;
            var familyName = Str(args, "family");
            if (family == null && !string.IsNullOrWhiteSpace(familyName))
            {
                var families = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().ToList();
                family = families.FirstOrDefault(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase))
                    ?? families.FirstOrDefault(f => (f.Name ?? "").IndexOf(familyName, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            if (family == null)
                throw new ToolFailure("Family not found. Specify family (name) or familyId; use list_families to list families.");
            var counts = FamilyInstanceCounts(doc);
            var types = new JArray();
            foreach (var symbolId in family.GetFamilySymbolIds())
            {
                var symbol = doc.GetElement(symbolId) as FamilySymbol;
                if (symbol == null)
                    continue;
                int count;
                counts.TryGetValue(IdValue(symbol.Id), out count);
                var parameters = new JArray();
                foreach (Parameter p in symbol.Parameters)
                {
                    if (p?.Definition == null)
                        continue;
                    parameters.Add(ParameterJson(p, true, doc));
                }
                types.Add(new JObject
                {
                    ["id"] = IdValue(symbol.Id),
                    ["name"] = symbol.Name ?? "",
                    ["instances"] = count,
                    ["parameters"] = parameters,
                });
            }
            var category = "";
            try { category = family.FamilyCategory?.Name ?? ""; } catch (Exception) { }
            var result = new JObject
            {
                ["id"] = IdValue(family.Id),
                ["name"] = family.Name ?? "",
                ["category"] = category,
                ["inPlace"] = family.IsInPlace,
                ["types"] = types,
            };
            return RevitReadResult.FromJson(result);
        }

        private RevitReadResult AuditFamilies(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var categoryText = Str(args, "category");
            BuiltInCategory? category = null;
            if (!string.IsNullOrWhiteSpace(categoryText))
                category = ResolveCategory(doc, categoryText);
            var includeUnused = Bool(args, "includeUnused", true);
            var includeInPlace = Bool(args, "includeInPlace", true);
            var counts = FamilyInstanceCounts(doc);
            var rows = new List<object[]>();
            var seenInPlace = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var symbol in AllFamilySymbols(doc))
            {
                if (category.HasValue && (symbol.Category == null || IdValue(symbol.Category.Id) != (long)(int)category.Value))
                    continue;
                var familyName = symbol.Family?.Name ?? "";
                int count;
                counts.TryGetValue(IdValue(symbol.Id), out count);
                if (includeUnused && count == 0)
                    rows.Add(new object[] { "unusedType", familyName, symbol.Name ?? "", IdValue(symbol.Id), 0, "Type is not used by any instance" });
                if (includeInPlace)
                {
                    var inPlace = false;
                    try { inPlace = symbol.Family != null && symbol.Family.IsInPlace; } catch (Exception) { }
                    if (inPlace && seenInPlace.Add(familyName))
                        rows.Add(new object[] { "inPlace", familyName, symbol.Name ?? "", IdValue(symbol.Id), count, "In-place family" });
                }
            }
            return RevitReadResult.FromTable(new RevitTable("Family audit", new[] { "issue", "family", "type", "typeId", "instances", "detail" }, rows));
        }

        // ---- list_schedulable_fields ----

        private RevitReadResult ListSchedulableFields(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var bic = ResolveCategory(doc, RequiredStr(args, "category"));
            var categoryId = CategoryId(doc, bic);
            if (categoryId == ElementId.InvalidElementId)
                throw new ToolFailure("Category '" + bic + "' was not found in the document.");
            var rows = new List<object[]>();
            using (var tx = new Transaction(doc, "RevitIntelligentChat: list schedule fields"))
            {
                tx.Start();
                try
                {
                    var schedule = ViewSchedule.CreateSchedule(doc, categoryId);
                    var definition = schedule.Definition;
                    foreach (var field in definition.GetSchedulableFields())
                    {
                        rows.Add(new object[]
                        {
                            field.GetName(doc) ?? "",
                            field.FieldType.ToString(),
                            field.ParameterId != null && field.ParameterId != ElementId.InvalidElementId ? (object)IdValue(field.ParameterId) : null,
                        });
                    }
                }
                finally
                {
                    tx.RollBack();
                }
            }
            return RevitReadResult.FromTable(new RevitTable("Available schedule fields", new[] { "name", "fieldType", "parameterId" }, rows));
        }

        // ---- MEP read ----

        private static ConnectorManager ConnectorManagerOf(Element element)
        {
            try
            {
                if (element is MEPCurve curve)
                    return curve.ConnectorManager;
                if (element is MEPSystem system)
                    return system.ConnectorManager;
                if (element is FamilyInstance fi && fi.MEPModel != null)
                    return fi.MEPModel.ConnectorManager;
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static JObject ConnectorJson(Document doc, Connector connector)
        {
            var obj = new JObject
            {
                ["id"] = connector.Id,
                ["domain"] = connector.Domain.ToString(),
                ["shape"] = connector.Shape.ToString(),
                ["connectorType"] = connector.ConnectorType.ToString(),
                ["origin"] = PointJson(connector.Origin),
                ["isConnected"] = connector.IsConnected,
            };
            try { obj["flow"] = Math.Round(connector.Flow, 3); } catch (Exception) { }
            try { obj["demand"] = Math.Round(connector.Demand, 3); } catch (Exception) { }
            try { obj["direction"] = PointJson(connector.CoordinateSystem?.BasisZ); } catch (Exception) { }
            try { if (connector.Radius > 0) obj["radius_mm"] = Round(ToMm(connector.Radius), 2); } catch (Exception) { }
            try { if (connector.Width > 0) obj["width_mm"] = Round(ToMm(connector.Width), 2); } catch (Exception) { }
            try { if (connector.Height > 0) obj["height_mm"] = Round(ToMm(connector.Height), 2); } catch (Exception) { }
            try
            {
                if (connector.MEPSystem != null)
                    obj["system"] = new JObject { ["id"] = IdValue(connector.MEPSystem.Id), ["name"] = connector.MEPSystem.Name ?? "" };
            }
            catch (Exception)
            {
            }
            var refs = new JArray();
            try
            {
                foreach (Connector other in connector.AllRefs)
                {
                    if (other == null || other.Owner == null || other.Owner.Id == connector.Owner.Id)
                        continue;
                    refs.Add(new JObject
                    {
                        ["elementId"] = IdValue(other.Owner.Id),
                        ["connectorId"] = other.Id,
                        ["category"] = CategoryName(other.Owner),
                    });
                }
            }
            catch (Exception)
            {
            }
            obj["connectedTo"] = refs;
            return obj;
        }

        private RevitReadResult ListMepSystems(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var domain = (Str(args, "domain", "all") ?? "all").ToLowerInvariant();
            var rows = new List<object[]>();
            foreach (MEPSystem system in new FilteredElementCollector(doc).OfClass(typeof(MEPSystem)).Cast<MEPSystem>().OrderBy(s => s.Name))
            {
                var sysDomain = system is MechanicalSystem ? "mechanical" : system is PipingSystem ? "piping" : system is ElectricalSystem ? "electrical" : "other";
                if (domain != "all" && sysDomain != domain)
                    continue;
                var elements = new List<long>();
                try
                {
                    foreach (var id in system.Elements)
                        elements.Add(IdValue((ElementId)id));
                }
                catch (Exception)
                {
                }
                var systemType = "";
                try
                {
                    var typeId = system.GetTypeId();
                    systemType = doc.GetElement(typeId)?.Name ?? "";
                }
                catch (Exception)
                {
                }
                rows.Add(new object[] { IdValue(system.Id), system.Name ?? "", sysDomain, systemType, elements.Count, string.Join(",", elements.Take(20)) });
            }
            return RevitReadResult.FromTable(new RevitTable("MEP systems", new[] { "id", "name", "domain", "systemType", "elementsCount", "elements" }, rows));
        }

        private RevitReadResult GetMepConnectors(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var ids = Ids(args, "elementIds");
            if (ids.Count == 0)
                throw new ToolFailure("elementIds was not specified.");
            if (ids.Count > 50)
                throw new ToolFailure("No more than 50 elements per call.");
            var list = new JArray();
            foreach (var id in ids)
            {
                var element = doc.GetElement(MakeId(id));
                var item = new JObject { ["elementId"] = id };
                if (element == null)
                {
                    item["error"] = "element not found";
                    list.Add(item);
                    continue;
                }
                item["category"] = CategoryName(element);
                item["name"] = SafeElementName(element);
                var manager = ConnectorManagerOf(element);
                var connectors = new JArray();
                if (manager != null)
                {
                    try
                    {
                        foreach (Connector connector in manager.Connectors)
                            connectors.Add(ConnectorJson(doc, connector));
                    }
                    catch (Exception)
                    {
                    }
                }
                item["connectors"] = connectors;
                list.Add(item);
            }
            return RevitReadResult.FromJson(new JObject { ["elements"] = list });
        }

        private RevitReadResult AnalyzeMepNetwork(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var startId = OptLong(args, "elementId");
            if (!startId.HasValue)
                throw new ToolFailure("elementId was not specified.");
            var start = GetElement(doc, startId.Value);
            var maxDepth = Math.Max(1, Math.Min(30, Int(args, "maxDepth", 6)));
            var visited = new HashSet<long>();
            var elements = new JArray();
            var edges = new JArray();
            var openConnectors = new JArray();
            var edgeSeen = new HashSet<string>();
            var queue = new Queue<Tuple<Element, int>>();
            queue.Enqueue(Tuple.Create(start, 0));
            visited.Add(startId.Value);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var element = current.Item1;
                var depth = current.Item2;
                elements.Add(new JObject { ["id"] = IdValue(element.Id), ["category"] = CategoryName(element), ["name"] = SafeElementName(element), ["depth"] = depth });
                var manager = ConnectorManagerOf(element);
                if (manager == null)
                    continue;
                try
                {
                    foreach (Connector connector in manager.Connectors)
                    {
                        var refs = new List<Connector>();
                        try
                        {
                            foreach (Connector other in connector.AllRefs)
                            {
                                if (other != null && other.Owner != null && other.Owner.Id != element.Id)
                                    refs.Add(other);
                            }
                        }
                        catch (Exception)
                        {
                        }
                        if (refs.Count == 0)
                        {
                            if (!connector.IsConnected)
                                openConnectors.Add(new JObject
                                {
                                    ["elementId"] = IdValue(element.Id),
                                    ["connectorId"] = connector.Id,
                                    ["domain"] = connector.Domain.ToString(),
                                    ["origin"] = PointJson(connector.Origin),
                                });
                            continue;
                        }
                        foreach (var other in refs)
                        {
                            var otherId = IdValue(other.Owner.Id);
                            var key = IdValue(element.Id) + ":" + connector.Id + "-" + otherId + ":" + other.Id;
                            if (edgeSeen.Add(key))
                            {
                                edges.Add(new JObject
                                {
                                    ["fromElementId"] = IdValue(element.Id), ["fromConnectorId"] = connector.Id,
                                    ["toElementId"] = otherId, ["toConnectorId"] = other.Id,
                                });
                            }
                            if (!visited.Contains(otherId) && depth + 1 <= maxDepth)
                            {
                                visited.Add(otherId);
                                queue.Enqueue(Tuple.Create(other.Owner, depth + 1));
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }
            }
            return RevitReadResult.FromJson(new JObject
            {
                ["startElementId"] = startId.Value,
                ["elementCount"] = elements.Count,
                ["edgeCount"] = edges.Count,
                ["elements"] = elements,
                ["edges"] = edges,
                ["openConnectors"] = openConnectors,
                ["maxDepth"] = maxDepth,
            });
        }

        private static readonly BuiltInCategory[] MepCategories =
        {
            BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_DuctTerminal,
            BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory,
            BuiltInCategory.OST_FlexPipeCurves, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_MechanicalEquipment,
            BuiltInCategory.OST_Conduit, BuiltInCategory.OST_ConduitFitting, BuiltInCategory.OST_CableTray, BuiltInCategory.OST_CableTrayFitting,
            BuiltInCategory.OST_ElectricalEquipment, BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_LightingFixtures,
        };

        private RevitReadResult FindMepIssues(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var domain = (Str(args, "domain", "all") ?? "all").ToLowerInvariant();
            var limit = Math.Max(1, Math.Min(1000, Int(args, "limit", 200)));
            var catIds = MepCategories.Select(bic => CategoryId(doc, bic)).Where(id => id != ElementId.InvalidElementId).ToList();
            var rows = new List<object[]>();
            if (catIds.Count == 0)
                return RevitReadResult.FromTable(new RevitTable("MEP network issues", new[] { "elementId", "category", "system", "issue", "connectorId", "detail" }, rows));
            var collector = new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(catIds));
            foreach (Element element in collector)
            {
                if (rows.Count >= limit)
                    break;
                var manager = ConnectorManagerOf(element);
                if (manager == null)
                    continue;
                try
                {
                    foreach (Connector connector in manager.Connectors)
                    {
                        if (connector.IsConnected)
                            continue;
                        var connectorDomain = connector.Domain.ToString().ToLowerInvariant();
                        if (domain != "all")
                        {
                            if (domain == "mechanical" && !connectorDomain.Contains("hvac") && !connectorDomain.Contains("mechanical")) continue;
                            if (domain == "piping" && !connectorDomain.Contains("piping")) continue;
                            if (domain == "electrical" && !connectorDomain.Contains("electrical")) continue;
                        }
                        var system = "";
                        try { system = connector.MEPSystem?.Name ?? ""; } catch (Exception) { }
                        rows.Add(new object[]
                        {
                            IdValue(element.Id), CategoryName(element), system, "unconnectedConnector", connector.Id,
                            connector.Domain + "/" + connector.Shape + ", " + Round(ToMm(connector.Origin.X), 0) + "; " + Round(ToMm(connector.Origin.Y), 0) + "; " + Round(ToMm(connector.Origin.Z), 0),
                        });
                        if (rows.Count >= limit)
                            break;
                    }
                }
                catch (Exception)
                {
                }
            }
            return RevitReadResult.FromTable(new RevitTable("MEP network issues", new[] { "elementId", "category", "system", "issue", "connectorId", "detail" }, rows));
        }
    }
}
