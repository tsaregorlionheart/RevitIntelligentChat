using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using static RevitIntelligentChat.Plugin.Revit.RevitHelpers;

namespace RevitIntelligentChat.Plugin.Revit
{
    internal sealed partial class RevitGateway
    {
        private RevitWritePlan PrepareSpacesFromLinkedRooms(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var linkId = OptLong(args, "linkInstanceId");
            var phaseId = OptLong(args, "phaseId");
            var link = linkId.HasValue ? doc.GetElement(MakeId(linkId.Value)) as RevitLinkInstance : null;
            var linkedDoc = link?.GetLinkDocument();
            if (linkedDoc == null) throw new ToolFailure("A loaded Revit link instance is required.");
            var bounding = doc.GetElement(link.GetTypeId())?.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            if (bounding == null || bounding.AsInteger() != 1) throw new ToolFailure("The link must be room bounding in the host model.");
            var phase = phaseId.HasValue ? doc.GetElement(MakeId(phaseId.Value)) as Phase : null;
            if (phase == null) throw new ToolFailure("Specify an existing host phaseId.");
            var level = ResolveLevel(doc, RequiredStr(args, "level"));
            var ids = (args["roomIds"] as JArray)?.Values<long>().ToList() ?? new List<long>();
            if (ids.Count < 1 || ids.Count > 100 || ids.Distinct().Count() != ids.Count)
                throw new ToolFailure("Provide 1–100 distinct linked room ids.");
            var tr = link.GetTotalTransform();
            if (!tr.BasisZ.IsAlmostEqualTo(XYZ.BasisZ)) throw new ToolFailure("Tilted or mirrored vertical link transforms are not supported.");
            var worksetName = Str(args, "worksetName");
            Workset workset = null;
            if (!string.IsNullOrWhiteSpace(worksetName))
            {
                if (!doc.IsWorkshared) throw new ToolFailure("The host model is not workshared.");
                workset = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset).FirstOrDefault(w => w.Name == worksetName);
                if (workset == null) throw new ToolFailure("Host workset not found: " + worksetName);
            }
            var existing = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPSpaces)
                .WhereElementIsNotElementType().OfType<Space>().Where(s => s.LevelId == level.Id).ToList();
            var items = new JArray();
            var selected = new List<Room>();
            foreach (var id in ids)
            {
                var room = linkedDoc.GetElement(MakeId(id)) as Room;
                var loc = room?.Location as LocationPoint;
                if (room == null || loc == null || room.Area <= 0 || room.Level == null)
                    throw new ToolFailure("Linked room is unplaced or has no area: " + id);
                if (Math.Abs(tr.OfPoint(new XYZ(0, 0, room.Level.Elevation)).Z - level.Elevation) > FromMm(3))
                    throw new ToolFailure("Linked room and host level elevations differ: " + id);
                var point = tr.OfPoint(loc.Point);
                var testPoint = new XYZ(point.X, point.Y, level.Elevation + FromMm(100));
                if (!room.IsPointInRoom(tr.Inverse.OfPoint(testPoint))) throw new ToolFailure("Room location is not inside the room: " + id);
                foreach (var prior in selected)
                {
                    var priorPoint = ((LocationPoint)prior.Location).Point;
                    var priorTest = new XYZ(priorPoint.X, priorPoint.Y, prior.Level.Elevation + FromMm(100));
                    if (prior.IsPointInRoom(tr.Inverse.OfPoint(testPoint)) || room.IsPointInRoom(priorTest))
                        throw new ToolFailure("Selected linked rooms overlap: " + IdValue(prior.Id) + " and " + id);
                }
                foreach (var space in existing)
                {
                    var sloc = space.Location as LocationPoint;
                    var inside = space.IsPointInSpace(testPoint);
                    if (sloc != null)
                    {
                        var sp = new XYZ(sloc.Point.X, sloc.Point.Y, level.Elevation + FromMm(100));
                        inside = inside || room.IsPointInRoom(tr.Inverse.OfPoint(sp)) ||
                            (Math.Abs(sp.X - point.X) < FromMm(1) && Math.Abs(sp.Y - point.Y) < FromMm(1));
                    }
                    if (inside) throw new ToolFailure("A host space already overlaps linked room " + id + ": " + IdValue(space.Id));
                }
                items.Add(new JObject { ["id"] = id, ["uniqueId"] = room.UniqueId, ["x"] = point.X, ["y"] = point.Y,
                    ["area"] = room.Area, ["name"] = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "" });
                selected.Add(room);
            }
            var arguments = (JObject)args.DeepClone();
            arguments.Remove("dryRun");
            var snapshot = new JObject { ["linkUniqueId"] = link.UniqueId, ["levelId"] = IdValue(level.Id),
                ["phaseId"] = IdValue(phase.Id), ["workset"] = workset?.Name, ["rooms"] = items };
            return Plan("Create spaces from linked rooms: " + items.Count,
                items.Cast<JObject>().Take(20).Select(i => "Room " + i["id"] + ": " + i["name"]),
                new JObject { ["arguments"] = arguments, ["snapshot"] = snapshot });
        }

        private JObject ApplySpacesFromLinkedRooms(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var fresh = PrepareSpacesFromLinkedRooms(app, (JObject)payload["arguments"]);
            if (!JToken.DeepEquals(fresh.Payload["snapshot"], payload["snapshot"]))
                throw new ToolFailure("Linked rooms, link transform or host state changed after preview; prepare again.");
            var snap = (JObject)payload["snapshot"];
            var level = doc.GetElement(MakeId((long)snap["levelId"])) as Level;
            var phase = doc.GetElement(MakeId((long)snap["phaseId"])) as Phase;
            var items = (JArray)snap["rooms"];
            var made = new List<Space>();
            var created = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: spaces from linked rooms", () =>
            {
                foreach (JObject item in items)
                {
                    var space = doc.Create.NewSpace(level, phase, new UV((double)item["x"], (double)item["y"]));
                    if (space == null) throw new ToolFailure("Could not create space for room " + item["id"]);
                    var name = (string)item["name"];
                    if (!string.IsNullOrEmpty(name)) space.Name = name;
                    var worksetName = (string)snap["workset"];
                    if (!string.IsNullOrEmpty(worksetName))
                    {
                        var p = space.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
                        var currentWorkset = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset)
                            .FirstOrDefault(w => w.Name == worksetName);
                        // ELEM_PARTITION_PARAM is an integer workset parameter, not a 64-bit ElementId.
                        if (currentWorkset == null || p == null || p.IsReadOnly || !p.Set(currentWorkset.Id.IntegerValue))
                            throw new ToolFailure("Could not assign the requested workset.");
                    }
                    made.Add(space);
                }
                doc.Regenerate();
                for (var i = 0; i < items.Count; i++)
                {
                    var room = (JObject)items[i]; var space = made[i]; var area = (double)room["area"];
                    if (space.Area <= 0 || Math.Abs(space.Area - area) / area > 0.1)
                        throw new ToolFailure("Host space area differs by more than 10% for linked room " + room["id"] + "; transaction rolled back.");
                    created.Add(new JObject { ["linkedRoomId"] = room["id"].DeepClone(), ["spaceId"] = IdValue(space.Id),
                        ["name"] = space.Name, ["number"] = space.Number, ["areaM2"] = space.Area * 0.09290304 });
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["created"] = created };
            AddWarnings(result, warnings);
            return result;
        }
    }
}
