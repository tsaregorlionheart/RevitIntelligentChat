using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;
using P2 = RevitIntelligentChat.Core.Revit.AnnotationGeometry2D.Point;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        private sealed class AnnotationObstacle
        {
            public long Id, LinkId;
            public string Kind;
            public P2 A, B;
            public double Radius;
            public AnnotationBox Box;
            public JObject Snapshot() => new JObject { ["id"] = Id, ["linkId"] = LinkId, ["kind"] = Kind,
                ["ax"] = A.X, ["ay"] = A.Y, ["bx"] = B.X, ["by"] = B.Y, ["radius"] = Radius,
                ["box"] = Box == null ? null : new JArray(Box.X0, Box.Y0, Box.X1, Box.Y1) };
        }

        private sealed class AnnotationLeader
        {
            public long Id, HostId, LinkId;
            public int Segment = -1;
            public bool Visible, Attached, HasElbow, HasAnchorCurve;
            public P2 Head, End, Elbow, AnchorA, AnchorB;
            public string Source;
            public AnnotationLeader WithHead(double dx, double dy, bool addLeader)
            {
                var p = new P2(Head.X + dx, Head.Y + dy);
                var end = Attached && HasAnchorCurve ? AnnotationGeometry2D.ClosestPoint(AnchorA, AnchorB, p) : End;
                return new AnnotationLeader { Id = Id, Segment = Segment, HostId = HostId, LinkId = LinkId, Visible = Visible || addLeader,
                    Attached = Attached, HasElbow = HasElbow, HasAnchorCurve = HasAnchorCurve, Head = p, End = end,
                    Elbow = Elbow, AnchorA = AnchorA, AnchorB = AnchorB, Source = Source };
            }
            public IEnumerable<Tuple<P2, P2>> Segments()
            {
                if (!Visible) yield break;
                if (HasElbow) { yield return Tuple.Create(Head, Elbow); yield return Tuple.Create(Elbow, End); }
                else yield return Tuple.Create(Head, End);
            }
            public JObject Snapshot() => new JObject { ["id"] = Id, ["segment"] = Segment, ["hostId"] = HostId, ["linkId"] = LinkId,
                ["visible"] = Visible, ["attached"] = Attached, ["hasElbow"] = HasElbow, ["hasAnchorCurve"] = HasAnchorCurve,
                ["hx"] = Head.X, ["hy"] = Head.Y, ["ex"] = End.X, ["ey"] = End.Y,
                ["elbowX"] = Elbow.X, ["elbowY"] = Elbow.Y, ["ax"] = AnchorA.X, ["ay"] = AnchorA.Y,
                ["bx"] = AnchorB.X, ["by"] = AnchorB.Y, ["source"] = Source };
        }

        private static P2 AnnotationPoint(View view, XYZ point) => new P2(point.DotProduct(view.RightDirection), point.DotProduct(view.UpDirection));

        private static AnnotationBox AnnotationProjectedBounds(BoundingBoxXYZ b, View view, Transform transform)
        {
            if (b == null) return null;
            var points = new List<P2>();
            foreach (var x in new[] { b.Min.X, b.Max.X }) foreach (var y in new[] { b.Min.Y, b.Max.Y }) foreach (var z in new[] { b.Min.Z, b.Max.Z })
                points.Add(AnnotationPoint(view, transform.OfPoint(b.Transform.OfPoint(new XYZ(x, y, z)))));
            return new AnnotationBox { X0 = points.Min(p => p.X), X1 = points.Max(p => p.X), Y0 = points.Min(p => p.Y), Y1 = points.Max(p => p.Y) };
        }

        private static bool AnnotationBoxesNear(AnnotationBox a, AnnotationBox b, double padding)
        {
            return a != null && b != null && a.X0 <= b.X1 + padding && a.X1 + padding >= b.X0 &&
                a.Y0 <= b.Y1 + padding && a.Y1 + padding >= b.Y0;
        }

        private static Tuple<double, double> AnnotationViewElevationRange(Document doc, View view)
        {
            if (view is ViewPlan plan && plan.GenLevel != null)
            {
                var range = plan.GetViewRange();
                Func<PlanViewPlane, double> elevation = plane =>
                {
                    var level = doc.GetElement(range.GetLevelId(plane)) as Level;
                    return (level?.Elevation ?? plan.GenLevel.Elevation) + range.GetOffset(plane);
                };
                var top = elevation(PlanViewPlane.TopClipPlane); var bottom = Math.Min(elevation(PlanViewPlane.BottomClipPlane), elevation(PlanViewPlane.ViewDepthPlane));
                return Tuple.Create(Math.Min(top, bottom), Math.Max(top, bottom));
            }
            if (view.CropBoxActive && view.CropBox != null)
            {
                var b = view.CropBox; var zs = new List<double>();
                foreach (var x in new[] { b.Min.X, b.Max.X }) foreach (var y in new[] { b.Min.Y, b.Max.Y }) foreach (var z in new[] { b.Min.Z, b.Max.Z })
                    zs.Add(b.Transform.OfPoint(new XYZ(x, y, z)).Z);
                return Tuple.Create(zs.Min(), zs.Max());
            }
            return null;
        }

        private static double AnnotationCurveRadius(Element e, View view)
        {
            if (e is Wall wall) return wall.Width; // Covers non-centred wall location lines and compound layers.
            if (e is MEPCurve mep)
            {
                try
                {
                    var sizes = mep.ConnectorManager.Connectors.Cast<Connector>().Where(c => c.ConnectorType == ConnectorType.End)
                        .Select(c => c.Shape == ConnectorProfileType.Round ? c.Radius :
                            c.Shape == ConnectorProfileType.Rectangular || c.Shape == ConnectorProfileType.Oval ? Math.Max(c.Width, c.Height) / 2 : 0).ToList();
                    if (sizes.Count > 0) return sizes.Max();
                }
                catch (Exception) { }
            }
            return 0;
        }

        private static void AddAnnotationModelElement(List<AnnotationObstacle> result, Element element, View view,
            Transform transform, long linkId, AnnotationBox region, Tuple<double, double> zRange, JArray skipped)
        {
            try
            {
                var b = element.get_BoundingBox(linkId == 0 ? view : null) ?? element.get_BoundingBox(null);
                if (b == null) { skipped.Add(new JObject { ["id"] = IdValue(element.Id), ["linkId"] = linkId, ["reason"] = "Model element has no bounding box." }); return; }
                if (zRange != null)
                {
                    var zs = new List<double>();
                    foreach (var x in new[] { b.Min.X, b.Max.X }) foreach (var y in new[] { b.Min.Y, b.Max.Y }) foreach (var z in new[] { b.Min.Z, b.Max.Z })
                        zs.Add(transform.OfPoint(b.Transform.OfPoint(new XYZ(x, y, z))).Z);
                    if (zs.Max() < zRange.Item1 - FromMm(10) || zs.Min() > zRange.Item2 + FromMm(10)) return;
                }
                var projected = AnnotationProjectedBounds(b, view, transform);
                if (!AnnotationBoxesNear(projected, region, 0)) return;
                Curve curve = null;
                if (element is CurveElement ce) curve = ce.GeometryCurve;
                else if (element is Grid grid) curve = grid.Curve;
                else if (element is MEPCurve || (element is Wall && view is ViewPlan)) curve = (element.Location as LocationCurve)?.Curve;
                if (curve != null)
                {
                    var pts = curve.Tessellate().Select(p => AnnotationPoint(view, transform.OfPoint(p))).ToList();
                    var radius = AnnotationCurveRadius(element, view);
                    if (element is Wall && view is ViewPlan && pts.Count == 2)
                    {
                        var dx = pts[1].X - pts[0].X; var dy = pts[1].Y - pts[0].Y; var length = Math.Sqrt(dx * dx + dy * dy);
                        if (length > 1e-8)
                        {
                            var nx = -dy / length; var ny = dx / length; var baseline = nx * pts[0].X + ny * pts[0].Y;
                            var offsets = new List<double>();
                            foreach (var x in new[] { b.Min.X, b.Max.X }) foreach (var y in new[] { b.Min.Y, b.Max.Y }) foreach (var z in new[] { b.Min.Z, b.Max.Z })
                            {
                                var q = AnnotationPoint(view, transform.OfPoint(b.Transform.OfPoint(new XYZ(x, y, z))));
                                offsets.Add(Math.Abs(nx * q.X + ny * q.Y - baseline));
                            }
                            radius = Math.Min(radius, offsets.Max());
                        }
                    }
                    for (var i = 1; i < pts.Count; i++)
                    {
                        var a = pts[i - 1]; var c = pts[i];
                        var extent = new AnnotationBox { X0 = Math.Min(a.X, c.X) - radius, X1 = Math.Max(a.X, c.X) + radius,
                            Y0 = Math.Min(a.Y, c.Y) - radius, Y1 = Math.Max(a.Y, c.Y) + radius };
                        if (AnnotationBoxesNear(extent, region, 0)) result.Add(new AnnotationObstacle { Id = IdValue(element.Id), LinkId = linkId,
                            Kind = element.Category?.Name ?? element.GetType().Name, A = a, B = c, Radius = radius });
                    }
                }
                else result.Add(new AnnotationObstacle { Id = IdValue(element.Id), LinkId = linkId,
                    Kind = element.Category?.Name ?? element.GetType().Name, Box = projected });
            }
            catch (Exception ex) { skipped.Add(new JObject { ["id"] = IdValue(element.Id), ["linkId"] = linkId, ["reason"] = ex.Message }); }
        }

        private static List<AnnotationObstacle> CollectAnnotationObstacles(Document doc, View view, AnnotationBox region, JArray skipped, AnnotationBudget budget)
        {
            var result = new List<AnnotationObstacle>(); var zRange = AnnotationViewElevationRange(doc, view);
            var drafting = view.ViewType == ViewType.DraftingView || view.ViewType == ViewType.Legend;
            if (zRange == null && !drafting) throw new ToolFailure("The view has no usable depth or elevation range for checking linked model geometry.");
            var categories = new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_FlexDuctCurves,
                BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_CableTray, BuiltInCategory.OST_Conduit, BuiltInCategory.OST_Lines,
                BuiltInCategory.OST_Grids, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming,
                BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_DuctTerminal, BuiltInCategory.OST_MechanicalEquipment };
            var filter = new ElementMulticategoryFilter(categories.ToList());
            foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().WherePasses(filter))
                AddAnnotationModelElement(result, e, view, Transform.Identity, 0, region, zRange, skipped);
            foreach (var link in drafting ? Enumerable.Empty<RevitLinkInstance>() : new FilteredElementCollector(doc, view.Id).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                budget.Check();
                if (result.Count > 10000) throw new ToolFailure("Too many model obstacles. Use a smaller view crop.");
                var linked = link.GetLinkDocument();
                if (linked == null) { skipped.Add(new JObject { ["linkId"] = IdValue(link.Id), ["reason"] = "Linked model is unloaded." }); continue; }
                foreach (var e in new FilteredElementCollector(linked).WhereElementIsNotElementType().WherePasses(filter))
                {
                    budget.Check();
                    if (result.Count > 10000) throw new ToolFailure("Too many model obstacles. Use a smaller view crop.");
                    if (e.ViewSpecific || e is Grid) continue;
                    AddAnnotationModelElement(result, e, view, link.GetTotalTransform(), IdValue(link.Id), region, zRange, skipped);
                }
            }
            budget.Check();
            return result.OrderBy(x => x.LinkId).ThenBy(x => x.Id).ThenBy(x => x.A.X).ThenBy(x => x.A.Y).ToList();
        }

        private static bool AnnotationAnchor(Element element, Transform transform, View view, P2 head,
            out P2 end, out P2 a, out P2 b)
        {
            end = default(P2); a = default(P2); b = default(P2);
            var lc = element?.Location as LocationCurve;
            if (lc?.Curve != null)
            {
                var points = lc.Curve.Tessellate().Select(p => AnnotationPoint(view, transform.OfPoint(p))).ToList();
                var best = double.MaxValue;
                for (var i = 1; i < points.Count; i++)
                {
                    var candidate = AnnotationGeometry2D.ClosestPoint(points[i - 1], points[i], head);
                    var dist = AnnotationGeometry2D.DistanceSquared(head, candidate);
                    if (dist >= best) continue;
                    best = dist; end = candidate; a = points[i - 1]; b = points[i];
                }
                return best < double.MaxValue;
            }
            var lp = element?.Location as LocationPoint;
            if (lp != null) { end = AnnotationPoint(view, transform.OfPoint(lp.Point)); return false; }
            var box = AnnotationProjectedBounds(element?.get_BoundingBox(null), view, transform);
            if (box != null)
            {
                end = new P2(Math.Max(box.X0, Math.Min(box.X1, head.X)), Math.Max(box.Y0, Math.Min(box.Y1, head.Y)));
                return false;
            }
            throw new ToolFailure("Could not locate the tagged element for the leader.");
        }

        private static Tuple<Element, Transform, long, long> AnnotationReferenceTarget(Document doc, Reference reference)
        {
            var owner = doc.GetElement(reference.ElementId);
            if (owner is RevitLinkInstance link && reference.LinkedElementId != ElementId.InvalidElementId)
            {
                var linked = link.GetLinkDocument();
                if (linked == null) throw new ToolFailure("Leader references an unloaded link.");
                return Tuple.Create(linked.GetElement(reference.LinkedElementId), link.GetTotalTransform(), IdValue(link.Id), IdValue(reference.LinkedElementId));
            }
            return Tuple.Create(owner, Transform.Identity, 0L, IdValue(reference.ElementId));
        }

        private static List<AnnotationLeader> CollectAnnotationLeaders(Document doc, View view, JArray skipped)
        {
            var result = new List<AnnotationLeader>();
            var elements = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType()
                .Where(e => e is IndependentTag || e is SpatialElementTag || e is Dimension || e is TextNote)
                .OrderBy(e => IdValue(e.Id)).ToList();
            foreach (var e in elements)
            {
                try
                {
                    if (e is IndependentTag tag)
                    {
                        var head = AnnotationPoint(view, tag.TagHeadPosition);
#if REVIT2022_OR_LATER
                        var references = tag.GetTaggedReferences().ToList();
                        if (references.Count == 0) throw new ToolFailure("No tagged reference for the leader.");
                        foreach (var reference in references)
                        {
                            var target = AnnotationReferenceTarget(doc, reference);
                            if (target.Item1 == null) throw new ToolFailure("The tagged element was not found.");
                            P2 end, a, b; var hasCurve = AnnotationAnchor(target.Item1, target.Item2, view, head, out end, out a, out b);
                            var attached = !tag.HasLeader || tag.LeaderEndCondition == LeaderEndCondition.Attached;
                            if (tag.HasLeader && !attached) end = AnnotationPoint(view, tag.GetLeaderEnd(reference));
                            var hasElbow = tag.HasLeader && tag.HasLeaderElbow(reference);
                            var elbow = hasElbow ? AnnotationPoint(view, tag.GetLeaderElbow(reference)) : default(P2);
                            result.Add(new AnnotationLeader { Id = IdValue(tag.Id), HostId = target.Item4, LinkId = target.Item3,
                                Visible = tag.HasLeader, Attached = attached, HasElbow = hasElbow, HasAnchorCurve = hasCurve,
                                Head = head, End = end, Elbow = elbow, AnchorA = a, AnchorB = b,
                                Source = attached ? "attached end estimated from tagged element" : "free leader" });
                        }
#else
                        var id = tag.TaggedLocalElementId; var target = doc.GetElement(id);
                        if (target == null) throw new ToolFailure("No local tagged element for the leader.");
                        P2 end, a, b; var hasCurve = AnnotationAnchor(target, Transform.Identity, view, head, out end, out a, out b);
                        var attached = !tag.HasLeader || tag.LeaderEndCondition == LeaderEndCondition.Attached;
                        if (tag.HasLeader && !attached) end = AnnotationPoint(view, tag.LeaderEnd);
                        var elbow = tag.HasLeader ? AnnotationPoint(view, tag.LeaderElbow) : default(P2);
                        result.Add(new AnnotationLeader { Id = IdValue(tag.Id), HostId = IdValue(id), Visible = tag.HasLeader,
                            Attached = attached, HasElbow = tag.HasLeader, HasAnchorCurve = hasCurve, Head = head, End = end,
                            Elbow = elbow, AnchorA = a, AnchorB = b, Source = "legacy leader" });
#endif
                    }
                    else if (e is SpatialElementTag spatial)
                    {
                        Element target = (spatial as RoomTag)?.Room as Element ?? (spatial as AreaTag)?.Area as Element ??
                            (spatial as SpaceTag)?.Space as Element;
                        if (target == null) throw new ToolFailure("No local spatial element for the tag leader.");
                        var head = AnnotationPoint(view, spatial.TagHeadPosition); P2 end, a, b;
                        var hasCurve = AnnotationAnchor(target, Transform.Identity, view, head, out end, out a, out b);
                        if (spatial.HasLeader) end = AnnotationPoint(view, spatial.LeaderEnd);
                        var elbow = spatial.HasLeader ? AnnotationPoint(view, spatial.LeaderElbow) : default(P2);
                        result.Add(new AnnotationLeader { Id = IdValue(spatial.Id), HostId = IdValue(target.Id), Visible = spatial.HasLeader,
                            Attached = !spatial.HasLeader, HasElbow = spatial.HasLeader, HasAnchorCurve = hasCurve, Head = head, End = end,
                            Elbow = elbow, AnchorA = a, AnchorB = b, Source = spatial.HasLeader ? "spatial leader" : "estimated spatial anchor" });
                    }
                    else if (e is TextNote note)
                    {
                        foreach (var leader in note.GetLeaders())
                            result.Add(new AnnotationLeader { Id = IdValue(note.Id), Visible = true, Head = AnnotationPoint(view, leader.Anchor),
                                Elbow = AnnotationPoint(view, leader.Elbow), End = AnnotationPoint(view, leader.End),
                                HasElbow = leader.LeaderShape != LeaderShape.Straight, Source = "text note leader" });
                    }
#if REVIT2021_OR_LATER
                    else if (e is Dimension dim && dim.HasLeader)
#else
                    else if (e is Dimension dim && dim.get_Parameter(BuiltInParameter.DIM_LEADER)?.AsInteger() == 1)
#endif
                    {
                        if (dim.NumberOfSegments == 0)
                            result.Add(new AnnotationLeader { Id = IdValue(dim.Id), Visible = true, Head = AnnotationPoint(view, dim.TextPosition),
                                End = AnnotationPoint(view, dim.LeaderEndPosition), Source = "dimension leader" });
                        else
                        {
                            var index = 0;
                            foreach (DimensionSegment s in dim.Segments)
                            {
                                try { result.Add(new AnnotationLeader { Id = IdValue(dim.Id), Segment = index, Visible = true,
                                    Head = AnnotationPoint(view, s.TextPosition), End = AnnotationPoint(view, s.LeaderEndPosition), Source = "dimension leader" }); }
                                catch (Exception ex) { skipped.Add(new JObject { ["id"] = IdValue(dim.Id), ["segment"] = index, ["reason"] = ex.Message }); }
                                index++;
                            }
                        }
                    }
                }
                catch (Exception ex) { skipped.Add(new JObject { ["id"] = IdValue(e.Id), ["reason"] = "Leader: " + ex.Message }); }
            }
            return result.OrderBy(x => x.Id).ThenBy(x => x.Segment).ThenBy(x => x.LinkId).ThenBy(x => x.HostId).ToList();
        }

        private static bool AnnotationObstacleHitsBox(AnnotationObstacle obstacle, AnnotationBox box, double clearance)
        {
            if (obstacle.Box != null) return AnnotationOverlaps(obstacle.Box, box, clearance);
            return AnnotationGeometry2D.SegmentIntersectsRectangle(obstacle.A, obstacle.B, box.X0, box.Y0, box.X1, box.Y1,
                obstacle.Radius + clearance);
        }

        private static bool AnnotationObstacleHitsSegment(AnnotationObstacle obstacle, P2 a, P2 b, double clearance)
        {
            if (obstacle.Box != null)
                return AnnotationGeometry2D.SegmentIntersectsRectangle(a, b, obstacle.Box.X0, obstacle.Box.Y0, obstacle.Box.X1, obstacle.Box.Y1, clearance);
            return AnnotationGeometry2D.SegmentsWithinDistance(a, b, obstacle.A, obstacle.B, obstacle.Radius + clearance);
        }

        private static bool AnnotationLeadersCross(P2 a, P2 b, P2 c, P2 d, double clearance)
        {
            const double tolerance = 1e-8;
            var shared = AnnotationGeometry2D.DistanceSquared(a, c) < tolerance * tolerance || AnnotationGeometry2D.DistanceSquared(a, d) < tolerance * tolerance ||
                AnnotationGeometry2D.DistanceSquared(b, c) < tolerance * tolerance || AnnotationGeometry2D.DistanceSquared(b, d) < tolerance * tolerance;
            if (shared)
            {
                var cross = (b.X - a.X) * (d.Y - c.Y) - (b.Y - a.Y) * (d.X - c.X);
                if (Math.Abs(cross) > 1e-10) return false; // Common endpoint only is a valid attachment.
                var axisX = Math.Abs(b.X - a.X) >= Math.Abs(b.Y - a.Y);
                var a0 = axisX ? a.X : a.Y; var a1 = axisX ? b.X : b.Y;
                var b0 = axisX ? c.X : c.Y; var b1 = axisX ? d.X : d.Y;
                if (Math.Min(Math.Max(a0, a1), Math.Max(b0, b1)) - Math.Max(Math.Min(a0, a1), Math.Min(b0, b1)) <= tolerance)
                    return false; // Collinear segments only touch at their endpoint.
            }
            return AnnotationGeometry2D.SegmentsWithinDistance(a, b, c, d, clearance);
        }

        private static bool AnnotationLeaderHitsObstacle(AnnotationLeader leader, AnnotationObstacle obstacle, double clearance)
        {
            var own = obstacle.Id == leader.HostId && obstacle.LinkId == leader.LinkId && leader.HostId != 0;
            foreach (var segment in leader.Segments())
            {
                var a = segment.Item1; var b = segment.Item2;
                if (own && AnnotationGeometry2D.DistanceSquared(b, leader.End) < 1e-12)
                {
                    // The last part of the leader must touch its tagged element; trim only that attachment zone.
                    var radius = obstacle.Box == null ? obstacle.Radius : Math.Sqrt(
                        Math.Pow(obstacle.Box.X1 - obstacle.Box.X0, 2) + Math.Pow(obstacle.Box.Y1 - obstacle.Box.Y0, 2)) / 2;
                    var dx = b.X - a.X; var dy = b.Y - a.Y; var length = Math.Sqrt(dx * dx + dy * dy);
                    var trim = 2 * (radius + clearance);
                    if (length <= trim + 1e-9) continue;
                    b = new P2(b.X - dx / length * trim, b.Y - dy / length * trim);
                }
                if (AnnotationObstacleHitsSegment(obstacle, a, b, clearance)) return true;
            }
            return false;
        }

        private static bool AnnotationSameOwner(AnnotationBox box, AnnotationLeader leader) => box.Id == leader.Id && box.Segment == leader.Segment;

        private static JArray AnnotationIssues(List<AnnotationBox> boxes, List<AnnotationObstacle> model,
            List<AnnotationLeader> leaders, double clearance, int limit, AnnotationBudget budget)
        {
            var result = new JArray(); var seen = new HashSet<string>();
            Action<string, long, int, long, int, long> add = (kind, first, segment, second, secondSegment, link) =>
            {
                if (!seen.Add(kind + ":" + first + ":" + segment + ":" + second + ":" + secondSegment + ":" + link)) return;
                if (result.Count < limit) result.Add(new JObject { ["kind"] = kind, ["firstId"] = first, ["firstSegment"] = segment,
                    ["secondId"] = second, ["secondSegment"] = secondSegment, ["secondLinkId"] = link });
            };
            for (var i = 0; i < boxes.Count; i++)
            {
                budget.Check();
                for (var j = i + 1; j < boxes.Count; j++)
                    if (AnnotationOverlaps(boxes[i], boxes[j], clearance)) add("annotation-annotation", boxes[i].Id, boxes[i].Segment, boxes[j].Id, boxes[j].Segment, 0);
                foreach (var obstacle in model)
                    if (AnnotationObstacleHitsBox(obstacle, boxes[i], clearance)) add("annotation-model", boxes[i].Id, boxes[i].Segment, obstacle.Id, -1, obstacle.LinkId);
                foreach (var leader in leaders.Where(l => l.Visible && !AnnotationSameOwner(boxes[i], l)))
                    if (leader.Segments().Any(s => AnnotationGeometry2D.SegmentIntersectsRectangle(s.Item1, s.Item2,
                        boxes[i].X0, boxes[i].Y0, boxes[i].X1, boxes[i].Y1, clearance)))
                        add("annotation-leader", boxes[i].Id, boxes[i].Segment, leader.Id, leader.Segment, 0);
            }
            for (var i = 0; i < leaders.Count; i++)
            {
                budget.Check();
                var leader = leaders[i]; if (!leader.Visible) continue;
                foreach (var obstacle in model)
                {
                    if (AnnotationLeaderHitsObstacle(leader, obstacle, clearance))
                        add("leader-model", leader.Id, leader.Segment, obstacle.Id, -1, obstacle.LinkId);
                }
                for (var j = i + 1; j < leaders.Count; j++)
                    if (leaders[j].Visible && leader.Segments().Any(s => leaders[j].Segments().Any(t => AnnotationLeadersCross(s.Item1, s.Item2, t.Item1, t.Item2, 0))))
                        add("leader-leader", leader.Id, leader.Segment, leaders[j].Id, leaders[j].Segment, 0);
            }
            return result;
        }

        private static bool AnnotationItemHasIssue(AnnotationBox item, List<AnnotationBox> boxes, List<AnnotationObstacle> model,
            List<AnnotationLeader> leaders, double clearance)
        {
            if (boxes.Any(b => b != item && AnnotationOverlaps(item, b, clearance))) return true;
            if (model.Any(o => AnnotationObstacleHitsBox(o, item, clearance))) return true;
            if (leaders.Where(l => l.Visible && !AnnotationSameOwner(item, l)).Any(l => l.Segments().Any(s =>
                AnnotationGeometry2D.SegmentIntersectsRectangle(s.Item1, s.Item2, item.X0, item.Y0, item.X1, item.Y1, clearance)))) return true;
            foreach (var own in leaders.Where(l => l.Visible && AnnotationSameOwner(item, l)))
            {
                if (model.Any(o => AnnotationLeaderHitsObstacle(own, o, clearance))) return true;
                if (boxes.Where(b => !AnnotationSameOwner(b, own)).Any(b => own.Segments().Any(s =>
                    AnnotationGeometry2D.SegmentIntersectsRectangle(s.Item1, s.Item2, b.X0, b.Y0, b.X1, b.Y1, clearance)))) return true;
                if (leaders.Where(l => l.Visible && l != own).Any(l =>
                    own.Segments().Any(s => l.Segments().Any(t => AnnotationLeadersCross(s.Item1, s.Item2, t.Item1, t.Item2, 0))))) return true;
            }
            return false;
        }

        private static List<AnnotationObstacle> AnnotationObstaclesFromSnapshot(JArray snapshot)
        {
            var result = new List<AnnotationObstacle>();
            foreach (JObject o in snapshot)
            {
                var b = o["box"] as JArray;
                result.Add(new AnnotationObstacle { Id = (long)o["id"], LinkId = (long)o["linkId"], Kind = (string)o["kind"],
                    A = new P2((double)o["ax"], (double)o["ay"]), B = new P2((double)o["bx"], (double)o["by"]), Radius = (double)o["radius"],
                    Box = b == null ? null : new AnnotationBox { X0 = (double)b[0], Y0 = (double)b[1], X1 = (double)b[2], Y1 = (double)b[3] } });
            }
            return result;
        }
    }
}
