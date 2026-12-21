using System;
using System.IO;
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
        private static Document FamilyDocument(UIApplication app, string name)
        {
            var active = RequireDoc(app);
            if (!active.IsFamilyDocument)
                throw new ToolFailure("The active document is a project. Activate the family document first.");
            if (!string.IsNullOrEmpty(name) &&
                !string.Equals(name, active.PathName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, active.Title, StringComparison.OrdinalIgnoreCase))
                throw new ToolFailure("The requested family is not active. Switch to its Revit chat.");
            return active;
        }

        private static Family LoadedFamily(Document project, string name)
        {
            if (project.IsFamilyDocument || project.IsModifiable)
                throw new ToolFailure("An editable family can be copied from an open project outside a transaction.");
            var family = new FilteredElementCollector(project).OfClass(typeof(Family)).Cast<Family>()
                .FirstOrDefault(f => f.Name == name);
            if (family == null || !family.IsEditable || family.IsInPlace)
                throw new ToolFailure("No editable, loadable family named " + name + " in " + project.Title + ".");
            return family;
        }

        private static RevitWritePlan PrepareCreateFamilyDocument(UIApplication app, JObject args)
        {
            var path = RequiredStr(args, "path");
            var template = Str(args, "template");
            var source = Str(args, "sourceFamily");
            if ((template == null) == (source == null))
                throw new ToolFailure("Pass exactly one of template or sourceFamily.");
            if (!string.Equals(Path.GetExtension(path), ".rfa", StringComparison.OrdinalIgnoreCase) || File.Exists(path))
                throw new ToolFailure("Choose a new .rfa output path.");
            string projectPath = null;
            string projectTitle = null;
            if (template != null)
            {
                if (!string.Equals(Path.GetExtension(template), ".rft", StringComparison.OrdinalIgnoreCase) || !File.Exists(template))
                    throw new ToolFailure("The source template must be an existing .rft file.");
            }
            else
            {
                var project = RequireDoc(app);
                LoadedFamily(project, source);
                projectPath = project.PathName;
                projectTitle = project.Title;
            }
            return Plan("Create Revit family", new[] { "Source: " + (template ?? projectTitle + " / " + source), "New file: " + path },
                new JObject
                {
                    ["path"] = path, ["template"] = template, ["sourceFamily"] = source,
                    ["projectPath"] = projectPath, ["projectTitle"] = projectTitle, ["activate"] = Bool(args, "activate", true),
                });
        }

        private static JObject ApplyCreateFamilyDocument(UIApplication app, JObject args)
        {
            var path = RequiredStr(args, "path");
            if (File.Exists(path)) throw new ToolFailure("The output file now exists: " + path);
            var template = Str(args, "template");
            Document family;
            if (template != null)
                family = app.Application.NewFamilyDocument(template);
            else
            {
                var project = RequireDoc(app);
                if (project.Title != (string)args["projectTitle"] || project.PathName != (string)args["projectPath"])
                    throw new ToolFailure("The source project changed after the plan was prepared.");
                family = project.EditFamily(LoadedFamily(project, RequiredStr(args, "sourceFamily")));
            }
            if (family == null) throw new ToolFailure("Revit could not create the family document.");
            var activate = false;
            string activationError = null;
            try
            {
                family.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = false, MaximumBackups = 1 });
            }
            catch
            {
                family.Close(false);
                throw;
            }
            var title = family.Title;
            if (Bool(args, "activate", true))
            {
                try
                {
                    if (!family.Close(false))
                        throw new ToolFailure("Revit could not close the background family before activation.");
                    activate = app.OpenAndActivateDocument(path) != null;
                }
                catch (Exception ex)
                {
                    activationError = ex.Message;
                }
            }
            return new JObject { ["created"] = true, ["path"] = path, ["title"] = title, ["active"] = activate, ["activationError"] = activationError };
        }

        private static RevitReadResult InspectFamilyDocument(UIApplication app, JObject args) =>
            RevitReadResult.FromJson(FamilyAuthoring.Inspect(FamilyDocument(app, Str(args, "document"))));

        private static RevitWritePlan PrepareEditFamilyDocument(UIApplication app, JObject args)
        {
            var doc = FamilyDocument(app, Str(args, "document"));
            if (doc.IsReadOnly) throw new ToolFailure("The family document is read-only.");
            var rows = FamilyAuthoring.ValidateOperations(doc, args);
            var lines = rows.Cast<JObject>().GroupBy(row => (string)row["op"])
                .Select(g => g.Key + ": " + g.Count()).Prepend("Family: " + (string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName))
                .Concat(rows.Cast<JObject>().Where(row => (string)row["op"] == "remove_elements" || (string)row["op"] == "remove_types")
                    .Select(row => (string)row["op"] + ": " + string.Join(", ", (JArray)(row["ids"] ?? row["names"] ?? new JArray()))));
            var payload = (JObject)args.DeepClone();
            payload["document"] = string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;
            return Plan("Edit family " + doc.Title, lines, payload);
        }

        private static JObject ApplyEditFamilyDocument(UIApplication app, JObject args)
        {
            var doc = FamilyDocument(app, RequiredStr(args, "document"));
            if (doc.IsReadOnly)
                throw new ToolFailure("The family document changed after the plan was prepared.");
            var result = InTransaction(doc, "Edit family", () => FamilyAuthoring.Apply(doc, args), out var warnings);
            result["applied"] = true;
            result["warnings"] = new JArray(warnings);
            return result;
        }
    }
}
