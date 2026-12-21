using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        private sealed class SizeLink { public long Owner; public int Port; }
        private sealed class SizePort
        {
            public long Owner; public int Id; public ConnectorType Kind; public Connector Connector;
            public string Shape, Direction; public double Width, Height, Area; public XYZ Axis, Origin;
            public bool? Connected; public readonly List<SizeLink> Links = new List<SizeLink>();
            public string Key => Owner + ":" + Id;
            public JObject Json() => new JObject { ["elementId"] = Owner, ["connectorId"] = Id,
                ["shape"] = Shape, ["widthMm"] = Math.Round(Width, 2), ["heightMm"] = Math.Round(Height, 2),
                ["areaMm2"] = Math.Round(Area, 1), ["flowDirection"] = Direction ?? "unknown" };
        }
        private sealed class SizeNode
        {
            public Element Element; public int Depth; public readonly List<SizePort> Ports = new List<SizePort>();
            public long Id => IdValue(Element.Id);
        }
        private sealed class SizeAdjacent { public SizePort Port; public long? TransitionId; }

        private static bool SizeCategory(Element e, params BuiltInCategory[] categories) => e?.Category != null &&
            categories.Any(c => IdValue(e.Category.Id) == (long)c);
        private static bool SizeEquipment(Element e) => SizeCategory(e, BuiltInCategory.OST_DuctAccessory, BuiltInCategory.OST_PipeAccessory,
            BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_DuctTerminal);
        private static bool SizeBoundary(Element e) => SizeCategory(e, BuiltInCategory.OST_MechanicalEquipment,
            BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_DuctTerminal);
        private static bool SizeFitting(Element e) => SizeCategory(e, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_PipeFitting);
        private static bool SizePhysical(Connector c, Domain domain) => c != null && c.Domain == domain &&
            (c.ConnectorType == ConnectorType.End || c.ConnectorType == ConnectorType.Curve);

        private static SizePort SizeReadPort(Element owner, Connector c)
        {
            var p = new SizePort { Owner = IdValue(owner.Id), Id = c.Id, Kind = c.ConnectorType, Connector = c,
                Shape = c.Shape.ToString(), Origin = c.Origin };
            if (c.Shape == ConnectorProfileType.Round) p.Width = ToMm(c.Radius * 2);
            else if (c.Shape == ConnectorProfileType.Rectangular || c.Shape == ConnectorProfileType.Oval)
            { p.Width = ToMm(c.Width); p.Height = ToMm(c.Height); }
            p.Area = MepNetworkSizeRules.Area(p.Shape, p.Width, p.Height);
            try { p.Axis = c.CoordinateSystem?.BasisZ; } catch (Exception) { }
            try { p.Direction = c.Direction.ToString(); } catch (Exception) { }
            try { p.Connected = c.IsConnected; } catch (Exception) { }
            foreach (Connector other in c.AllRefs)
            {
                if (!SizePhysical(other, c.Domain) || other.Owner == null || other.Owner.Id == owner.Id || other.Owner is MEPSystem) continue;
                if (!c.IsConnectedTo(other)) continue;
                p.Links.Add(new SizeLink { Owner = IdValue(other.Owner.Id), Port = other.Id });
            }
            return p;
        }

        private static SizePort SizeOther(SizePort p, Dictionary<string, SizePort> ports, SizeLink link)
        {
            ports.TryGetValue(link.Owner + ":" + link.Port, out var other); return other;
        }

        private static SizeAdjacent SizeThroughFitting(SizeNode fitting, SizePort entered, Dictionary<long, SizeNode> nodes,
            Dictionary<string, SizePort> ports, bool requireChange)
        {
            if (!SizeFitting(fitting.Element)) return null;
            var ends = fitting.Ports.Where(x => x.Kind == ConnectorType.End && x.Area > 0).ToList();
            if (ends.Count != 2) return null;
            var far = ends.FirstOrDefault(x => x.Id != entered.Id); if (far == null) return null;
            if (requireChange && !MepNetworkSizeRules.Larger(Math.Max(entered.Area, far.Area), Math.Min(entered.Area, far.Area), 0.1)) return null;
            foreach (var next in far.Links)
                if (nodes.TryGetValue(next.Owner, out var n2) && n2.Element is MEPCurve)
                {
                    var run = SizeOther(far, ports, next);
                    if (run != null && run.Area > 0) return new SizeAdjacent { Port = run, TransitionId = fitting.Id };
                }
            return null;
        }

        // Resolve through one fitting, optionally behind a short, unbranched stub next to a tee.
        // Never follow a connector through equipment or an accessory.
        private static SizeAdjacent SizeAdjacentRun(SizePort p, Dictionary<long, SizeNode> nodes, Dictionary<string, SizePort> ports, bool traceShortStub = false)
        {
            foreach (var link in p.Links)
            {
                if (!nodes.TryGetValue(link.Owner, out var n)) continue;
                var other = SizeOther(p, ports, link); if (other == null) continue;
                if (n.Element is MEPCurve run && other.Area > 0)
                {
                    var curve = (run.Location as LocationCurve)?.Curve;
                    var ends = n.Ports.Where(x => x.Kind == ConnectorType.End).ToList();
                    if (traceShortStub && curve != null && ToMm(curve.Length) <= 1000 && ends.Count == 2 &&
                        !n.Ports.Any(x => x.Kind == ConnectorType.Curve && x.Links.Count > 0))
                    {
                        var farEnd = ends.FirstOrDefault(x => x.Id != other.Id);
                        if (farEnd != null) foreach (var l in farEnd.Links)
                            if (nodes.TryGetValue(l.Owner, out var fitting))
                            {
                                var entered = SizeOther(farEnd, ports, l);
                                var resolved = entered == null ? null : SizeThroughFitting(fitting, entered, nodes, ports, true);
                                if (resolved != null) return resolved;
                            }
                    }
                    return new SizeAdjacent { Port = other };
                }
                var through = SizeThroughFitting(n, other, nodes, ports, false);
                if (through != null) return through;
            }
            return null;
        }

        private static List<long> SizeNearEquipment(SizeNode n, Dictionary<long, SizeNode> nodes, double maxLengthMm)
        {
            var result = new HashSet<long>();
            foreach (var p in n.Ports) foreach (var l in p.Links)
            {
                if (!nodes.TryGetValue(l.Owner, out var other)) continue;
                if (SizeEquipment(other.Element)) result.Add(other.Id);
                else if (other.Element is MEPCurve run && (run.Location as LocationCurve)?.Curve != null &&
                         ToMm(((LocationCurve)run.Location).Curve.Length) <= maxLengthMm)
                    foreach (var rp in other.Ports) foreach (var rl in rp.Links)
                        if (nodes.TryGetValue(rl.Owner, out var end) && SizeEquipment(end.Element)) result.Add(end.Id);
            }
            return result.OrderBy(x => x).ToList();
        }

        private static bool? SizeFlowPolicy(string policy, string classification)
        {
            if (policy == "increaseAlongFlow") return true;
            if (policy == "decreaseAlongFlow") return false;
            if (policy != "auto" || string.IsNullOrEmpty(classification)) return null;
            var x = classification.ToLowerInvariant();
            if (x == "supplyair" || x == "supplyhydronic" || x == "domestichotwater" || x == "domesticcoldwater" || x.StartsWith("fireprotect")) return false;
            if (x == "returnair" || x == "exhaustair" || x == "returnhydronic" || x == "sanitary" || x == "storm") return true;
            return null;
        }

        private RevitReadResult CheckMepNetworkSizes(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app); var id = OptLong(args, "elementId");
            if (!id.HasValue) throw new ToolFailure("elementId is required.");
            var start = GetElement(doc, id.Value); var manager = ConnectorManagerOf(start);
            if (manager == null) throw new ToolFailure("The starting element has no MEP connectors.");
            var maxElements = Int(args, "maxElements", 2000); var limit = Int(args, "limit", 200);
            var tolerance = OptNum(args, "tolerancePercent") ?? 5.0; var accessoryDistance = OptNum(args, "accessoryDistanceMm") ?? 1000.0;
            var policy = Str(args, "flowPolicy", "auto") ?? "auto"; var stop = Bool(args, "stopAtEquipment", true);
            if (maxElements < 1 || maxElements > 10000 || limit < 1 || limit > 1000 || tolerance < 0 || tolerance > 100 || accessoryDistance < 0 || accessoryDistance > 10000)
                throw new ToolFailure("maxElements 1–10000, limit 1–1000, tolerancePercent 0–100 and accessoryDistanceMm 0–10000 are required.");
            if (!new[] { "auto", "increaseAlongFlow", "decreaseAlongFlow", "off" }.Contains(policy)) throw new ToolFailure("Unknown flowPolicy.");
            var requestedDomain = Str(args, "domain", "auto") ?? "auto";
            if (!new[] { "auto", "duct", "pipe" }.Contains(requestedDomain)) throw new ToolFailure("domain must be auto, duct or pipe.");
            var available = manager.Connectors.Cast<Connector>().Where(c => c.Domain == Domain.DomainHvac || c.Domain == Domain.DomainPiping).ToList();
            var domains = available.Select(c => c.Domain).Distinct().ToList();
            if (domains.Count == 0) throw new ToolFailure("The element has no HVAC or piping connector.");
            if (requestedDomain == "auto" && domains.Count > 1) throw new ToolFailure("The starting element has HVAC and piping connectors; specify domain=duct or domain=pipe.");
            var domain = requestedDomain == "duct" ? Domain.DomainHvac : requestedDomain == "pipe" ? Domain.DomainPiping : domains[0];
            if (!domains.Contains(domain)) throw new ToolFailure("The starting element has no connector in the requested domain.");
            string systemName = null, classification = null;
            try
            {
                var system = available.Where(c => c.Domain == domain).Select(c => { try { return c.MEPSystem; } catch (Exception) { return null; } }).FirstOrDefault(s => s != null);
                systemName = system?.Name;
                if (system is MechanicalSystem ms) classification = ms.SystemType.ToString();
                else if (system is PipingSystem ps) classification = ps.SystemType.ToString();
            }
            catch (Exception) { }
            var expected = SizeFlowPolicy(policy, classification);
            var nodes = new Dictionary<long, SizeNode>(); var ports = new Dictionary<string, SizePort>();
            var queued = new HashSet<long> { id.Value }; var queue = new Queue<Tuple<Element, int>>();
            var skipped = new JArray(); var stopped = new HashSet<long>(); queue.Enqueue(Tuple.Create(start, 0));
            while (queue.Count > 0 && nodes.Count < maxElements)
            {
                var pair = queue.Dequeue(); var e = pair.Item1; var n = new SizeNode { Element = e, Depth = pair.Item2 }; nodes[n.Id] = n;
                var cm = ConnectorManagerOf(e);
                if (cm == null) { skipped.Add(new JObject { ["elementId"] = n.Id, ["reason"] = "No accessible connector manager." }); continue; }
                try
                {
                    foreach (Connector c in cm.Connectors)
                    {
                        if (!SizePhysical(c, domain)) continue;
                        try
                        {
                            var port = SizeReadPort(e, c); n.Ports.Add(port); ports[port.Key] = port;
                            if (port.Area <= 0) skipped.Add(new JObject { ["elementId"] = n.Id, ["connectorId"] = port.Id, ["reason"] = "Unsupported or missing section dimensions." });
                            if (stop && n.Id != id.Value && SizeBoundary(e)) { stopped.Add(n.Id); continue; }
                            foreach (var link in port.Links)
                                if (queued.Add(link.Owner)) { var next = doc.GetElement(MakeId(link.Owner)); if (next != null) queue.Enqueue(Tuple.Create(next, n.Depth + 1)); }
                        }
                        catch (Exception ex) { skipped.Add(new JObject { ["elementId"] = n.Id, ["reason"] = "Connector read failed: " + ex.Message }); }
                    }
                }
                catch (Exception ex) { skipped.Add(new JObject { ["elementId"] = n.Id, ["reason"] = "Connector enumeration failed: " + ex.Message }); }
            }
            var truncated = queue.Count > 0; var issues = new JArray(); var exceptions = new JArray(); var opens = new JArray();
            var pairSeen = new HashSet<string>(); var unknownDirections = 0; var ambiguousTees = 0;
            foreach (var n in nodes.Values.OrderBy(x => x.Id))
            {
                foreach (var p in n.Ports)
                {
                    if (p.Kind == ConnectorType.End && p.Connected == false && !SizeBoundary(n.Element))
                        opens.Add(new JObject { ["elementId"] = n.Id, ["connectorId"] = p.Id });
                    foreach (var l in p.Links)
                    {
                        var other = SizeOther(p, ports, l); if (other == null) continue;
                        var key = string.CompareOrdinal(p.Key, other.Key) < 0 ? p.Key + "-" + other.Key : other.Key + "-" + p.Key;
                        if (!pairSeen.Add(key)) continue;
                        // A tap's Curve connector belongs to the host centerline, not the branch face.
                        // Its profile and origin intentionally differ from the branch connector.
                        if (p.Kind == ConnectorType.Curve || other.Kind == ConnectorType.Curve) continue;
                        var gap = p.Origin.DistanceTo(other.Origin); var sizeMismatch = false;
                        if (p.Area > 0 && other.Area > 0)
                        {
                            if (p.Shape != other.Shape) sizeMismatch = true;
                            else if (p.Shape == "Round") sizeMismatch = Math.Abs(p.Width - other.Width) > 1;
                            else sizeMismatch = Math.Abs(Math.Max(p.Width, p.Height) - Math.Max(other.Width, other.Height)) > 1 ||
                                                Math.Abs(Math.Min(p.Width, p.Height) - Math.Min(other.Width, other.Height)) > 1;
                        }
                        if (sizeMismatch || ToMm(gap) > 1)
                            issues.Add(new JObject { ["kind"] = "connector_mismatch", ["first"] = p.Json(), ["second"] = other.Json(),
                                ["gapMm"] = Math.Round(ToMm(gap), 2), ["sectionMismatch"] = sizeMismatch });
                    }
                }
                var ends = n.Ports.Where(p => p.Kind == ConnectorType.End && p.Area > 0).ToList();
                if (SizeFitting(n.Element) && ends.Count == 3)
                {
                    if (ends.Any(p => p.Axis == null) || !MepNetworkSizeRules.TryTeeRun(ends.Select(p => new MepNetworkSizeRules.Direction3(p.Axis.X, p.Axis.Y, p.Axis.Z)).ToList(), out var a, out var b, out var branch))
                    { ambiguousTees++; continue; }
                    var run1 = ends[a]; var run2 = ends[b]; var br = ends[branch];
                    var adj1 = SizeAdjacentRun(run1, nodes, ports, true); var adj2 = SizeAdjacentRun(run2, nodes, ports, true); var adjBr = SizeAdjacentRun(br, nodes, ports, true);
                    var main1 = adj1?.Port ?? run1; var main2 = adj2?.Port ?? run2; var branchPort = adjBr?.Port ?? br;
                    if (MepNetworkSizeRules.BranchExceedsRun(branchPort.Area, main1.Area, main2.Area, tolerance))
                        issues.Add(new JObject { ["kind"] = "branch_larger_than_run", ["junctionId"] = n.Id, ["branch"] = branchPort.Json(),
                            ["run1"] = main1.Json(), ["run2"] = main2.Json(), ["junctionRun1"] = run1.Json(), ["junctionRun2"] = run2.Json(),
                            ["basis"] = "opposing connector axes and cross-sectional area" });
                    if (adj1 != null && adj2 != null && (adj1.TransitionId.HasValue || adj2.TransitionId.HasValue) &&
                        MepNetworkSizeRules.Larger(Math.Min(run1.Area, run2.Area), Math.Max(main1.Area, main2.Area), tolerance))
                        issues.Add(new JObject { ["kind"] = "oversized_tee_run", ["junctionId"] = n.Id, ["teeRun1"] = run1.Json(), ["teeRun2"] = run2.Json(),
                            ["adjacentRun1"] = main1.Json(), ["adjacentRun2"] = main2.Json(), ["transitionIds"] = new JArray(new[] { adj1.TransitionId, adj2.TransitionId }.Where(x => x.HasValue).Select(x => x.Value)) });
                }
                if (SizeFitting(n.Element) && ends.Count == 2)
                {
                    var curveSide = ends.FirstOrDefault(p => p.Links.Any(l => ports.TryGetValue(l.Owner + ":" + l.Port, out var o) && o.Kind == ConnectorType.Curve));
                    if (curveSide != null)
                    {
                        var host = curveSide.Links.Select(l => SizeOther(curveSide, ports, l)).FirstOrDefault(o => o != null && o.Kind == ConnectorType.Curve);
                        var branchSide = ends.First(p => p != curveSide); var branchRun = SizeAdjacentRun(branchSide, nodes, ports)?.Port ?? branchSide;
                        if (host != null && MepNetworkSizeRules.Larger(branchRun.Area, host.Area, tolerance))
                            issues.Add(new JObject { ["kind"] = "tap_branch_larger_than_run", ["junctionId"] = n.Id, ["branch"] = branchRun.Json(), ["run"] = host.Json() });
                    }
                    else if (MepNetworkSizeRules.Larger(ends[0].Area, ends[1].Area, tolerance) || MepNetworkSizeRules.Larger(ends[1].Area, ends[0].Area, tolerance))
                    {
                        var inlet = ends.FirstOrDefault(p => p.Direction == "In"); var outlet = ends.FirstOrDefault(p => p.Direction == "Out");
                        if (!expected.HasValue || inlet == null || outlet == null) { if (policy != "off") unknownDirections++; }
                        else if (MepNetworkSizeRules.WrongFlowChange(inlet.Area, outlet.Area, expected, tolerance))
                        {
                            var near = SizeNearEquipment(n, nodes, accessoryDistance);
                            var result = new JObject { ["elementId"] = n.Id, ["inlet"] = inlet.Json(), ["outlet"] = outlet.Json(),
                                ["expected"] = expected.Value ? "increaseAlongFlow" : "decreaseAlongFlow" };
                            if (near.Count > 0) { result["reason"] = "Near equipment or accessory; check design intent."; result["equipmentIds"] = new JArray(near); exceptions.Add(result); }
                            else { result["kind"] = "size_against_expected_flow"; issues.Add(result); }
                        }
                    }
                }
                if (n.Element is MEPCurve && ends.Count == 2 && !n.Ports.Any(p => p.Kind == ConnectorType.Curve && p.Links.Count > 0))
                {
                    var left = SizeAdjacentRun(ends[0], nodes, ports); var right = SizeAdjacentRun(ends[1], nodes, ports);
                    if (left != null && right != null && left.Port.Owner != right.Port.Owner)
                    {
                        var reversal = MepNetworkSizeRules.LocalReversal(left.Port.Area, ends[0].Area, right.Port.Area, tolerance);
                        if (reversal != null)
                            issues.Add(new JObject { ["kind"] = reversal, ["elementId"] = n.Id, ["previous"] = left.Port.Json(),
                                ["middle"] = ends[0].Json(), ["next"] = right.Port.Json() });
                    }
                }
            }
            return RevitReadResult.FromJson(new JObject { ["startElementId"] = id.Value, ["domain"] = domain.ToString(),
                ["systemName"] = systemName, ["systemClassification"] = classification, ["flowPolicy"] = policy,
                ["expectedAlongFlow"] = expected.HasValue ? (expected.Value ? "increase" : "decrease") : "unknown",
                ["elementCount"] = nodes.Count, ["issueCount"] = issues.Count, ["issues"] = new JArray(issues.Take(limit).Select(x => x.DeepClone())),
                ["exceptionCount"] = exceptions.Count, ["exceptions"] = new JArray(exceptions.Take(limit).Select(x => x.DeepClone())),
                ["openConnectorCount"] = opens.Count, ["openConnectors"] = new JArray(opens.Take(limit).Select(x => x.DeepClone())),
                ["unknownDirectionCount"] = unknownDirections, ["ambiguousTeeCount"] = ambiguousTees, ["stoppedAtEquipmentIds"] = new JArray(stopped.OrderBy(x => x).Take(limit)),
                ["skippedCount"] = skipped.Count, ["skipped"] = new JArray(skipped.Take(limit).Select(x => x.DeepClone())),
                ["networkTruncated"] = truncated, ["detailsTruncated"] = issues.Count > limit || exceptions.Count > limit || opens.Count > limit || skipped.Count > limit || stopped.Count > limit,
                ["limitations"] = "Review candidates only, not hydraulic/aerodynamic sizing. Areas ignore aspect-ratio/velocity constraints. Unknown direction, equipment boundaries, linked models, unsupported profiles, loops and unconnected components limit coverage. Changes near equipment are exceptions, not automatic approvals." });
        }
    }
}
