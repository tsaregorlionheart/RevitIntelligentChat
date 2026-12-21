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
        private static ViewFamilyType FindViewFamilyType(Document doc, ViewFamily family)
        {
            return new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(v => v.ViewFamily == family);
        }

        private static View ResolveTemplate(Document doc, JObject args, string idField, string nameField)
        {
            var id = OptLong(args, idField);
            if (id.HasValue)
            {
                var byId = doc.GetElement(MakeId(id.Value)) as View;
                if (byId == null || !byId.IsTemplate)
                    throw new ToolFailure("View template with id " + id.Value + " not found.");
                return byId;
            }
            var name = Str(args, nameField);
            if (string.IsNullOrWhiteSpace(name))
                return null;
            var templates = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate).ToList();
            var exact = templates.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;
            var partial = templates.Where(v => (v.Name ?? "").IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1)
                return partial[0];
            throw new ToolFailure("View template «" + name + "» " + (partial.Count == 0 ? "not found." : "is ambiguous: " + string.Join(", ", partial.Take(8).Select(v => v.Name))));
        }

        private static ViewDetailLevel ParseDetailLevel(string text)
        {
            switch ((text ?? "").Trim().ToLowerInvariant())
            {
                case "fine": return ViewDetailLevel.Fine;
                case "medium": return ViewDetailLevel.Medium;
                default: return ViewDetailLevel.Coarse;
            }
        }

        private static ViewDiscipline ParseDiscipline(string text)
        {
            ViewDiscipline value;
            if (!Enum.TryParse(text, true, out value))
                throw new ToolFailure("discipline must be Architectural, Structural, Mechanical, Electrical, Plumbing, or Coordination.");
            return value;
        }

        private static XYZ ParseRawVector(JToken token, string what)
        {
            if (token == null || token.Type == JTokenType.Null) throw new ToolFailure(what + " is missing.");
            try
            {
                if (token is JArray arr && arr.Count >= 3)
                    return new XYZ(arr[0].Value<double>(), arr[1].Value<double>(), arr[2].Value<double>());
                if (token is JObject o && o["x"] != null && o["y"] != null && o["z"] != null)
                    return new XYZ(o["x"].Value<double>(), o["y"].Value<double>(), o["z"].Value<double>());
            }
            catch (Exception) { }
            throw new ToolFailure(what + " must be a 3D vector {x,y,z} or [x,y,z].");
        }

        private static string SafeName(Element e)
        {
            try { return e != null ? (e.Name ?? "") : ""; } catch (Exception) { return ""; }
        }

        private static Transform OrthonormalTransform(XYZ origin, XYZ bx, XYZ by, XYZ bz, string what)
        {
            if (bx.GetLength() < 1e-9 || by.GetLength() < 1e-9 || bz.GetLength() < 1e-9)
                throw new ToolFailure(what + " basis vectors must be non-zero.");
            var x = bx.Normalize();
            var yRaw = by - x * by.DotProduct(x);
            if (yRaw.GetLength() < 1e-9) throw new ToolFailure(what + " basis vectors must not be parallel.");
            var y = yRaw.Normalize();
            var z = x.CrossProduct(y);
            if (z.DotProduct(bz) < 0) z = -z;
            if (Math.Abs(z.DotProduct(bz.Normalize())) < 1e-6)
                throw new ToolFailure(what + " basis vectors must describe a 3D frame.");
            var tr = Transform.Identity;
            tr.Origin = origin;
            tr.BasisX = x;
            tr.BasisY = y;
            tr.BasisZ = z;
            return tr;
        }

        private static void OrthonormalOrientation(XYZ eye, XYZ forward, XYZ up, out XYZ upOut, out XYZ forwardOut)
        {
            if (forward.GetLength() < 1e-9 || up.GetLength() < 1e-9)
                throw new ToolFailure("orientation vectors must be non-zero.");
            forwardOut = forward.Normalize();
            var u = up - forwardOut * up.DotProduct(forwardOut);
            if (u.GetLength() < 1e-9) throw new ToolFailure("orientation forward and up must not be parallel.");
            upOut = u.Normalize();
        }

        // ---- create_view ----

        private RevitWritePlan PrepareCreateView(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var items = Objects(args, "views").ToList();
            if (items.Count == 0) throw new ToolFailure("No views (views) specified.");
            var payloadItems = new JArray();
            var lines = new List<string>();
            foreach (var item in items)
            {
                var kind = RequiredStr(item, "kind");
                var kindLower = kind.Trim().ToLowerInvariant();
                var name = Str(item, "name");
                var entry = new JObject { ["kind"] = kind, ["name"] = name ?? "" };
                if (kindLower == "rendering")
                {
                    var imagePath = Str(item, "imagePath");
                    if (string.IsNullOrWhiteSpace(imagePath))
                        throw new ToolFailure("kind=Rendering requires imagePath (the image file to show in the rendering/ImageView).");
                    entry["imagePath"] = imagePath;
                    lines.Add("Rendering view (ImageView) from image " + imagePath + (string.IsNullOrEmpty(name) ? "" : " named «" + name + "»"));
                    payloadItems.Add(entry);
                    continue;
                }
                var vftIdArg = OptLong(item, "viewFamilyTypeId");
                var vftName = Str(item, "viewFamilyTypeName");
                if (string.Equals(kind, "AreaPlan", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(vftName)) entry["viewFamilyTypeName"] = vftName;
                }
                else if (vftIdArg.HasValue || !string.IsNullOrWhiteSpace(vftName))
                {
                    ViewFamily requiredFamily;
                    if (string.Equals(kind, "FloorPlan", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.FloorPlan;
                    else if (string.Equals(kind, "CeilingPlan", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.CeilingPlan;
                    else if (string.Equals(kind, "ThreeD", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.ThreeDimensional;
                    else if (string.Equals(kind, "DraftingView", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.Drafting;
                    else if (string.Equals(kind, "Section", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.Section;
                    else if (string.Equals(kind, "Detail", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.Detail;
                    else if (string.Equals(kind, "Elevation", StringComparison.OrdinalIgnoreCase)) requiredFamily = ViewFamily.Elevation;
                    else throw new ToolFailure("viewFamilyTypeName/viewFamilyTypeId is not supported for kind " + kind + ".");
                    var allVft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().Where(v => v.ViewFamily == requiredFamily).ToList();
                    ViewFamilyType chosen = null;
                    if (vftIdArg.HasValue)
                    {
                        chosen = allVft.FirstOrDefault(v => IdValue(v.Id) == vftIdArg.Value);
                        if (chosen == null) throw new ToolFailure("ViewFamilyType with id " + vftIdArg.Value + " not found or its family does not match kind " + kind + ".");
                    }
                    else
                    {
                        chosen = allVft.FirstOrDefault(v => string.Equals(v.Name, vftName, StringComparison.OrdinalIgnoreCase));
                        if (chosen == null) throw new ToolFailure("ViewFamilyType \"" + vftName + "\" not found for family " + requiredFamily + ". Available: " + string.Join(", ", allVft.Select(v => v.Name)));
                    }
                    entry["viewFamilyTypeId"] = IdValue(chosen.Id);
                }
                var scale = OptInt(item, "scale");
                if (scale.HasValue)
                {
                    if (scale.Value < 1) throw new ToolFailure("scale must be a positive number (1:N).");
                    entry["scale"] = scale.Value;
                }
                var detail = Str(item, "detailLevel");
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    ParseDetailLevel(detail);
                    entry["detailLevel"] = detail;
                }
                var discipline = Str(item, "discipline");
                if (!string.IsNullOrWhiteSpace(discipline))
                {
                    ParseDiscipline(discipline);
                    entry["discipline"] = discipline;
                }
                var template = ResolveTemplate(doc, item, "templateId", "templateName");
                if (template != null)
                    entry["templateId"] = IdValue(template.Id);
                var phaseText = Str(item, "phase");
                if (!string.IsNullOrWhiteSpace(phaseText))
                {
                    var phase = ResolvePhase(doc, phaseText);
                    entry["phaseId"] = IdValue(phase.Id);
                }
                var phaseFilterText = Str(item, "phaseFilter");
                if (!string.IsNullOrWhiteSpace(phaseFilterText))
                {
                    var phaseFilter = ResolvePhaseFilterText(doc, phaseFilterText);
                    entry["phaseFilterId"] = IdValue(phaseFilter.Id);
                }
                string line;
                if (string.Equals(kind, "AreaPlan", StringComparison.OrdinalIgnoreCase))
                {
                    var level = string.IsNullOrWhiteSpace(Str(item, "level")) ? DefaultLevel(doc) : ResolveLevel(doc, Str(item, "level"));
                    AreaScheme scheme = null;
                    var schemeIdArg = OptLong(item, "areaSchemeId");
                    var schemeNameArg = Str(item, "areaSchemeName");
                    if (schemeIdArg.HasValue) scheme = doc.GetElement(MakeId(schemeIdArg.Value)) as AreaScheme;
                    else if (!string.IsNullOrWhiteSpace(schemeNameArg))
                        scheme = new FilteredElementCollector(doc).WhereElementIsNotElementType().OfType<AreaScheme>().FirstOrDefault(a => string.Equals(a.Name, schemeNameArg, StringComparison.OrdinalIgnoreCase));
                    else scheme = new FilteredElementCollector(doc).WhereElementIsNotElementType().OfType<AreaScheme>().FirstOrDefault();
                    if (scheme == null) throw new ToolFailure("AreaPlan requires an existing area scheme (areaSchemeName or areaSchemeId).");
                    entry["levelId"] = IdValue(level.Id);
                    entry["areaSchemeId"] = IdValue(scheme.Id);
                    line = "AreaPlan on level '" + level.Name + "' (scheme '" + SafeName(scheme) + "')";
                }
                else if (string.Equals(kind, "FloorPlan", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "CeilingPlan", StringComparison.OrdinalIgnoreCase))
                {
                    var level = string.IsNullOrWhiteSpace(Str(item, "level")) ? DefaultLevel(doc) : ResolveLevel(doc, Str(item, "level"));
                    entry["levelId"] = IdValue(level.Id);
                    line = kind + " on level '" + level.Name + "'" + (string.IsNullOrEmpty(name) ? "" : " named '" + name + "'");
                }
                else if (string.Equals(kind, "ThreeD", StringComparison.OrdinalIgnoreCase))
                {
                    if (item["orientation"] != null)
                    {
                        var orient = item["orientation"] as JObject;
                        if (orient == null || orient["eye"] == null) throw new ToolFailure("orientation requires eye, forward and up.");
                        ToXyz(orient["eye"]);
                        var of = ParseRawVector(orient["forward"], "orientation.forward");
                        var ou = ParseRawVector(orient["up"], "orientation.up");
                        if (of.GetLength() < 1e-9 || ou.GetLength() < 1e-9 || of.CrossProduct(ou).GetLength() < 1e-6) throw new ToolFailure("orientation.forward and orientation.up must be non-zero and non-parallel.");
                        entry["orientation"] = orient.DeepClone();
                    }
                    if (item["sectionBox"] != null)
                    {
                        var sbox = item["sectionBox"] as JObject;
                        if (sbox == null) throw new ToolFailure("sectionBox must be an object.");
                        foreach (var f in new[] { "min", "max", "origin" }) { if (sbox[f] == null) throw new ToolFailure("sectionBox requires " + f + "."); ToXyz(sbox[f]); }
                        foreach (var f in new[] { "basisX", "basisY", "basisZ" }) { var v = ParseRawVector(sbox[f], "sectionBox." + f); if (v.GetLength() < 1e-9) throw new ToolFailure("sectionBox." + f + " must be non-zero."); }
                        { var bxv = ParseRawVector(sbox["basisX"], "sectionBox.basisX").Normalize(); var byv = ParseRawVector(sbox["basisY"], "sectionBox.basisY").Normalize(); var bzv = ParseRawVector(sbox["basisZ"], "sectionBox.basisZ").Normalize(); if (bxv.CrossProduct(byv).GetLength() < 1e-6 || Math.Abs(bxv.CrossProduct(byv).Normalize().DotProduct(bzv)) < 1e-6) throw new ToolFailure("sectionBox basisX, basisY and basisZ must form an orthonormal 3D frame."); }
                        entry["sectionBox"] = sbox.DeepClone();
                    }
                    line = "3D view (isometric)" + (item["orientation"] != null ? " with custom orientation" : "") + (string.IsNullOrEmpty(name) ? "" : " " + name);
                }
                else if (string.Equals(kind, "DraftingView", StringComparison.OrdinalIgnoreCase))
                    line = "Drafting view" + (string.IsNullOrEmpty(name) ? "" : " " + name);
                else if (string.Equals(kind, "Section", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "Detail", StringComparison.OrdinalIgnoreCase))
                {
                    var sectionBox = item["sectionBox"] as JObject;
                    if (sectionBox != null)
                    {
                        foreach (var f in new[] { "min", "max", "origin" }) { if (sectionBox[f] == null) throw new ToolFailure("sectionBox requires " + f + "."); ToXyz(sectionBox[f]); }
                        foreach (var f in new[] { "basisX", "basisY", "basisZ" }) { var v = ParseRawVector(sectionBox[f], "sectionBox." + f); if (v.GetLength() < 1e-9) throw new ToolFailure("sectionBox." + f + " must be non-zero."); }
                        { var bxv = ParseRawVector(sectionBox["basisX"], "sectionBox.basisX").Normalize(); var byv = ParseRawVector(sectionBox["basisY"], "sectionBox.basisY").Normalize(); var bzv = ParseRawVector(sectionBox["basisZ"], "sectionBox.basisZ").Normalize(); if (bxv.CrossProduct(byv).GetLength() < 1e-6 || Math.Abs(bxv.CrossProduct(byv).Normalize().DotProduct(bzv)) < 1e-6) throw new ToolFailure("sectionBox basisX, basisY and basisZ must form an orthonormal 3D frame."); }
                        entry["sectionBox"] = sectionBox.DeepClone();
                        line = kind + " (sectionBox)";
                    }
                    else
                    {
                        if (item["bboxMin"] == null || item["bboxMax"] == null)
                            throw new ToolFailure(kind + " requires bboxMin and bboxMax (mm) or sectionBox.");
                        var min = ToXyz(item["bboxMin"]);
                        var max = ToXyz(item["bboxMax"]);
                        var direction = (Str(item, "direction", "south") ?? "south").ToLowerInvariant();
                        if (direction != "north" && direction != "south" && direction != "east" && direction != "west")
                            throw new ToolFailure("direction must be north, south, east, or west.");
                        entry["bboxMin"] = item["bboxMin"].DeepClone();
                        entry["bboxMax"] = item["bboxMax"].DeepClone();
                        entry["direction"] = direction;
                        line = kind + " " + direction + " " + PointJson(min).ToString(Newtonsoft.Json.Formatting.None) + " - " + PointJson(max).ToString(Newtonsoft.Json.Formatting.None) + " mm";
                    }
                }
                else if (string.Equals(kind, "Elevation", StringComparison.OrdinalIgnoreCase))
                {
                    if (item["point"] == null) throw new ToolFailure("Elevation requires a point (mm) on the plan.");
                    ToXyz(item["point"]);
                    var direction = (Str(item, "direction", "north") ?? "north").ToLowerInvariant();
                    if (direction != "north" && direction != "south" && direction != "east" && direction != "west")
                        throw new ToolFailure("direction must be north, south, east, or west.");
                    entry["point"] = item["point"].DeepClone();
                    entry["direction"] = direction;
                    line = "Elevation " + direction + " at point " + item["point"].ToString(Newtonsoft.Json.Formatting.None);
                }
                else
                    throw new ToolFailure("kind must be FloorPlan, CeilingPlan, AreaPlan, Section, Detail, Elevation, ThreeD, DraftingView, or Rendering.");
                lines.Add(line);
                payloadItems.Add(entry);
            }
            return Plan("Create views: " + payloadItems.Count, lines.Take(20), new JObject { ["views"] = payloadItems });
        }

        private static void SetViewPhaseParameters(Document doc, View view, JObject item)
        {
            if (item["phaseId"] != null)
            {
                var p = view.get_Parameter(BuiltInParameter.VIEW_PHASE);
                if (p != null && !p.IsReadOnly)
                {
                    try { p.Set(MakeId((long)item["phaseId"])); } catch (Exception) { }
                }
            }
            if (item["phaseFilterId"] != null)
            {
                var p = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER);
                if (p != null && !p.IsReadOnly)
                {
                    try { p.Set(MakeId((long)item["phaseFilterId"])); } catch (Exception) { }
                }
            }
        }

        private static View CreateViewFromPayload(Document doc, JObject item)
        {
            var kind = ((string)item["kind"] ?? "").ToLowerInvariant();
            View view = null;
            Func<ViewFamily, ViewFamilyType> pickVft = fam => item["viewFamilyTypeId"] != null
                ? doc.GetElement(MakeId((long)item["viewFamilyTypeId"])) as ViewFamilyType
                : FindViewFamilyType(doc, fam);
            if (kind == "rendering")
            {
                var imagePath = (string)item["imagePath"] ?? "";
                if (string.IsNullOrWhiteSpace(imagePath)) throw new ToolFailure("kind=Rendering requires imagePath.");
#if REVIT2021_OR_LATER
                var options = new ImageTypeOptions(imagePath, false, ImageTypeSource.Import);
                view = ImageView.Create(doc, options);
#else
                view = ImageView.Create(doc, imagePath);
#endif
                if (view == null) throw new ToolFailure("Revit did not create the rendering view from " + imagePath + ".");
            }
            else if (kind == "areaplan")
            {
                var level = doc.GetElement(MakeId((long)item["levelId"])) as Level;
                var scheme = doc.GetElement(MakeId((long)item["areaSchemeId"])) as AreaScheme;
                if (level == null || scheme == null) throw new ToolFailure("No level or area scheme found.");
                var vp = ViewPlan.CreateAreaPlan(doc, scheme.Id, level.Id);
                if (vp != null && !string.IsNullOrWhiteSpace((string)item["viewFamilyTypeName"]))
                {
                    var vft = doc.GetElement(vp.GetTypeId()) as ViewFamilyType;
                    if (vft != null)
                    {
                        try { vft.Name = (string)item["viewFamilyTypeName"]; } catch (Exception) { }
                    }
                }
                view = vp;
            }
            else if (kind == "floorplan")
            {
                var vft = pickVft(ViewFamily.FloorPlan);
                var level = doc.GetElement(MakeId((long)item["levelId"])) as Level;
                if (vft == null || level == null) throw new ToolFailure("No floor plan view type or level found.");
                view = ViewPlan.Create(doc, vft.Id, level.Id);
            }
            else if (kind == "ceilingplan")
            {
                var vft = pickVft(ViewFamily.CeilingPlan);
                var level = doc.GetElement(MakeId((long)item["levelId"])) as Level;
                if (vft == null || level == null) throw new ToolFailure("No ceiling plan view type or level found.");
                view = ViewPlan.Create(doc, vft.Id, level.Id);
            }
            else if (kind == "threed")
            {
                var vft = pickVft(ViewFamily.ThreeDimensional);
                if (vft == null) throw new ToolFailure("No 3D view type in the project.");
                var v3 = View3D.CreateIsometric(doc, vft.Id);
                if (item["orientation"] is JObject orient)
                {
                    var eye = ToXyz(orient["eye"]);
                    var fwdRaw = ParseRawVector(orient["forward"], "orientation.forward");
                    var upRaw = ParseRawVector(orient["up"], "orientation.up");
                    OrthonormalOrientation(eye, fwdRaw, upRaw, out var upv, out var fwd);
                    v3.SetOrientation(new ViewOrientation3D(eye, upv, fwd));
                }
                if (item["sectionBox"] is JObject sb3)
                {
                    var tr3 = OrthonormalTransform(
                        ToXyz(sb3["origin"]),
                        ParseRawVector(sb3["basisX"], "sectionBox.basisX"),
                        ParseRawVector(sb3["basisY"], "sectionBox.basisY"),
                        ParseRawVector(sb3["basisZ"], "sectionBox.basisZ"),
                        "sectionBox");
                    var box3 = new BoundingBoxXYZ { Min = ToXyz(sb3["min"]), Max = ToXyz(sb3["max"]), Transform = tr3 };
                    v3.SetSectionBox(box3);
                    v3.IsSectionBoxActive = true;
                }
                view = v3;
            }
            else if (kind == "draftingview")
            {
                var vft = pickVft(ViewFamily.Drafting);
                if (vft == null) throw new ToolFailure("No drafting view type in the project.");
                view = ViewDrafting.Create(doc, vft.Id);
            }
            else if (kind == "section" || kind == "detail")
            {
                var vft = pickVft(kind == "section" ? ViewFamily.Section : ViewFamily.Detail);
                if (vft == null) throw new ToolFailure("No " + kind + " view type in the project.");
                BoundingBoxXYZ bb;
                if (item["sectionBox"] is JObject sb)
                {
                    var o = ToXyz(sb["origin"]);
                    var ax = ParseRawVector(sb["basisX"], "sectionBox.basisX");
                    var ay = ParseRawVector(sb["basisY"], "sectionBox.basisY");
                    var az = ParseRawVector(sb["basisZ"], "sectionBox.basisZ");
                    var lmin = ToXyz(sb["min"]);
                    var lmax = ToXyz(sb["max"]);
                    var inTr = OrthonormalTransform(o, -ax, ay, -az, "sectionBox");
                    bb = new BoundingBoxXYZ
                    {
                        Min = new XYZ(-lmax.X, lmin.Y, -lmax.Z),
                        Max = new XYZ(-lmin.X, lmax.Y, -lmin.Z),
                        Transform = inTr,
                    };
                }
                else
                {
                    var min = ToXyz(item["bboxMin"]);
                    var max = ToXyz(item["bboxMax"]);
                    var center = (min + max) / 2.0;
                    var direction = ((string)item["direction"] ?? "south").ToLowerInvariant();
                    var alongY = direction == "east" || direction == "west";
                    var width = alongY ? Math.Abs(max.Y - min.Y) : Math.Abs(max.X - min.X);
                    var height = Math.Abs(max.Z - min.Z);
                    var depth = Math.Max(alongY ? Math.Abs(max.X - min.X) : Math.Abs(max.Y - min.Y), 1.0);
                    XYZ right, up, viewDir;
                    switch (direction)
                    {
                        case "south": right = -XYZ.BasisX; up = XYZ.BasisZ; viewDir = XYZ.BasisY; break;
                        // right * up must equal viewDir (right-handed view basis): east needs -Y, west needs +Y.
                        case "east": right = -XYZ.BasisY; up = XYZ.BasisZ; viewDir = -XYZ.BasisX; break;
                        case "west": right = XYZ.BasisY; up = XYZ.BasisZ; viewDir = XYZ.BasisX; break;
                        default: right = XYZ.BasisX; up = XYZ.BasisZ; viewDir = -XYZ.BasisY; break;
                    }
                    var transform = Transform.Identity;
                    transform.Origin = center - viewDir * (depth / 2.0);
                    transform.BasisX = right;
                    transform.BasisY = up;
                    transform.BasisZ = viewDir;
                    bb = new BoundingBoxXYZ
                    {
                        Min = new XYZ(-width / 2.0, -height / 2.0, 0),
                        Max = new XYZ(width / 2.0, height / 2.0, depth),
                        Transform = transform,
                    };
                }
                view = kind == "section" ? ViewSection.CreateSection(doc, vft.Id, bb) : ViewSection.CreateDetail(doc, vft.Id, bb);
            }
            else if (kind == "elevation")
            {
                var vft = pickVft(ViewFamily.Elevation);
                if (vft == null) throw new ToolFailure("No elevation view type in the project.");
                var ownerPlan = doc.ActiveView as ViewPlan;
                if (ownerPlan == null || ownerPlan.IsTemplate)
                    ownerPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
                if (ownerPlan == null) throw new ToolFailure("Creating an elevation requires a floor plan in the project.");
                var origin = ToXyz(item["point"]);
                if (!(item["point"] is JObject po && po["z"] != null))
                    origin = new XYZ(origin.X, origin.Y, ownerPlan.GenLevel != null ? ownerPlan.GenLevel.Elevation : 0);
                var scale = item["scale"] != null ? (int)item["scale"] : 100;
                var marker = ElevationMarker.CreateElevationMarker(doc, vft.Id, origin, scale);
                if (marker == null) throw new ToolFailure("Revit did not create the elevation marker.");
                var dir = (string)item["direction"] ?? "north";
                var index = dir == "east" ? 1 : dir == "south" ? 2 : dir == "west" ? 3 : 0;
                view = marker.CreateElevation(doc, ownerPlan.Id, index);
            }
            if (view == null) throw new ToolFailure("Revit did not create the view.");
            var name = (string)item["name"];
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { view.Name = name; } catch (Exception) { }
            }
            if (kind != "rendering")
            {
                if (item["scale"] != null)
                {
                    try { view.Scale = (int)item["scale"]; } catch (Exception) { }
                }
                if (item["detailLevel"] != null)
                {
                    try { view.DetailLevel = ParseDetailLevel((string)item["detailLevel"]); } catch (Exception) { }
                }
                if (item["discipline"] != null)
                {
                    try { view.Discipline = ParseDiscipline((string)item["discipline"]); } catch (Exception) { }
                }
                if (item["templateId"] != null)
                {
                    try { view.ViewTemplateId = MakeId((long)item["templateId"]); } catch (Exception) { }
                }
                SetViewPhaseParameters(doc, view, item);
            }
            return view;
        }

        private JObject ApplyCreateView(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var items = (payload["views"] as JArray) ?? new JArray();
            var created = new JArray();
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: create views", () =>
            {
                foreach (JObject item in items)
                {
                    try
                    {
                        var view = CreateViewFromPayload(doc, item);
                        created.Add(new JObject { ["id"] = IdValue(view.Id), ["name"] = view.Name ?? "", ["type"] = ViewTypeName(view) });
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["kind"] = item["kind"], ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // ---- duplicate_view ----

        private RevitWritePlan PrepareDuplicateView(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var ids = RequiredIds(args, "viewIds");
            var views = ids.Select(id => doc.GetElement(MakeId(id)) as View).Where(v => v != null).ToList();
            if (views.Count == 0) throw new ToolFailure("The specified views were not found.");
            var option = (Str(args, "option", "withDetailing") ?? "withDetailing").ToLowerInvariant();
            if (option != "duplicate" && option != "dependent" && option != "withdetailing")
                throw new ToolFailure("option must be duplicate, dependent, or withDetailing.");
            var name = Str(args, "name");
            if (!string.IsNullOrWhiteSpace(name) && views.Count != 1)
                throw new ToolFailure("name can only be set for a single view; for multiple views, use prefix/suffix.");
            var prefix = Str(args, "prefix", "");
            var suffix = Str(args, "suffix", "");
            var lines = new List<string>
            {
                "Views to duplicate: " + views.Count + ", option: " + option,
            };
            lines.AddRange(views.Take(5).Select(v => "«" + v.Name + "» (" + ViewTypeName(v) + ") → " + (!string.IsNullOrWhiteSpace(name) ? "«" + name + "»" : "«" + prefix + v.Name + suffix + "»")));
            if (views.Count > 5) lines.Add("…and " + (views.Count - 5) + " more");
            return Plan("Duplicate views: " + views.Count, lines, new JObject
            {
                ["viewIds"] = ToJArray(views.Select(v => IdValue(v.Id))),
                ["option"] = option,
                ["name"] = name ?? "",
                ["prefix"] = prefix ?? "",
                ["suffix"] = suffix ?? "",
            });
        }

        private JObject ApplyDuplicateView(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var optionText = (string)payload["option"];
            var option = optionText == "duplicate" ? ViewDuplicateOption.Duplicate : optionText == "dependent" ? ViewDuplicateOption.AsDependent : ViewDuplicateOption.WithDetailing;
            var name = (string)payload["name"];
            var prefix = (string)payload["prefix"] ?? "";
            var suffix = (string)payload["suffix"] ?? "";
            var created = new JArray();
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: duplicate views", () =>
            {
                foreach (var id in Ids(payload, "viewIds"))
                {
                    var view = doc.GetElement(MakeId(id)) as View;
                    if (view == null)
                    {
                        problems.Add(new JObject { ["viewId"] = id, ["reason"] = "view not found" });
                        continue;
                    }
                    try
                    {
                        var newId = view.Duplicate(option);
                        var newView = doc.GetElement(newId) as View;
                        if (newView == null)
                        {
                            problems.Add(new JObject { ["viewId"] = id, ["reason"] = "Revit did not create the view" });
                            continue;
                        }
                        var targetName = !string.IsNullOrWhiteSpace(name) ? name : prefix + (view.Name ?? "") + suffix;
                        if (!string.IsNullOrWhiteSpace(targetName))
                        {
                            try { newView.Name = targetName; } catch (Exception) { }
                        }
                        created.Add(new JObject { ["sourceViewId"] = id, ["id"] = IdValue(newView.Id), ["name"] = newView.Name ?? "" });
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["viewId"] = id, ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = created.Count > 0, ["created"] = created };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        // ---- apply_view_template / create_view_template ----

        private RevitWritePlan PrepareApplyViewTemplate(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var ids = RequiredIds(args, "viewIds");
            var views = ids.Select(id => doc.GetElement(MakeId(id)) as View).Where(v => v != null).ToList();
            if (views.Count == 0) throw new ToolFailure("The specified views were not found.");
            var action = (Str(args, "action", "") ?? "").ToLowerInvariant();
            View template = ResolveTemplate(doc, args, "templateId", "templateName");
            if (action == "remove" || (action.Length == 0 && template == null))
            {
                return Plan("Remove view template from " + views.Count + " views", views.Take(5).Select(v => "«" + v.Name + "»").ToList(), new JObject
                {
                    ["viewIds"] = ToJArray(views.Select(v => IdValue(v.Id))),
                    ["remove"] = true,
                });
            }
            if (template == null)
                throw new ToolFailure("Specify the templateId or templateName of the template (or action=remove to remove the template).");
            var lines = new List<string> { "Template: «" + template.Name + "» (id " + IdValue(template.Id) + ")", "Views: " + views.Count };
            lines.AddRange(views.Take(5).Select(v => "«" + v.Name + "» (" + ViewTypeName(v) + ")"));
            return Plan("Apply view template: " + views.Count, lines, new JObject
            {
                ["viewIds"] = ToJArray(views.Select(v => IdValue(v.Id))),
                ["remove"] = false,
                ["templateId"] = IdValue(template.Id),
            });
        }

        private JObject ApplyApplyViewTemplate(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var remove = payload["remove"] != null && (bool)payload["remove"];
            var templateId = remove ? ElementId.InvalidElementId : MakeId((long)payload["templateId"]);
            var applied = 0;
            var problems = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: view template", () =>
            {
                foreach (var id in Ids(payload, "viewIds"))
                {
                    var view = doc.GetElement(MakeId(id)) as View;
                    if (view == null)
                    {
                        problems.Add(new JObject { ["viewId"] = id, ["reason"] = "view not found" });
                        continue;
                    }
                    try
                    {
                        view.ViewTemplateId = templateId;
                        applied++;
                    }
                    catch (Exception ex)
                    {
                        problems.Add(new JObject { ["viewId"] = id, ["reason"] = ex.Message });
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = applied, ["failed"] = problems.Count };
            if (problems.Count > 0) result["problems"] = new JArray(problems.Take(50));
            AddWarnings(result, warnings);
            return result;
        }

        private RevitWritePlan PrepareCreateViewTemplate(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var name = RequiredStr(args, "templateName");
            var sourceId = OptLong(args, "sourceViewId");
            if (sourceId.HasValue)
            {
                var source = doc.GetElement(MakeId(sourceId.Value)) as View;
                if (source == null) throw new ToolFailure("Source view with id " + sourceId.Value + " not found.");
                if (source.IsTemplate) throw new ToolFailure("View " + sourceId.Value + " is already a template.");
                return Plan("Create view template «" + name + "»", new[] { "From view «" + source.Name + "» (" + ViewTypeName(source) + ")" }, new JObject
                {
                    ["sourceViewId"] = sourceId.Value,
                    ["templateName"] = name,
                });
            }
            var viewSpec = args["view"] as JObject;
            if (viewSpec == null) throw new ToolFailure("Specify sourceViewId (an existing view) or view (explicit create_view settings object).");
            var prepArgs = new JObject { ["views"] = new JArray(viewSpec.DeepClone()) };
            var inner = PrepareCreateView(app, prepArgs);
            var items = inner.Payload["views"] as JArray;
            if (items == null || items.Count != 1) throw new ToolFailure("Could not validate the view settings.");
            var lines = new List<string> { "Create view template «" + name + "» from explicit settings:" };
            lines.AddRange(inner.Lines ?? new string[0]);
            return Plan("Create view template «" + name + "»", lines.Take(20), new JObject
            {
                ["view"] = items[0].DeepClone(),
                ["templateName"] = name,
            });
        }

        private JObject ApplyCreateViewTemplate(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var templateName = (string)payload["templateName"];
            View template = null;
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: create view template", () =>
            {
                var sourceId = payload["sourceViewId"];
                if (sourceId != null && sourceId.Type != JTokenType.Null)
                {
                    var source = doc.GetElement(MakeId((long)sourceId)) as View;
                    if (source == null) throw new ToolFailure("Source view not found.");
                    template = source.CreateViewTemplate();
                    if (template == null) throw new ToolFailure("Revit did not create a view template from «" + (source.Name ?? "") + "».");
                    template.Name = templateName;
                }
                else
                {
                    var item = payload["view"] as JObject;
                    if (item == null) throw new ToolFailure("View settings are missing.");
                    var temp = CreateViewFromPayload(doc, item);
                    var tempId = temp.Id;
                    try
                    {
                        template = temp.CreateViewTemplate();
                        if (template == null) throw new ToolFailure("Revit did not create a view template from the temporary view.");
                        template.Name = templateName;
                    }
                    finally
                    {
                        try { if (temp != null && temp.IsValidObject) doc.Delete(tempId); } catch (Exception) { }
                    }
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["templateId"] = IdValue(template.Id), ["name"] = template.Name ?? "" };
            AddWarnings(result, warnings);
            return result;
        }

        // ---- set_view_properties ----

        private RevitWritePlan PrepareSetViewProperties(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var view = ResolveView(doc, args);
            if (view == null) throw new ToolFailure("Could not determine the view.");
            var payload = new JObject { ["viewId"] = IdValue(view.Id) };
            var lines = new List<string>();
            if (args["nonControlledTemplateParams"] is JArray nonControlledArgs)
            {
                if (!view.IsTemplate) throw new ToolFailure("nonControlledTemplateParams can only be set on a view template.");
                var names = nonControlledArgs.Select(t => (string)t).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                if (names.Count > 0)
                {
                    payload["nonControlledTemplateParams"] = new JArray(names);
                    lines.Add("Non-controlled template parameters: " + string.Join(", ", names));
                }
            }
            var name = Str(args, "name");
            if (!string.IsNullOrWhiteSpace(name)) { payload["name"] = name; lines.Add("Name: «" + view.Name + "» → «" + name + "»"); }
            var scale = OptInt(args, "scale");
            if (scale.HasValue) { if (scale.Value < 1) throw new ToolFailure("scale must be positive (1:N)."); payload["scale"] = scale.Value; lines.Add("Scale: 1:" + scale.Value); }
            var detail = Str(args, "detailLevel");
            if (!string.IsNullOrWhiteSpace(detail)) { ParseDetailLevel(detail); payload["detailLevel"] = detail; lines.Add("Detail level: " + detail); }
            var discipline = Str(args, "discipline");
            if (!string.IsNullOrWhiteSpace(discipline)) { ParseDiscipline(discipline); payload["discipline"] = discipline; lines.Add("Discipline: " + discipline); }
            var phaseText = Str(args, "phase");
            if (!string.IsNullOrWhiteSpace(phaseText))
            {
                var phase = ResolvePhase(doc, phaseText);
                payload["phaseId"] = IdValue(phase.Id);
                lines.Add("Phase: " + phase.Name);
            }
            var phaseFilterText = Str(args, "phaseFilter");
            if (!string.IsNullOrWhiteSpace(phaseFilterText))
            {
                var phaseFilter = ResolvePhaseFilterText(doc, phaseFilterText);
                payload["phaseFilterId"] = IdValue(phaseFilter.Id);
                lines.Add("Phase filter: " + (phaseFilter.Name ?? ""));
            }
            foreach (var flag in new[] { "cropActive", "cropVisible" })
            {
                if (args[flag] != null && args[flag].Type != JTokenType.Null)
                {
                    var value = Bool(args, flag);
                    payload[flag] = value;
                    lines.Add((flag == "cropActive" ? "Crop region active: " : "Show crop region: ") + (value ? "yes" : "no"));
                }
            }
            if (args["cropBoxMin"] != null || args["cropBoxMax"] != null)
            {
                if (args["cropBoxMin"] == null || args["cropBoxMax"] == null)
                    throw new ToolFailure("A view crop box requires both points: cropBoxMin and cropBoxMax.");
                if (view is ViewSheet) throw new ToolFailure("A crop box cannot be set on a sheet.");
                var min = ToXyz(args["cropBoxMin"]);
                var max = ToXyz(args["cropBoxMax"]);
                payload["cropBoxMin"] = args["cropBoxMin"].DeepClone();
                payload["cropBoxMax"] = args["cropBoxMax"].DeepClone();
                lines.Add("Crop box: " + PointJson(min).ToString(Newtonsoft.Json.Formatting.None) + " - " + PointJson(max).ToString(Newtonsoft.Json.Formatting.None) + " mm");
            }
            foreach (var key in new[] { "viewRangeTopOffset", "viewRangeCutOffset", "viewRangeBottomOffset", "viewRangeDepthOffset" })
            {
                if (args[key] == null || args[key].Type == JTokenType.Null) continue;
                if (!(view is ViewPlan)) throw new ToolFailure("View range offsets can only be set on floor plan views.");
                var value = Num(args, key, 0);
                payload[key] = value;
                lines.Add(key + ": " + value.ToString("0.###", CultureInfo.InvariantCulture) + " mm");
            }
            foreach (var pair in new[] {
                Tuple.Create("viewRangeTopLevel", "viewRangeTopLevelId"),
                Tuple.Create("viewRangeCutLevel", "viewRangeCutLevelId"),
                Tuple.Create("viewRangeBottomLevel", "viewRangeBottomLevelId"),
                Tuple.Create("viewRangeDepthLevel", "viewRangeDepthLevelId") })
            {
                if (args[pair.Item1] == null || args[pair.Item1].Type == JTokenType.Null) continue;
                if (!(view is ViewPlan)) throw new ToolFailure("View range plane levels can only be set on floor plan views.");
                var text = Str(args, pair.Item1) ?? "";
                ElementId levelId = ElementId.InvalidElementId;
                if (!string.IsNullOrWhiteSpace(text) && text.Trim() != "-1" && !string.Equals(text.Trim(), "none", StringComparison.OrdinalIgnoreCase))
                {
                    var lvl = ResolveLevel(doc, text, required: true);
                    levelId = lvl.Id;
                }
                payload[pair.Item2] = IdValue(levelId);
                lines.Add(pair.Item1 + ": " + (IdValue(levelId) > 0 ? IdValue(levelId).ToString(CultureInfo.InvariantCulture) : "none"));
            }
            if (args["sectionBoxMin"] != null || args["sectionBoxMax"] != null)
            {
                if (args["sectionBoxMin"] == null || args["sectionBoxMax"] == null)
                    throw new ToolFailure("A section box requires both points: sectionBoxMin and sectionBoxMax.");
                if (!(view is View3D)) throw new ToolFailure("A section box can only be set on a 3D view.");
                var min = ToXyz(args["sectionBoxMin"]);
                var max = ToXyz(args["sectionBoxMax"]);
                payload["sectionBoxMin"] = args["sectionBoxMin"].DeepClone();
                payload["sectionBoxMax"] = args["sectionBoxMax"].DeepClone();
                lines.Add("Section box: " + PointJson(min).ToString(Newtonsoft.Json.Formatting.None) + " - " + PointJson(max).ToString(Newtonsoft.Json.Formatting.None) + " mm");
            }
            if (lines.Count == 0) throw new ToolFailure("No view properties specified.");
            lines.Insert(0, "View: «" + view.Name + "» (" + ViewTypeName(view) + ", id " + IdValue(view.Id) + ")");
            return Plan("Modify view properties", lines, payload);
        }

        private JObject ApplySetViewProperties(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
            if (view == null) throw new ToolFailure("View not found.");
            var changed = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: view properties", () =>
            {
                if (payload["name"] != null) { view.Name = (string)payload["name"]; changed.Add("name"); }
                if (payload["scale"] != null) { var wantScale = (int)payload["scale"]; if (view.Scale != wantScale) { view.Scale = wantScale; changed.Add("scale"); } }
                if (payload["detailLevel"] != null) { var wantDetail = ParseDetailLevel((string)payload["detailLevel"]); if (view.DetailLevel != wantDetail) { view.DetailLevel = wantDetail; changed.Add("detailLevel"); } }
                if (payload["discipline"] != null) { var wantDiscipline = ParseDiscipline((string)payload["discipline"]); if (view.Discipline != wantDiscipline) { view.Discipline = wantDiscipline; changed.Add("discipline"); } }
                if (payload["phaseId"] != null)
                {
                    var p = view.get_Parameter(BuiltInParameter.VIEW_PHASE);
                    if (p != null && !p.IsReadOnly)
                    {
                        var wantPhase = MakeId((long)payload["phaseId"]);
                        if (p.AsElementId() == null || IdValue(p.AsElementId()) != IdValue(wantPhase))
                        {
                            p.Set(wantPhase);
                            changed.Add("phase");
                        }
                    }
                }
                if (payload["phaseFilterId"] != null)
                {
                    var p = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER);
                    if (p != null && !p.IsReadOnly)
                    {
                        var wantFilter = MakeId((long)payload["phaseFilterId"]);
                        if (p.AsElementId() == null || IdValue(p.AsElementId()) != IdValue(wantFilter))
                        {
                            p.Set(wantFilter);
                            changed.Add("phaseFilter");
                        }
                    }
                }
                if (payload["nonControlledTemplateParams"] is JArray nonControlledList)
                {
                    var ids = new List<ElementId>(view.GetNonControlledTemplateParameterIds());
                    foreach (var token in nonControlledList)
                    {
                        var text = ((string)token ?? "").Trim();
                        if (text.Length == 0) continue;
                        ElementId pid = null;
                        BuiltInParameter bp;
                        if (Enum.TryParse(text, true, out bp)) pid = new ElementId(bp);
                        else
                        {
                            Parameter match = null;
                            try { match = view.LookupParameter(text); } catch (Exception) { }
                            if (match == null)
                            {
                                try
                                {
                                    foreach (Parameter prm in view.Parameters)
                                    {
                                        if (prm != null && prm.Definition != null && string.Equals(prm.Definition.Name, text, StringComparison.OrdinalIgnoreCase)) { match = prm; break; }
                                    }
                                }
                                catch (Exception) { }
                            }
                            if (match != null) pid = match.Id;
                        }
                        if (pid != null && !ids.Any(x => IdValue(x) == IdValue(pid))) ids.Add(pid);
                    }
                    view.SetNonControlledTemplateParameterIds(ids);
                    changed.Add("nonControlledTemplateParams");
                }
                if (payload["cropActive"] != null) { view.CropBoxActive = (bool)payload["cropActive"]; changed.Add("cropActive"); }
                if (payload["cropVisible"] != null) { view.CropBoxVisible = (bool)payload["cropVisible"]; changed.Add("cropVisible"); }
                if (payload["cropBoxMin"] != null && payload["cropBoxMax"] != null)
                {
                    var min = ToXyz(payload["cropBoxMin"]);
                    var max = ToXyz(payload["cropBoxMax"]);
                    var currentCrop = view.CropBox;
                    var cropTransform = currentCrop != null && currentCrop.Transform != null ? currentCrop.Transform : Transform.Identity;
                    view.CropBox = new BoundingBoxXYZ { Min = min, Max = max, Transform = cropTransform };
                    changed.Add("cropBox");
                }
                if (view is ViewPlan planForRange)
                {
                    var range = planForRange.GetViewRange();
                    var any = false;
                    var mapping = new[]
                    {
                        Tuple.Create("viewRangeTopOffset", PlanViewPlane.TopClipPlane),
                        Tuple.Create("viewRangeCutOffset", PlanViewPlane.CutPlane),
                        Tuple.Create("viewRangeBottomOffset", PlanViewPlane.BottomClipPlane),
                        Tuple.Create("viewRangeDepthOffset", PlanViewPlane.ViewDepthPlane),
                    };
                    foreach (var pair in mapping)
                    {
                        if (payload[pair.Item1] == null) continue;
                        range.SetOffset(pair.Item2, FromMm((double)payload[pair.Item1]));
                        any = true;
                    }
                    var levelMapping = new[]
                    {
                        Tuple.Create("viewRangeTopLevelId", PlanViewPlane.TopClipPlane),
                        Tuple.Create("viewRangeCutLevelId", PlanViewPlane.CutPlane),
                        Tuple.Create("viewRangeBottomLevelId", PlanViewPlane.BottomClipPlane),
                        Tuple.Create("viewRangeDepthLevelId", PlanViewPlane.ViewDepthPlane),
                    };
                    foreach (var pair in levelMapping)
                    {
                        if (payload[pair.Item1] == null) continue;
                        var lid = (long)payload[pair.Item1];
                        range.SetLevelId(pair.Item2, lid > 0 ? MakeId(lid) : ElementId.InvalidElementId);
                        any = true;
                    }
                    if (any)
                    {
                        planForRange.SetViewRange(range);
                        changed.Add("viewRange");
                    }
                }
                if (payload["sectionBoxMin"] != null && payload["sectionBoxMax"] != null && view is View3D)
                {
                    var min = ToXyz(payload["sectionBoxMin"]);
                    var max = ToXyz(payload["sectionBoxMax"]);
                    var box = new BoundingBoxXYZ { Min = min, Max = max, Transform = Transform.Identity };
                    ((View3D)view).SetSectionBox(box);
                    changed.Add("sectionBox");
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["viewId"] = IdValue(view.Id), ["changed"] = changed };
            AddWarnings(result, warnings);
            return result;
        }

        // ---- manage_view_visibility ----

        private RevitWritePlan PrepareManageViewVisibility(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var view = ResolveView(doc, args);
            if (view == null) throw new ToolFailure("Could not determine the view.");
            var payload = new JObject { ["viewId"] = IdValue(view.Id) };
            var lines = new List<string>();
            List<long> ResolveCategoryIds(string name, string label)
            {
                var ids = new List<long>();
                foreach (var text in Strings(args, name))
                {
                    var bic = ResolveCategory(doc, text);
                    var id = CategoryId(doc, bic);
                    if (id == ElementId.InvalidElementId || !ids.Contains(IdValue(id)))
                        ids.Add(IdValue(id));
                }
                if (ids.Count > 0) lines.Add(label + ": " + string.Join(", ", ids.Select(id => ((BuiltInCategory)id).ToString())));
                return ids;
            }
            var hideCats = ResolveCategoryIds("hideCategories", "Hide categories");
            var showCats = ResolveCategoryIds("showCategories", "Show categories");
            if (hideCats.Count > 0) payload["hideCategories"] = ToJArray(hideCats);
            if (showCats.Count > 0) payload["showCategories"] = ToJArray(showCats);
            var hideElements = Ids(args, "hideElements");
            var showElements = Ids(args, "showElements");
            if (hideElements.Count > 0) { payload["hideElements"] = ToJArray(hideElements); lines.Add("Hide elements: " + hideElements.Count); }
            if (showElements.Count > 0) { payload["showElements"] = ToJArray(showElements); lines.Add("Show elements: " + showElements.Count); }
            if (doc.IsWorkshared)
            {
                foreach (var pair in new[] { Tuple.Create("hideWorksets", "hideWorksets", "Hide worksets"), Tuple.Create("showWorksets", "showWorksets", "Show worksets") })
                {
                    var names = Strings(args, pair.Item1);
                    if (names.Count == 0) continue;
                    var ids = new List<long>();
                    var table = doc.GetWorksetTable();
                    foreach (var n in names)
                    {
                        var ws = new FilteredWorksetCollector(doc).WherePasses(new WorksetKindFilter(WorksetKind.UserWorkset)).ToWorksets()
                            .FirstOrDefault(w => string.Equals(w.Name, n, StringComparison.OrdinalIgnoreCase) || w.Id.IntegerValue.ToString(CultureInfo.InvariantCulture) == n);
                        if (ws == null) throw new ToolFailure("Workset «" + n + "» not found.");
                        ids.Add(ws.Id.IntegerValue);
                    }
                    payload[pair.Item2] = ToJArray(ids);
                    lines.Add(pair.Item3 + ": " + string.Join(", ", names));
                }
            }
            foreach (var pair in new[] { Tuple.Create("addFilters", "addFilters", "Add filters"), Tuple.Create("removeFilters", "removeFilters", "Remove filters") })
            {
                var names = Strings(args, pair.Item1);
                if (names.Count == 0) continue;
                var ids = new List<long>();
                var filters = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>().ToList();
                foreach (var n in names)
                {
                    var f = filters.FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))
                        ?? filters.FirstOrDefault(x => (x.Name ?? "").IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (f == null) throw new ToolFailure("Filter «" + n + "» not found. List: list_view_filters.");
                    ids.Add(IdValue(f.Id));
                }
                payload[pair.Item2] = ToJArray(ids);
                lines.Add(pair.Item3 + ": " + string.Join(", ", names));
            }
            if (lines.Count == 0) throw new ToolFailure("No visibility changes specified.");
            lines.Insert(0, "View: «" + view.Name + "» (id " + IdValue(view.Id) + ")");
            return Plan("Visibility in view «" + view.Name + "»", lines, payload);
        }

        private JObject ApplyManageViewVisibility(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
            if (view == null) throw new ToolFailure("View not found.");
            var changes = 0;
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: view visibility", () =>
            {
                foreach (var id in Ids(payload, "hideCategories")) { view.SetCategoryHidden(MakeId(id), true); changes++; }
                foreach (var id in Ids(payload, "showCategories")) { view.SetCategoryHidden(MakeId(id), false); changes++; }
                var hideElements = Ids(payload, "hideElements");
                if (hideElements.Count > 0) { view.HideElements(hideElements.Select(MakeId).ToList()); changes++; }
                var showElements = Ids(payload, "showElements");
                if (showElements.Count > 0) { view.UnhideElements(showElements.Select(MakeId).ToList()); changes++; }
                if (doc.IsWorkshared)
                {
                    foreach (var id in Ids(payload, "hideWorksets")) { view.SetWorksetVisibility(new WorksetId((int)id), WorksetVisibility.Hidden); changes++; }
                    foreach (var id in Ids(payload, "showWorksets")) { view.SetWorksetVisibility(new WorksetId((int)id), WorksetVisibility.Visible); changes++; }
                }
                foreach (var id in Ids(payload, "addFilters")) { view.AddFilter(MakeId(id)); changes++; }
                foreach (var id in Ids(payload, "removeFilters")) { view.RemoveFilter(MakeId(id)); changes++; }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["changes"] = changes };
            AddWarnings(result, warnings);
            return result;
        }

        // ---- graphics overrides ----

        private static Color ParseOverrideColor(JObject obj, string key)
        {
            var text = Str(obj, key);
            byte r, g, b;
            if (!string.IsNullOrWhiteSpace(text) && TryParseHexColor(text, out r, out g, out b))
                return new Color(r, g, b);
            return null;
        }

        private static ElementId ResolveLinePattern(Document doc, string name, JObject definition = null)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var trimmed = name.Trim();
            if (string.Equals(trimmed, "solid", StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, "solid line", StringComparison.OrdinalIgnoreCase))
                return LinePatternElement.GetSolidPatternId();
            var match = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>()
                .FirstOrDefault(x => string.Equals(x.Name ?? "", trimmed, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Id;
            if (doc == null || definition == null) return null;
            var segmentsJson = definition["segments"] as JArray;
            if (segmentsJson == null || segmentsJson.Count == 0) return null;
            try
            {
                var pattern = new LinePattern(trimmed);
                var segments = new List<LinePatternSegment>();
                foreach (JObject seg in segmentsJson.OfType<JObject>())
                {
                    LinePatternSegmentType type;
                    var typeText = seg["type"] != null ? seg["type"].ToString() : "Dash";
                    if (!Enum.TryParse(typeText, true, out type) || type == LinePatternSegmentType.Invalid) continue;
                    var lengthMm = seg["lengthMm"] != null ? seg["lengthMm"].Value<double>() : 0;
                    if (lengthMm <= 0) continue;
                    segments.Add(new LinePatternSegment(type, FromMm(lengthMm)));
                }
                if (segments.Count == 0) return null;
                pattern.SetSegments(segments);
                var created = LinePatternElement.Create(doc, pattern);
                return created != null ? created.Id : null;
            }
            catch (Exception) { return null; }
        }

        private static ElementId ResolveFillPattern(Document doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var trimmed = name.Trim();
            var match = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(x => string.Equals(x.Name ?? "", trimmed, StringComparison.OrdinalIgnoreCase));
            return match != null ? match.Id : null;
        }

        private static OverrideGraphicSettings BuildOverrideSettings(Document doc, JObject obj, OverrideGraphicSettings current = null)
        {
            var ogs = current ?? new OverrideGraphicSettings();
            if (obj == null)
                return ogs;
            var colorText = Str(obj, "color");
            byte r, g, b;
            if (!string.IsNullOrWhiteSpace(colorText) && TryParseHexColor(colorText, out r, out g, out b))
            {
                var color = new Color(r, g, b);
                ogs.SetProjectionLineColor(color);
                ogs.SetCutLineColor(color);
                ogs.SetSurfaceForegroundPatternColor(color);
                ogs.SetCutForegroundPatternColor(color);
            }
            var c = ParseOverrideColor(obj, "projectionLineColor"); if (c != null) ogs.SetProjectionLineColor(c);
            c = ParseOverrideColor(obj, "cutLineColor"); if (c != null) ogs.SetCutLineColor(c);
            c = ParseOverrideColor(obj, "surfaceForegroundColor"); if (c != null) ogs.SetSurfaceForegroundPatternColor(c);
            c = ParseOverrideColor(obj, "surfaceBackgroundColor"); if (c != null) ogs.SetSurfaceBackgroundPatternColor(c);
            c = ParseOverrideColor(obj, "cutForegroundColor"); if (c != null) ogs.SetCutForegroundPatternColor(c);
            c = ParseOverrideColor(obj, "cutBackgroundColor"); if (c != null) ogs.SetCutBackgroundPatternColor(c);
            if (obj["projectionLineWeight"] != null && obj["projectionLineWeight"].Type != JTokenType.Null)
                ogs.SetProjectionLineWeight(Int(obj, "projectionLineWeight", 1));
            if (obj["cutLineWeight"] != null && obj["cutLineWeight"].Type != JTokenType.Null)
                ogs.SetCutLineWeight(Int(obj, "cutLineWeight", 1));
            if (doc != null)
            {
                var lp = ResolveLinePattern(doc, Str(obj, "projectionLinePatternName"), obj["projectionLinePattern"] as JObject);
                if (lp != null) ogs.SetProjectionLinePatternId(lp);
                lp = ResolveLinePattern(doc, Str(obj, "cutLinePatternName"), obj["cutLinePattern"] as JObject);
                if (lp != null) ogs.SetCutLinePatternId(lp);
                var fp = ResolveFillPattern(doc, Str(obj, "surfaceForegroundPatternName"));
                if (fp != null) ogs.SetSurfaceForegroundPatternId(fp);
                fp = ResolveFillPattern(doc, Str(obj, "surfaceBackgroundPatternName"));
                if (fp != null) ogs.SetSurfaceBackgroundPatternId(fp);
                fp = ResolveFillPattern(doc, Str(obj, "cutForegroundPatternName"));
                if (fp != null) ogs.SetCutForegroundPatternId(fp);
                fp = ResolveFillPattern(doc, Str(obj, "cutBackgroundPatternName"));
                if (fp != null) ogs.SetCutBackgroundPatternId(fp);
            }
            if (obj["surfaceForegroundPatternVisible"] != null && obj["surfaceForegroundPatternVisible"].Type == JTokenType.Boolean)
                ogs.SetSurfaceForegroundPatternVisible((bool)obj["surfaceForegroundPatternVisible"]);
            if (obj["surfaceBackgroundPatternVisible"] != null && obj["surfaceBackgroundPatternVisible"].Type == JTokenType.Boolean)
                ogs.SetSurfaceBackgroundPatternVisible((bool)obj["surfaceBackgroundPatternVisible"]);
            if (obj["cutForegroundPatternVisible"] != null && obj["cutForegroundPatternVisible"].Type == JTokenType.Boolean)
                ogs.SetCutForegroundPatternVisible((bool)obj["cutForegroundPatternVisible"]);
            if (obj["cutBackgroundPatternVisible"] != null && obj["cutBackgroundPatternVisible"].Type == JTokenType.Boolean)
                ogs.SetCutBackgroundPatternVisible((bool)obj["cutBackgroundPatternVisible"]);
            var dlText = Str(obj, "detailLevel");
            ViewDetailLevel dl;
            if (!string.IsNullOrWhiteSpace(dlText) && Enum.TryParse(dlText, true, out dl) && dl != ViewDetailLevel.Undefined)
                ogs.SetDetailLevel(dl);
            if (obj["transparency"] != null && obj["transparency"].Type != JTokenType.Null)
                ogs.SetSurfaceTransparency(Math.Max(0, Math.Min(100, Int(obj, "transparency", 0))));
            if (obj["halftone"] != null && obj["halftone"].Type != JTokenType.Null)
                ogs.SetHalftone(Bool(obj, "halftone", false));
            return ogs;
        }

        private static long ResolveParameterId(Document doc, IEnumerable<BuiltInCategory> categories, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName))
                throw new ToolFailure("No parameter specified for the filter rule.");
            BuiltInParameter bip;
            if (Enum.TryParse(parameterName.Trim(), true, out bip) && bip != BuiltInParameter.INVALID)
                return IdValue(new ElementId(bip));
            var catList = categories != null ? categories.ToList() : new List<BuiltInCategory>();
            var samples = new List<Element>();
            foreach (var cat in catList)
            {
                try
                {
                    var inst = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType().FirstElement();
                    if (inst != null) samples.Add(inst);
                    var typ = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsElementType().FirstElement();
                    if (typ != null) samples.Add(typ);
                }
                catch (Exception) { }
            }
            try
            {
                foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Take(40))
                    samples.Add(v);
            }
            catch (Exception) { }
            if (samples.Count == 0)
                throw new ToolFailure("No elements available to determine parameter «" + parameterName + "»: add a category with elements.");
            foreach (var sample in samples)
            {
                var match = FindParameter(doc, sample, parameterName);
                if (match.Parameter != null)
                    return IdValue(match.Parameter.Id);
            }
            throw new ToolFailure("Parameter «" + parameterName + "» not found on available sample elements for " + string.Join(", ", catList) + ".");
        }

        private static FilterRule BuildParameterFilterRule(Document doc, IEnumerable<BuiltInCategory> categories, JObject rule)
        {
            var parameter = RequiredStr(rule, "parameter");
            var op = NormalizeOp(Str(rule, "op", "equals"));
            var paramId = MakeId(ResolveParameterId(doc, categories, parameter));
            if (op == "has_value") return ParameterFilterRuleFactory.CreateHasValueParameterRule(paramId);
            if (op == "no_value") return ParameterFilterRuleFactory.CreateHasNoValueParameterRule(paramId);
            var value = Str(rule, "value", "") ?? "";
#if REVIT2023_OR_LATER
            switch (op)
            {
                case "equals": return ParameterFilterRuleFactory.CreateEqualsRule(paramId, value);
                case "not_equals": return ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value);
                case "contains": return ParameterFilterRuleFactory.CreateContainsRule(paramId, value);
                case "not_contains": return ParameterFilterRuleFactory.CreateNotContainsRule(paramId, value);
                case "starts_with": return ParameterFilterRuleFactory.CreateBeginsWithRule(paramId, value);
                case "not_starts_with": return ParameterFilterRuleFactory.CreateNotBeginsWithRule(paramId, value);
                case "ends_with": return ParameterFilterRuleFactory.CreateEndsWithRule(paramId, value);
                case "not_ends_with": return ParameterFilterRuleFactory.CreateNotEndsWithRule(paramId, value);
                case "gt": return ParameterFilterRuleFactory.CreateGreaterRule(paramId, value);
                case "gte": return ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, value);
                case "lt": return ParameterFilterRuleFactory.CreateLessRule(paramId, value);
                case "lte": return ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, value);
                default: throw new ToolFailure("Unknown filter condition: " + op);
            }
#else
            switch (op)
            {
                case "equals": return ParameterFilterRuleFactory.CreateEqualsRule(paramId, value, false);
                case "not_equals": return ParameterFilterRuleFactory.CreateNotEqualsRule(paramId, value, false);
                case "contains": return ParameterFilterRuleFactory.CreateContainsRule(paramId, value, false);
                case "not_contains": return ParameterFilterRuleFactory.CreateNotContainsRule(paramId, value, false);
                case "starts_with": return ParameterFilterRuleFactory.CreateBeginsWithRule(paramId, value, false);
                case "not_starts_with": return ParameterFilterRuleFactory.CreateNotBeginsWithRule(paramId, value, false);
                case "ends_with": return ParameterFilterRuleFactory.CreateEndsWithRule(paramId, value, false);
                case "not_ends_with": return ParameterFilterRuleFactory.CreateNotEndsWithRule(paramId, value, false);
                case "gt": return ParameterFilterRuleFactory.CreateGreaterRule(paramId, value, false);
                case "gte": return ParameterFilterRuleFactory.CreateGreaterOrEqualRule(paramId, value, false);
                case "lt": return ParameterFilterRuleFactory.CreateLessRule(paramId, value, false);
                case "lte": return ParameterFilterRuleFactory.CreateLessOrEqualRule(paramId, value, false);
                default: throw new ToolFailure("Unknown filter condition: " + op);
            }
#endif
        }

        // ---- manage_view_filters ----

        private RevitWritePlan PrepareManageViewFilters(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var action = (RequiredStr(args, "action") ?? "").ToLowerInvariant();
            if (action != "create" && action != "apply" && action != "remove" && action != "delete")
                throw new ToolFailure("action must be create, apply, remove, or delete.");
            var payload = new JObject { ["action"] = action };
            var lines = new List<string>();
            if (action == "create")
            {
                var name = RequiredStr(args, "name");
                var categories = ResolveCategories(doc, Strings(args, "categories"));
                if (categories.Count == 0) throw new ToolFailure("Specify the filter categories.");
                var rules = Objects(args, "rules").ToList();
                var view = ResolveView(doc, args, "viewId", "viewName");
                payload["name"] = name;
                payload["categories"] = ToJArray(categories.Select(c => (long)(int)c));
                payload["rules"] = new JArray(rules.Select(r => r.DeepClone()));
                if (view != null) payload["viewId"] = IdValue(view.Id);
                if (args["override"] is JObject o) payload["override"] = o.DeepClone();
                if (args["enabled"] != null && args["enabled"].Type != JTokenType.Null) payload["enabled"] = Bool(args, "enabled", true);
                if (args["visible"] != null && args["visible"].Type != JTokenType.Null) payload["visible"] = Bool(args, "visible", true);
                lines.Add("Create filter «" + name + "»");
                lines.Add("Categories: " + string.Join(", ", categories.Select(c => Category.GetCategory(doc, c)?.Name ?? c.ToString())));
                lines.Add((rules.Count == 0 ? "No rules (category filter)" : "Rules: " + rules.Count) + (view != null ? ", apply to view «" + view.Name + "»" : ""));
            }
            else
            {
                ParameterFilterElement filter = null;
                var filterId = OptLong(args, "filterId");
                if (filterId.HasValue)
                    filter = doc.GetElement(MakeId(filterId.Value)) as ParameterFilterElement;
                var filterName = Str(args, "filterName");
                if (filter == null && !string.IsNullOrWhiteSpace(filterName))
                    filter = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>()
                        .FirstOrDefault(f => string.Equals(f.Name, filterName, StringComparison.OrdinalIgnoreCase))
                        ?? new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>()
                        .FirstOrDefault(f => (f.Name ?? "").IndexOf(filterName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (filter == null)
                    throw new ToolFailure("Filter not found: specify filterId (ElementId) or filterName. List: list_view_filters.");
                payload["filterId"] = IdValue(filter.Id);
                lines.Add("Filter: «" + filter.Name + "» (id " + IdValue(filter.Id) + ")");
                if (action != "delete")
                {
                    var view = ResolveView(doc, args);
                    if (view == null) throw new ToolFailure("Could not determine the view.");
                    payload["viewId"] = IdValue(view.Id);
                    lines.Add("View: «" + view.Name + "»");
                    if (action == "apply" && args["override"] is JObject o) payload["override"] = o.DeepClone();
                    if (action == "apply" && args["enabled"] != null && args["enabled"].Type != JTokenType.Null) payload["enabled"] = Bool(args, "enabled", true);
                    if (action == "apply" && args["visible"] != null && args["visible"].Type != JTokenType.Null) payload["visible"] = Bool(args, "visible", true);
                }
            }
            var title = action == "create" ? "Create view filter" : action == "apply" ? "Apply filter to view" : action == "remove" ? "Remove filter from view" : "Delete filter from project";
            return Plan(title, lines, payload);
        }

        private static void ApplyFilterSettingsToView(Document doc, View view, ElementId filterId, JObject payload)
        {
            if (!view.IsFilterApplied(filterId))
                view.AddFilter(filterId);
            if (payload["override"] is JObject o)
                view.SetFilterOverrides(filterId, BuildOverrideSettings(doc, o));
            if (payload["enabled"] != null && payload["enabled"].Type == JTokenType.Boolean)
            {
#if REVIT2022_OR_LATER
                view.SetIsFilterEnabled(filterId, (bool)payload["enabled"]);
#endif
            }
            if (payload["visible"] != null && payload["visible"].Type == JTokenType.Boolean)
                view.SetFilterVisibility(filterId, (bool)payload["visible"]);
        }

        private JObject ApplyManageViewFilters(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var action = (string)payload["action"];
            List<string> warnings;
            var result = new JObject { ["applied"] = true, ["action"] = action };
            InTransaction(doc, "RevitIntelligentChat: view filters", () =>
            {
                if (action == "create")
                {
                    var categories = Ids(payload, "categories").Select(c => MakeId(c)).ToList();
                    var rules = new List<FilterRule>();
                    foreach (JObject rule in (JArray)payload["rules"])
                        rules.Add(BuildParameterFilterRule(doc, categories.Select(id => (BuiltInCategory)IdValue(id)), rule));
                    var filter = rules.Count == 0
                        ? ParameterFilterElement.Create(doc, (string)payload["name"], categories)
                        : ParameterFilterElement.Create(doc, (string)payload["name"], categories, new ElementParameterFilter(rules));
                    if (filter == null) throw new ToolFailure("Revit did not create the filter (the name may already be taken or the rule may be incompatible with the category).");
                    result["filterId"] = IdValue(filter.Id);
                    if (payload["viewId"] != null)
                    {
                        var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
                        if (view == null) throw new ToolFailure("View not found.");
                        ApplyFilterSettingsToView(doc, view, filter.Id, payload);
                    }
                }
                else if (action == "apply")
                {
                    var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
                    var filter = doc.GetElement(MakeId((long)payload["filterId"])) as ParameterFilterElement;
                    if (view == null || filter == null) throw new ToolFailure("View or filter not found.");
                    ApplyFilterSettingsToView(doc, view, filter.Id, payload);
                }
                else if (action == "remove")
                {
                    var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
                    if (view == null) throw new ToolFailure("View not found.");
                    view.RemoveFilter(MakeId((long)payload["filterId"]));
                }
                else if (action == "delete")
                {
                    doc.Delete(MakeId((long)payload["filterId"]));
                    result["deleted"] = true;
                }
                return 0;
            }, out warnings);
            AddWarnings(result, warnings);
            return result;
        }

        // ---- override_graphics / color_by_parameter ----

        private RevitWritePlan PrepareOverrideGraphics(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var view = ResolveView(doc, args);
            if (view == null) throw new ToolFailure("Could not determine the view.");
            var elementIds = Ids(args, "elementIds");
            var categories = ResolveCategories(doc, Strings(args, "categories"));
            if (elementIds.Count == 0 && categories.Count == 0)
                throw new ToolFailure("Specify elementIds and/or categories.");
            if (args["color"] != null)
            {
                byte r, g, b;
                if (args["color"].Type != JTokenType.Null && !TryParseHexColor((string)args["color"], out r, out g, out b))
                    throw new ToolFailure("color must be in #RRGGBB format.");
            }
            var reset = Bool(args, "reset", false);
            var hasChange = new[] { "color", "transparency", "halftone" }.Any(k => args[k] != null && args[k].Type != JTokenType.Null);
            if (reset == hasChange)
                throw new ToolFailure("Pass either reset=true or one or more of color, transparency and halftone.");
            var lines = new List<string> { "View: «" + view.Name + "»" };
            if (elementIds.Count > 0) lines.Add("Elements: " + elementIds.Count);
            if (categories.Count > 0) lines.Add("Categories: " + string.Join(", ", categories.Select(c => Category.GetCategory(doc, c)?.Name ?? c.ToString())));
            if (reset) lines.Add("Clear direct overrides on selected targets.");
            else lines.Add("Override: color " + (Str(args, "color") ?? "unchanged") + ", transparency " + (args["transparency"] != null ? args["transparency"].ToString() : "unchanged") + ", halftone " + (args["halftone"] != null ? args["halftone"].ToString() : "unchanged"));
            return Plan("Override graphics in view", lines, new JObject
            {
                ["viewId"] = IdValue(view.Id),
                ["elementIds"] = ToJArray(elementIds),
                ["categories"] = ToJArray(categories.Select(c => (long)(int)c)),
                ["reset"] = reset,
                ["settings"] = new JObject
                {
                    ["color"] = args["color"] != null ? args["color"].DeepClone() : JValue.CreateNull(),
                    ["transparency"] = args["transparency"] != null ? args["transparency"].DeepClone() : JValue.CreateNull(),
                    ["halftone"] = args["halftone"] != null ? args["halftone"].DeepClone() : JValue.CreateNull(),
                },
            });
        }

        private JObject ApplyOverrideGraphics(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
            if (view == null) throw new ToolFailure("View not found.");
            var reset = Bool(payload, "reset", false);
            var settings = (JObject)payload["settings"];
            var appliedElements = 0;
            var appliedCategories = 0;
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: graphics overrides", () =>
            {
                foreach (var id in Ids(payload, "elementIds"))
                {
                    if (doc.GetElement(MakeId(id)) == null) continue;
                    var elementId = MakeId(id);
                    view.SetElementOverrides(elementId, reset ? new OverrideGraphicSettings() : BuildOverrideSettings(doc, settings, view.GetElementOverrides(elementId)));
                    appliedElements++;
                }
                foreach (var id in Ids(payload, "categories"))
                {
                    var categoryId = MakeId(id);
                    view.SetCategoryOverrides(categoryId, reset ? new OverrideGraphicSettings() : BuildOverrideSettings(doc, settings, view.GetCategoryOverrides(categoryId)));
                    appliedCategories++;
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["elements"] = appliedElements, ["categories"] = appliedCategories };
            AddWarnings(result, warnings);
            return result;
        }

        private static readonly string[] DefaultPalette = { "#E64B35", "#4DBBD5", "#00A087", "#3C5488", "#F39B7F", "#8491B4", "#91D1C2", "#DC0000", "#7E6148", "#B09C85" };

        private RevitWritePlan PrepareColorByParameter(UIApplication app, JObject args)
        {
            var doc = RequireDoc(app);
            var view = ResolveView(doc, args);
            if (view == null) throw new ToolFailure("Could not determine the view.");
            var categories = ResolveCategories(doc, Strings(args, "categories"));
            if (categories.Count == 0) throw new ToolFailure("Specify categories.");
            var parameter = RequiredStr(args, "parameter");
            var palette = Strings(args, "palette");
            if (palette.Count == 0) palette = DefaultPalette.ToList();
            foreach (var p in palette)
            {
                byte r, g, b;
                if (!TryParseHexColor(p, out r, out g, out b))
                    throw new ToolFailure("Palette color «" + p + "» is not in #RRGGBB format.");
            }
            bool truncated;
            var query = new JObject { ["categories"] = new JArray(categories.Select(c => (string)c.ToString())) };
            var elements = CollectMatchingElements(doc, query, 20000, out truncated);
            var groups = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in elements)
            {
                var match = FindParameter(doc, element, parameter);
                if (match.Parameter == null) continue;
                var value = (ParameterText(match.Parameter) ?? "").Trim();
                if (value.Length == 0) continue;
                List<long> list;
                if (!groups.TryGetValue(value, out list)) { list = new List<long>(); groups[value] = list; }
                list.Add(IdValue(element.Id));
            }
            if (groups.Count == 0) throw new ToolFailure("None of the found elements have values for parameter «" + parameter + "».");
            var mapping = new JArray();
            var payloadGroups = new JArray();
            var lines = new List<string> { "View: «" + view.Name + "», parameter: «" + parameter + "»" };
            var index = 0;
            foreach (var group in groups.OrderByDescending(g => g.Value.Count))
            {
                var color = palette[index % palette.Count];
                index++;
                payloadGroups.Add(new JObject { ["value"] = group.Key, ["color"] = color, ["elementIds"] = ToJArray(group.Value) });
                mapping.Add(new JObject { ["value"] = group.Key, ["color"] = color, ["elements"] = group.Value.Count });
                if (lines.Count < 15) lines.Add("«" + group.Key + "» → " + color + " (" + group.Value.Count + " elements)");
            }
            if (truncated) lines.Add("Processed the first 20000 elements of the categories.");
            return Plan("Color by parameter «" + parameter + "»: " + groups.Count + " values", lines, new JObject
            {
                ["viewId"] = IdValue(view.Id),
                ["groups"] = payloadGroups,
            });
        }

        private JObject ApplyColorByParameter(UIApplication app, JObject payload)
        {
            var doc = RequireDoc(app);
            var view = doc.GetElement(MakeId((long)payload["viewId"])) as View;
            if (view == null) throw new ToolFailure("View not found.");
            var mapping = new JArray();
            List<string> warnings;
            InTransaction(doc, "RevitIntelligentChat: color by parameter", () =>
            {
                foreach (JObject group in (JArray)payload["groups"])
                {
                    byte r, g, b;
                    TryParseHexColor((string)group["color"], out r, out g, out b);
                    var color = new Color(r, g, b);
                    var ogs = new OverrideGraphicSettings();
                    ogs.SetProjectionLineColor(color);
                    ogs.SetCutLineColor(color);
                    ogs.SetSurfaceForegroundPatternColor(color);
                    ogs.SetCutForegroundPatternColor(color);
                    var count = 0;
                    foreach (var id in Ids(group, "elementIds"))
                    {
                        view.SetElementOverrides(MakeId(id), ogs);
                        count++;
                    }
                    mapping.Add(new JObject { ["value"] = group["value"], ["color"] = group["color"], ["elements"] = count });
                }
                return 0;
            }, out warnings);
            var result = new JObject { ["applied"] = true, ["mapping"] = mapping };
            AddWarnings(result, warnings);
            return result;
        }
    }
}

