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
        private RevitReadResult ListPaintableFaces(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var id = OptLong(args, "elementId");
            if (!id.HasValue) throw new ToolFailure("Specify elementId.");
            var element = doc.GetElement(MakeId(id.Value));
            if (element == null) throw new ToolFailure("Element not found: " + id.Value);
            var faces = new JArray();
            var skipped = 0;
            var truncated = false;
            var geometry = element.get_Geometry(new Options { ComputeReferences = true });
            if (geometry != null)
            {
                foreach (GeometryObject obj in geometry)
                {
                    var solid = obj as Solid;
                    if (solid == null) { if (obj is GeometryInstance) skipped++; continue; }
                    foreach (Face face in solid.Faces)
                    {
                        if (faces.Count >= 200) { truncated = true; continue; }
                        try
                        {
                            if (face.Reference == null) { skipped++; continue; }
                            var reference = face.Reference.ConvertToStableRepresentation(doc);
                            var painted = doc.IsPainted(element.Id, face);
                            var material = painted ? doc.GetElement(doc.GetPaintedMaterial(element.Id, face)) as Material : null;
                            var entry = new JObject
                            {
                                ["reference"] = reference,
                                ["area_m2"] = Math.Round(face.Area * 0.09290304, 4),
                                ["painted"] = painted,
                                ["paintedMaterialId"] = material == null ? (JToken)JValue.CreateNull() : new JValue(IdValue(material.Id)),
                                ["paintedMaterialName"] = material?.Name,
                            };
                            var plane = face as PlanarFace;
                            if (plane != null)
                                entry["normal"] = new JArray(plane.FaceNormal.X, plane.FaceNormal.Y, plane.FaceNormal.Z);
                            faces.Add(entry);
                        }
                        catch (Exception) { skipped++; }
                    }
                }
            }
            return RevitReadResult.FromJson(new JObject
            {
                ["elementId"] = id.Value, ["faces"] = faces, ["skippedCount"] = skipped, ["truncated"] = truncated,
                ["note"] = "Only direct solid faces are listed; geometry instances are skipped. References may change when geometry changes."
            });
        }

        private static Face ResolvePaintFace(Document doc, Element element, string stable)
        {
            var reference = Reference.ParseFromStableRepresentation(doc, stable);
            if (reference == null || reference.ElementId != element.Id)
                throw new ToolFailure("Face reference does not belong to element " + IdValue(element.Id) + ".");
            var face = element.GetGeometryObjectFromReference(reference) as Face;
            if (face == null) throw new ToolFailure("Face reference is no longer valid: " + stable);
            return face;
        }

        private RevitWritePlan PreparePaintFaces(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var id = OptLong(args, "elementId");
            if (!id.HasValue) throw new ToolFailure("Specify elementId.");
            var element = doc.GetElement(MakeId(id.Value));
            if (element == null) throw new ToolFailure("Element not found: " + id.Value);
            var action = RequiredStr(args, "action").ToLowerInvariant();
            if (action != "paint" && action != "remove") throw new ToolFailure("action must be paint or remove.");
            var references = (args["faceReferences"] as JArray)?.Values<string>().Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (references == null || references.Count == 0 || references.Count > 100)
                throw new ToolFailure("Specify between 1 and 100 distinct faceReferences.");
            foreach (var reference in references) ResolvePaintFace(doc, element, reference);
            var material = action == "paint" ? ResolveMaterial(doc, args) : null;
            var lines = new List<string> { "Element: " + DescribeElement(doc, element), "Faces: " + references.Count,
                action == "paint" ? "Material: " + material.Name + " (id " + IdValue(material.Id) + ")" : "Remove paint from selected faces" };
            return Plan("Face paint: " + action, lines, new JObject
            {
                ["elementId"] = id.Value, ["faceReferences"] = new JArray(references), ["action"] = action,
                ["materialId"] = material == null ? (JToken)JValue.CreateNull() : new JValue(IdValue(material.Id))
            });
        }

        private JObject ApplyPaintFaces(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var element = doc.GetElement(MakeId((long)payload["elementId"]));
            if (element == null) throw new ToolFailure("The element no longer exists.");
            var action = (string)payload["action"];
            var materialId = action == "paint" ? MakeId((long)payload["materialId"]) : ElementId.InvalidElementId;
            if (action == "paint" && !(doc.GetElement(materialId) is Material)) throw new ToolFailure("The material no longer exists.");
            var references = ((JArray)payload["faceReferences"]).Values<string>().ToList();
            var changed = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: paint faces", () =>
            {
                foreach (var stable in references)
                {
                    var face = ResolvePaintFace(doc, element, stable);
                    if (action == "paint") doc.Paint(element.Id, face, materialId);
                    else if (doc.IsPainted(element.Id, face)) doc.RemovePaint(element.Id, face);
                    changed.Add(stable);
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["action"] = action, ["elementId"] = IdValue(element.Id), ["facesProcessed"] = changed.Count, ["faceReferences"] = changed };
            AddWarnings(result, warnings);
            return result;
        }
    }
}
