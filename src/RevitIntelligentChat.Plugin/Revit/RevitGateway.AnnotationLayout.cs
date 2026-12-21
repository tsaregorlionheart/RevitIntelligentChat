using System;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;
using P2 = RevitIntelligentChat.Core.Revit.AnnotationGeometry2D.Point;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        private sealed class AnnotationBox
        {
            public long Id;
            public int Segment;
            public string Kind;
            public double X0, Y0, X1, Y1;
            public bool Movable;
            public string Key => Id + ":" + Kind + ":" + Segment;
            public AnnotationBox Shift(double x, double y) => new AnnotationBox
            {
                Id = Id, Segment = Segment, Kind = Kind, Movable = Movable,
                X0 = X0 + x, X1 = X1 + x, Y0 = Y0 + y, Y1 = Y1 + y
            };
            public JObject Snapshot() => new JObject { ["id"] = Id, ["kind"] = Kind, ["segment"] = Segment,
                ["x0"] = X0, ["y0"] = Y0, ["x1"] = X1, ["y1"] = Y1, ["movable"] = Movable };
        }

        private static bool AnnotationOverlaps(AnnotationBox a, AnnotationBox b, double clearance)
        {
            return a.X0 < b.X1 + clearance && a.X1 + clearance > b.X0 &&
                   a.Y0 < b.Y1 + clearance && a.Y1 + clearance > b.Y0;
        }

        private static AnnotationBox AnnotationBoundingBox(Element element, View view)
        {
            var box = element.get_BoundingBox(view);
            if (box == null) return null;
            var corners = new List<XYZ>();
            foreach (var x in new[] { box.Min.X, box.Max.X })
            foreach (var y in new[] { box.Min.Y, box.Max.Y })
            foreach (var z in new[] { box.Min.Z, box.Max.Z }) corners.Add(box.Transform.OfPoint(new XYZ(x, y, z)));
            var xx = corners.Select(p => p.DotProduct(view.RightDirection)).ToList();
            var yy = corners.Select(p => p.DotProduct(view.UpDirection)).ToList();
            if (xx.Max() - xx.Min() < 1e-8 || yy.Max() - yy.Min() < 1e-8) return null;
            return new AnnotationBox { Id = IdValue(element.Id), X0 = xx.Min(), X1 = xx.Max(), Y0 = yy.Min(), Y1 = yy.Max() };
        }

        private static AnnotationBox DimensionTextBox(Dimension dimension, View view, int index, XYZ position, string value, bool movable)
        {
            var line = dimension.Curve as Line;
            if (line == null || position == null) return null;
            var size = dimension.DimensionType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? FromMm(2.5);
            if (size <= 0) size = FromMm(2.5);
            var scale = Math.Max(1, view.Scale);
            // Text glyph geometry is not exposed by the Revit dimension API. This is a conservative estimate.
            var width = size * scale * Math.Max(4, (value ?? "").Length * 1.1 + 2);
            var height = size * scale * 2.5;
            var direction = line.Direction;
            var dx = Math.Abs(direction.DotProduct(view.RightDirection));
            var dy = Math.Abs(direction.DotProduct(view.UpDirection));
            var halfX = (dx * width + dy * height) / 2;
            var halfY = (dy * width + dx * height) / 2;
            var cx = position.DotProduct(view.RightDirection); var cy = position.DotProduct(view.UpDirection);
            return new AnnotationBox { Id = IdValue(dimension.Id), Segment = index, Kind = "dimension", Movable = movable,
                X0 = cx - halfX, X1 = cx + halfX, Y0 = cy - halfY, Y1 = cy + halfY };
        }

        private static AnnotationBox AnnotationTagHeadBox(Element element, View view)
        {
            XYZ head; string text; double angle = 0; double? shelfMm = null; var below = false;
            if (element is IndependentTag tag)
            {
                head = tag.TagHeadPosition; text = tag.TagText;
#if REVIT2022_OR_LATER
                angle = tag.RotationAngle;
#else
                angle = tag.TagOrientation == TagOrientation.Vertical ? Math.PI / 2 : 0;
#endif
                var type = element.Document.GetElement(element.GetTypeId());
                var shelf = type?.LookupParameter("Длина полки") ?? type?.LookupParameter("Shelf Length");
                var enabled = type?.LookupParameter("Полка") ?? type?.LookupParameter("Shelf");
                if (shelf != null && shelf.StorageType == StorageType.Double && (enabled == null || enabled.StorageType != StorageType.Integer || enabled.AsInteger() != 0))
                {
                    var mm = ToMm(shelf.AsDouble());
                    if (mm > 0 && mm <= 60) shelfMm = mm;
                    below = new[] { "Расход воздуха снизу", "Имя системы снизу" }.Any(n =>
                    {
                        var p = type.LookupParameter(n); return p != null && p.StorageType == StorageType.Integer && p.AsInteger() != 0;
                    });
                }
            }
            else
            {
                var spatialTag = (SpatialElementTag)element;
                head = spatialTag.TagHeadPosition; text = spatialTag.TagText;
#if REVIT2022_OR_LATER
                angle = spatialTag.RotationAngle;
#else
                angle = spatialTag.TagOrientation == SpatialElementTagOrientation.Vertical ? Math.PI / 2 : 0;
#endif
            }
            if (head == null) return null;
            // Revit tag bounding boxes can include the anchor, leader and invisible family geometry.
            // The API does not expose a separate label outline, so approximate its footprint on paper.
            var paperWidth = Math.Max(10.0, Math.Min(45.0, (text ?? "").Length * 1.4));
            var scale = Math.Max(1, view.Scale);
            var x = head.DotProduct(view.RightDirection); var y = head.DotProduct(view.UpDirection);
            var x0 = shelfMm.HasValue ? Math.Min(0, (shelfMm.Value - paperWidth) / 2) : -paperWidth / 2;
            var x1 = shelfMm.HasValue ? Math.Max(shelfMm.Value, (shelfMm.Value + paperWidth) / 2) : paperWidth / 2;
            var y0 = shelfMm.HasValue ? (below ? -4.0 : 0.0) : -2.0;
            var y1 = shelfMm.HasValue ? 4.0 : 2.0;
            var corners = new List<P2>();
            foreach (var xx in new[] { x0, x1 }) foreach (var yy in new[] { y0, y1 })
                corners.Add(new P2(x + FromMm(scale * (xx * Math.Cos(angle) - yy * Math.Sin(angle))),
                    y + FromMm(scale * (xx * Math.Sin(angle) + yy * Math.Cos(angle)))));
            return new AnnotationBox { Id = IdValue(element.Id), X0 = corners.Min(p => p.X), X1 = corners.Max(p => p.X),
                Y0 = corners.Min(p => p.Y), Y1 = corners.Max(p => p.Y) };
        }

        private static List<AnnotationBox> CollectAnnotationBoxes(Document doc, View view, HashSet<long> selection,
            bool moveTags, bool moveDimensions, JArray skipped)
        {
            var boxes = new List<AnnotationBox>();
            var elements = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType()
                .Where(e => e is IndependentTag || e is SpatialElementTag || e is Dimension || e is TextNote)
                .OrderBy(e => IdValue(e.Id)).ToList();
            if (elements.Count > 400) throw new ToolFailure("The view has more than 400 supported annotations; specify a smaller view or crop.");
            foreach (var element in elements)
            {
                var selected = selection.Count == 0 || selection.Contains(IdValue(element.Id));
                if (element is Dimension dim)
                {
                    try
                    {
                        if (!(dim.Curve is Line)) throw new InvalidOperationException("Only linear dimension text is supported.");
                        if (dim.NumberOfSegments == 0)
                        {
                            var adjustable = dim.IsTextPositionAdjustable();
                            var text = (dim.Prefix ?? "") + (dim.ValueOverride ?? dim.ValueString ?? "") + (dim.Suffix ?? "") + (dim.Above ?? "") + (dim.Below ?? "");
                            var item = DimensionTextBox(dim, view, -1, dim.TextPosition, text, selected && moveDimensions && adjustable && !dim.Pinned);
                            if (item != null) boxes.Add(item); else throw new InvalidOperationException("Dimension text has no usable geometry.");
                        }
                        else
                        {
                            var index = 0;
                            foreach (DimensionSegment segment in dim.Segments)
                            {
                                var adjustable = segment.IsTextPositionAdjustable();
                                var text = (segment.Prefix ?? "") + (segment.ValueOverride ?? segment.ValueString ?? "") + (segment.Suffix ?? "") + (segment.Above ?? "") + (segment.Below ?? "");
                                var item = DimensionTextBox(dim, view, index++, segment.TextPosition, text, selected && moveDimensions && adjustable && !dim.Pinned);
                                if (item == null) throw new InvalidOperationException("Dimension segment has no usable geometry.");
                                boxes.Add(item);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        boxes.RemoveAll(b => b.Id == IdValue(dim.Id));
                        var fallback = AnnotationBoundingBox(dim, view);
                        if (fallback != null) { fallback.Kind = "fixedDimension"; fallback.Segment = -1; boxes.Add(fallback); }
                        skipped.Add(new JObject { ["id"] = IdValue(dim.Id), ["reason"] = ex.Message });
                    }
                    continue;
                }
                AnnotationBox box;
                try { box = element is TextNote ? AnnotationBoundingBox(element, view) : AnnotationTagHeadBox(element, view); }
                catch (Exception ex) { skipped.Add(new JObject { ["id"] = IdValue(element.Id), ["reason"] = ex.Message }); continue; }
                if (box == null) { skipped.Add(new JObject { ["id"] = IdValue(element.Id), ["reason"] = "No visible bounding box." }); continue; }
                box.Kind = element is TextNote ? "note" : element is IndependentTag ? "tag" : "spatialTag";
                box.Segment = -1;
                box.Movable = !(element is TextNote) && selected && moveTags && !element.Pinned;
                boxes.Add(box);
            }
            return boxes;
        }

        private static int AnnotationOverlapCount(List<AnnotationBox> boxes, double clearance)
        {
            var count = 0;
            for (var i = 0; i < boxes.Count; i++)
                for (var j = i + 1; j < boxes.Count; j++)
                    if (AnnotationOverlaps(boxes[i], boxes[j], clearance)) count++;
            return count;
        }

        private static JArray AnnotationOverlapPairs(List<AnnotationBox> boxes, double clearance, int limit)
        {
            var result = new JArray();
            for (var i = 0; i < boxes.Count; i++)
                for (var j = i + 1; j < boxes.Count; j++)
                    if (AnnotationOverlaps(boxes[i], boxes[j], clearance) && result.Count < limit)
                        result.Add(new JObject { ["firstId"] = boxes[i].Id, ["firstSegment"] = boxes[i].Segment,
                            ["secondId"] = boxes[j].Id, ["secondSegment"] = boxes[j].Segment });
            return result;
        }

        private static AnnotationBox AnnotationCrop(View view)
        {
            if (!view.CropBoxActive || view.CropBox == null) return null;
            var b = view.CropBox; var pts = new List<XYZ>();
            foreach (var x in new[] { b.Min.X, b.Max.X }) foreach (var y in new[] { b.Min.Y, b.Max.Y })
                pts.Add(b.Transform.OfPoint(new XYZ(x, y, b.Min.Z)));
            return new AnnotationBox { X0 = pts.Min(p => p.DotProduct(view.RightDirection)), X1 = pts.Max(p => p.DotProduct(view.RightDirection)),
                Y0 = pts.Min(p => p.DotProduct(view.UpDirection)), Y1 = pts.Max(p => p.DotProduct(view.UpDirection)) };
        }

        private sealed class AnnotationBudget
        {
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly CancellationToken _token;
            public AnnotationBudget(CancellationToken token) { _token = token; }
            public void Check()
            {
                _token.ThrowIfCancellationRequested();
                if (_clock.Elapsed > TimeSpan.FromSeconds(5))
                    throw new ToolFailure("Annotation time limit reached. Try a smaller view or crop.");
            }
        }

        private RevitWritePlan PrepareArrangeAnnotations(UIApplication app, JObject args, CancellationToken ct) =>
            PrepareArrangeAnnotations(app, args, new AnnotationBudget(ct));

        private RevitWritePlan PrepareArrangeAnnotations(UIApplication app, JObject args, AnnotationBudget budget)
        {
            var doc = RequireDoc(app); var view = ResolveView(doc, args);
            if (view == null || view.IsTemplate || view is ViewSheet || view is ViewSchedule)
                throw new ToolFailure("Select a non-template drawing view, not a sheet or schedule.");
            var clearanceMm = OptNum(args, "clearanceMm") ?? 1.0; var maxMm = OptNum(args, "maxMoveMm") ?? 30.0;
            if (clearanceMm < 0 || clearanceMm > 10 || maxMm <= 0 || maxMm > 50) throw new ToolFailure("clearanceMm must be 0–10 and maxMoveMm > 0–50 paper mm.");
            var selection = new HashSet<long>(Ids(args, "elementIds")); var skipped = new JArray();
            var boxes = CollectAnnotationBoxes(doc, view, selection, Bool(args, "moveTags", true), Bool(args, "moveDimensions", true), skipped);
            if (boxes.Count > 600) throw new ToolFailure("Too many dimension segments on this view (maximum 600).");
            var snapshot = new JArray(boxes.Select(b => b.Snapshot()));
            var clearance = FromMm(clearanceMm * Math.Max(1, view.Scale));
            var step = FromMm(1 * Math.Max(1, view.Scale)); var max = FromMm(maxMm * Math.Max(1, view.Scale));
            var leaderSkipped = new JArray(); var leaders = CollectAnnotationLeaders(doc, view, leaderSkipped);
            var leaderSnapshot = new JArray(leaders.Select(l => l.Snapshot()));
            var coordsX = boxes.SelectMany(b => new[] { b.X0, b.X1 }).Concat(leaders.SelectMany(l => new[] { l.Head.X, l.End.X, l.HasElbow ? l.Elbow.X : l.Head.X })).ToList();
            var coordsY = boxes.SelectMany(b => new[] { b.Y0, b.Y1 }).Concat(leaders.SelectMany(l => new[] { l.Head.Y, l.End.Y, l.HasElbow ? l.Elbow.Y : l.Head.Y })).ToList();
            var modelSkipped = new JArray();
            var model = coordsX.Count == 0 ? new List<AnnotationObstacle>() : CollectAnnotationObstacles(doc, view,
                new AnnotationBox { X0 = coordsX.Min() - max - clearance, X1 = coordsX.Max() + max + clearance,
                    Y0 = coordsY.Min() - max - clearance, Y1 = coordsY.Max() + max + clearance }, modelSkipped, budget);
            var modelSnapshot = new JArray(model.Select(o => o.Snapshot()));
            var beforeIssues = AnnotationIssues(boxes, model, leaders, clearance, 10001, budget);
            var before = beforeIssues.Count; var crop = AnnotationCrop(view); var moves = new JArray();
            var candidateBudget = 2000;
            for (var i = 0; i < boxes.Count; i++)
            {
                budget.Check();
                if (candidateBudget <= 0) break;
                var current = boxes[i]; if (!current.Movable || !AnnotationItemHasIssue(current, boxes, model, leaders, clearance)) continue;
                var ownLeaders = leaders.Where(l => AnnotationSameOwner(current, l)).ToList();
                if ((current.Kind == "tag" || current.Kind == "spatialTag") && ownLeaders.Count == 0)
                {
                    skipped.Add(new JObject { ["id"] = current.Id, ["reason"] = "Cannot determine the tag leader or tagged element; no move planned." });
                    continue;
                }
                var candidates = new JArray();
                for (var ring = 1; ring * step <= max + 1e-9 && candidates.Count < 12 && candidateBudget > 0; ring++)
                {
                    for (var x = -ring; x <= ring && candidates.Count < 12 && candidateBudget > 0; x++) for (var y = -ring; y <= ring && candidates.Count < 12 && candidateBudget > 0; y++)
                    {
                        if (Math.Max(Math.Abs(x), Math.Abs(y)) != ring || Math.Sqrt(x * x + y * y) * step > max + 1e-9) continue;
                        budget.Check();
                        candidateBudget--;
                        var candidate = current.Shift(x * step, y * step);
                        if (crop != null && (candidate.X0 < crop.X0 || candidate.X1 > crop.X1 || candidate.Y0 < crop.Y0 || candidate.Y1 > crop.Y1)) continue;
                        var nextBoxes = boxes.ToList(); nextBoxes[i] = candidate;
                        var nextLeaders = leaders.Select(l => AnnotationSameOwner(current, l)
                            ? l.WithHead(x * step, y * step, Bool(args, "addLeaders", true) && (current.Kind == "tag" || current.Kind == "spatialTag")) : l).ToList();
                        if (AnnotationItemHasIssue(candidate, nextBoxes, model, nextLeaders, clearance)) continue;
                        candidates.Add(new JObject { ["dx"] = x * step, ["dy"] = y * step,
                            ["dxPaperMm"] = ToMm(x * step) / Math.Max(1, view.Scale), ["dyPaperMm"] = ToMm(y * step) / Math.Max(1, view.Scale) });
                    }
                }
                if (candidates.Count == 0) continue;
                var chosen = (JObject)candidates[0]; var dx = (double)chosen["dx"]; var dy = (double)chosen["dy"];
                moves.Add(new JObject { ["id"] = current.Id, ["kind"] = current.Kind, ["segment"] = current.Segment,
                    ["dx"] = dx, ["dy"] = dy, ["dxPaperMm"] = chosen["dxPaperMm"].DeepClone(),
                    ["dyPaperMm"] = chosen["dyPaperMm"].DeepClone(), ["candidates"] = candidates });
                boxes[i] = current.Shift(dx, dy);
                leaders = leaders.Select(l => AnnotationSameOwner(current, l)
                    ? l.WithHead(dx, dy, Bool(args, "addLeaders", true) && (current.Kind == "tag" || current.Kind == "spatialTag")) : l).ToList();
            }
            var afterIssues = AnnotationIssues(boxes, model, leaders, clearance, 10001, budget);
            var after = afterIssues.Count;
            var arguments = (JObject)args.DeepClone(); arguments.Remove("dryRun"); arguments["viewId"] = IdValue(view.Id);
            var lines = new List<string> { "View: " + view.Name, "Approximate annotation/model/leader conflicts: " + before + " → " + after,
                "Planned text moves: " + moves.Count, "Model obstacles: " + model.Count,
                "Skipped/unsupported annotations: " + skipped.Count + "; leaders: " + leaderSkipped.Count + "; model elements: " + modelSkipped.Count,
                "Text bounds and attached leader ends are estimated; inspect view, linked visibility and unhandled symbols.",
                Bool(args, "addLeaders", true) ? "A leader will be added to moved tags that lack one." : "Moved tags without leaders can appear detached from their elements." };
            if (candidateBudget <= 0) lines.Add("Search limit reached; remaining overlaps require another pass or manual review.");
            lines.AddRange(afterIssues.Cast<JObject>().Take(10).Select(i => "Remaining " + i["kind"] + ": #" + i["firstId"] + " / #" + i["secondId"] +
                ((long)i["secondLinkId"] > 0 ? " (link #" + i["secondLinkId"] + ")" : "")));
            lines.AddRange(moves.Cast<JObject>().Take(20).Select(m => "#" + m["id"] + " " + m["kind"] +
                ((int)m["segment"] >= 0 ? " segment " + m["segment"] : "") + ": paper dx=" + m["dxPaperMm"] + " mm, dy=" + m["dyPaperMm"] + " mm"));
            return Plan("Arrange annotations: " + moves.Count + " moves", lines,
                new JObject { ["arguments"] = arguments, ["snapshot"] = snapshot, ["moves"] = moves,
                    ["leaderSnapshot"] = leaderSnapshot, ["modelSnapshot"] = modelSnapshot,
                    ["before"] = before, ["after"] = after, ["skipped"] = skipped,
                    ["beforeIssueDetails"] = new JArray(beforeIssues.Take(100).Select(i => i.DeepClone())),
                    ["afterIssueDetails"] = new JArray(afterIssues.Take(100).Select(i => i.DeepClone())),
                    ["leaderSkipped"] = leaderSkipped, ["modelSkipped"] = modelSkipped });
        }

        private JObject ApplyArrangeAnnotations(UIApplication app, JObject payload, CancellationToken ct)
        {
            var doc = RequireDoc(app); var args = (JObject)payload["arguments"];
            var budget = new AnnotationBudget(ct);
            var fresh = PrepareArrangeAnnotations(app, args, budget);
            if (!JToken.DeepEquals(fresh.Payload["snapshot"], payload["snapshot"]) || !JToken.DeepEquals(fresh.Payload["moves"], payload["moves"]) ||
                !JToken.DeepEquals(fresh.Payload["modelSnapshot"], payload["modelSnapshot"]) || !JToken.DeepEquals(fresh.Payload["leaderSnapshot"], payload["leaderSnapshot"]))
                throw new ToolFailure("Annotations or view geometry changed since preview; prepare again.");
            var view = ResolveView(doc, args); var selection = new HashSet<long>(Ids(args, "elementIds"));
            var clearance = FromMm((OptNum(args, "clearanceMm") ?? 1.0) * Math.Max(1, view.Scale));
            var model = AnnotationObstaclesFromSnapshot((JArray)payload["modelSnapshot"]);
            var moved = new JArray(); var problems = new JArray(); List<string> warnings;
            var outcome = InTransaction(doc, "RevitIntelligentChat: arrange annotations", () =>
            {
                foreach (JObject move in (JArray)payload["moves"])
                {
                    budget.Check();
                    var success = false; var lastError = "No safe candidate.";
                    foreach (JObject candidate in (JArray)move["candidates"])
                    {
                        budget.Check();
                        using (var sub = new SubTransaction(doc))
                        {
                            sub.Start();
                            try
                            {
                                var e = doc.GetElement(MakeId((long)move["id"]));
                                var delta = view.RightDirection.Multiply((double)candidate["dx"]) + view.UpDirection.Multiply((double)candidate["dy"]);
                                var kind = (string)move["kind"]; var index = (int)move["segment"];
                                if (kind == "tag") { var tag = (IndependentTag)e; if (Bool(args, "addLeaders", true) && !tag.HasLeader) tag.HasLeader = true; tag.TagHeadPosition = tag.TagHeadPosition + delta; }
                                else if (kind == "spatialTag") { var tag = (SpatialElementTag)e; if (Bool(args, "addLeaders", true) && !tag.HasLeader) tag.HasLeader = true; tag.TagHeadPosition = tag.TagHeadPosition + delta; }
                                else if (kind == "dimension")
                                {
                                    var d = (Dimension)e;
                                    if (index < 0) d.TextPosition = d.TextPosition + delta;
                                    else { var s = d.Segments.get_Item(index); s.TextPosition = s.TextPosition + delta; }
                                }
                                else throw new ToolFailure("Unsupported annotation kind.");
                                doc.Regenerate();
                                var current = CollectAnnotationBoxes(doc, view, selection, Bool(args, "moveTags", true), Bool(args, "moveDimensions", true), new JArray());
                                var leaderSkipped = new JArray(); var currentLeaders = CollectAnnotationLeaders(doc, view, leaderSkipped);
                                var target = current.FirstOrDefault(b => b.Id == IdValue(e.Id) && b.Kind == kind && b.Segment == index);
                                var crop = AnnotationCrop(view);
                                if (target == null || leaderSkipped.Cast<JObject>().Any(x => (long?)x["id"] == IdValue(e.Id)) ||
                                    AnnotationItemHasIssue(target, current, model, currentLeaders, clearance) ||
                                    (crop != null && (target.X0 < crop.X0 || target.X1 > crop.X1 || target.Y0 < crop.Y0 || target.Y1 > crop.Y1)))
                                    throw new ToolFailure("Actual text or leader still intersects an annotation or checked model obstacle, or is outside crop.");
                                if (sub.Commit() != TransactionStatus.Committed) throw new ToolFailure("Revit rolled back this move.");
                                moved.Add(new JObject { ["id"] = move["id"].DeepClone(), ["kind"] = kind, ["segment"] = index,
                                    ["dxPaperMm"] = candidate["dxPaperMm"].DeepClone(), ["dyPaperMm"] = candidate["dyPaperMm"].DeepClone() });
                                success = true;
                            }
                            catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                            {
                                if (sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                                lastError = ex.Message;
                            }
                        }
                        if (success) break;
                    }
                    if (!success) problems.Add(new JObject { ["id"] = move["id"].DeepClone(), ["segment"] = move["segment"].DeepClone(), ["reason"] = lastError });
                }
                budget.Check();
                var skipped = new JArray(); var resultBoxes = CollectAnnotationBoxes(doc, view, selection, Bool(args, "moveTags", true), Bool(args, "moveDimensions", true), skipped);
                var leaderSkippedAfter = new JArray(); var resultLeaders = CollectAnnotationLeaders(doc, view, leaderSkippedAfter);
                var issues = AnnotationIssues(resultBoxes, model, resultLeaders, clearance, 10001, budget);
                var result = new JObject { ["applied"] = moved.Count > 0, ["moved"] = moved, ["problems"] = problems,
                    ["skipped"] = skipped, ["leaderSkipped"] = leaderSkippedAfter, ["modelSkipped"] = payload["modelSkipped"].DeepClone(),
                    ["overlapsBefore"] = payload["before"].DeepClone(), ["overlapsAfter"] = issues.Count,
                    ["remainingOverlaps"] = new JArray(issues.Take(100).Select(x => x.DeepClone())), ["overlapsTruncated"] = issues.Count > 100,
                    ["limitations"] = "Text extents and attached leader ends are estimated; linked-model visibility and unhandled symbols require visual review. Leader contact with its own tagged element is allowed." };
                return result;
            }, out warnings);
            AddWarnings(outcome, warnings);
            return outcome;
        }
    }
}
