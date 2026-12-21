using System;
using System.Collections.Generic;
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
        private static Connector FittingConnector(Document doc, JObject specification)
        {
            var elementId = OptLong(specification, "elementId");
            var connectorId = OptInt(specification, "connectorId");
            if (!elementId.HasValue || !connectorId.HasValue) throw new ToolFailure("Each connector requires elementId and connectorId.");
            var element = doc.GetElement(MakeId(elementId.Value));
            if (element == null) throw new ToolFailure("Element not found: " + elementId.Value);
            var connector = FindConnector(element, connectorId.Value);
            if (connector == null) throw new ToolFailure("Connector " + connectorId.Value + " not found on element " + elementId.Value + ".");
            if (connector.ConnectorType != ConnectorType.End) throw new ToolFailure("Only physical end connectors are supported.");
            if (connector.IsConnected) throw new ToolFailure("Connector " + connectorId.Value + " on element " + elementId.Value + " is already connected.");
            if (connector.Domain != Domain.DomainHvac && connector.Domain != Domain.DomainPiping)
                throw new ToolFailure("Fittings support HVAC and piping connectors only.");
            return connector;
        }

        private RevitWritePlan PrepareCreateMepFittings(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "fittings").ToList();
            if (items.Count == 0 || items.Count > 100) throw new ToolFailure("Specify between 1 and 100 fittings.");
            var used = new HashSet<string>();
            var payload = new JArray();
            var lines = new List<string>();
            foreach (var item in items)
            {
                var kind = RequiredStr(item, "kind").ToLowerInvariant();
                if (!new[] { "elbow", "transition", "union", "tee", "takeoff" }.Contains(kind)) throw new ToolFailure("Unknown fitting kind: " + kind);
                var specs = Objects(item, "connectors").ToList();
                var required = kind == "tee" ? 3 : kind == "takeoff" ? 1 : 2;
                if (specs.Count != required) throw new ToolFailure(kind + " requires " + required + " connectors.");
                var connectors = new List<Connector>();
                foreach (var spec in specs)
                {
                    var key = OptLong(spec, "elementId") + ":" + OptInt(spec, "connectorId");
                    if (!used.Add(key)) throw new ToolFailure("A connector cannot be used more than once in a plan: " + key);
                    connectors.Add(FittingConnector(doc, spec));
                }
                if (connectors.Select(c => IdValue(c.Owner.Id)).Distinct().Count() != connectors.Count)
                    throw new ToolFailure("Each connector in a fitting must belong to a different element.");
                if (connectors.Any(c => c.Domain != connectors[0].Domain)) throw new ToolFailure("Connectors have different domains.");
                var entry = new JObject { ["kind"] = kind, ["connectors"] = new JArray(specs.Select(x => x.DeepClone())) };
                var mainLabel = "";
                if (kind == "takeoff")
                {
                    var mainId = OptLong(item, "mainElementId");
                    var main = mainId.HasValue ? doc.GetElement(MakeId(mainId.Value)) as MEPCurve : null;
                    if (!(main is Autodesk.Revit.DB.Mechanical.Duct) && !(main is Autodesk.Revit.DB.Plumbing.Pipe))
                        throw new ToolFailure("A takeoff requires mainElementId of a duct or pipe.");
                    if (main.Id == connectors[0].Owner.Id) throw new ToolFailure("Branch and main must be different elements.");
                    if (!main.ConnectorManager.Connectors.Cast<Connector>().Any(c => c.Domain == connectors[0].Domain))
                        throw new ToolFailure("Main and branch have different domains.");
                    entry["mainElementId"] = IdValue(main.Id);
                    mainLabel = " → main " + IdValue(main.Id);
                }
                payload.Add(entry);
                lines.Add(kind + ": " + string.Join(" → ", connectors.Select(c => IdValue(c.Owner.Id) + "/" + c.Id)) + mainLabel + " (" + connectors[0].Domain + ")");
            }
            return Plan("Create MEP fittings: " + payload.Count, lines.Take(20), new JObject { ["fittings"] = payload });
        }

        private JObject ApplyCreateMepFittings(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var created = new JArray();
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: MEP fittings", () =>
            {
                var index = 0;
                foreach (JObject item in (JArray)payload["fittings"])
                {
                    using (var sub = new SubTransaction(doc))
                    {
                        sub.Start();
                        try
                        {
                            var c = Objects(item, "connectors").Select(x => FittingConnector(doc, x)).ToList();
                            var kind = (string)item["kind"];
                            FamilyInstance fitting;
                            if (kind == "elbow") fitting = doc.Create.NewElbowFitting(c[0], c[1]);
                            else if (kind == "transition") fitting = doc.Create.NewTransitionFitting(c[0], c[1]);
                            else if (kind == "union") fitting = doc.Create.NewUnionFitting(c[0], c[1]);
                            else if (kind == "tee") fitting = doc.Create.NewTeeFitting(c[0], c[1], c[2]);
                            else if (kind == "takeoff")
                            {
                                var mainId = OptLong(item, "mainElementId");
                                var main = mainId.HasValue ? doc.GetElement(MakeId(mainId.Value)) as MEPCurve : null;
                                if (main == null || main.Id == c[0].Owner.Id ||
                                    (!(main is Autodesk.Revit.DB.Mechanical.Duct) && !(main is Autodesk.Revit.DB.Plumbing.Pipe)) ||
                                    !main.ConnectorManager.Connectors.Cast<Connector>().Any(x => x.Domain == c[0].Domain))
                                    throw new ToolFailure("Takeoff main is missing, invalid or incompatible with the branch.");
                                fitting = doc.Create.NewTakeoffFitting(c[0], main);
                            }
                            else throw new ToolFailure("Unknown fitting kind: " + kind);
                            if (fitting == null) throw new ToolFailure("Revit did not create the fitting.");
                            doc.Regenerate();
                            if (!c.All(x => x.IsConnected)) throw new ToolFailure("Revit did not connect every selected connector.");
                            var id = IdValue(fitting.Id);
                            if (sub.Commit() != TransactionStatus.Committed) throw new ToolFailure("Revit rolled back this fitting.");
                            created.Add(new JObject { ["index"] = index, ["kind"] = kind, ["id"] = id });
                        }
                        catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                        {
                            if (sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                            problems.Add(new JObject { ["index"] = index, ["kind"] = item["kind"].DeepClone(), ["reason"] = ex.Message });
                        }
                    }
                    index++;
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created, ["problems"] = problems };
            AddWarnings(result, warnings);
            return result;
        }
    }
}
