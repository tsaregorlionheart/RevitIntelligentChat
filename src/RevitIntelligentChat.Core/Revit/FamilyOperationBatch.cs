using System;
using System.Collections.Generic;
using NetIntelligentChat.Core.Tools;
using Newtonsoft.Json.Linq;

namespace RevitIntelligentChat.Core.Revit
{
    internal static class FamilyOperationBatch
    {
        private static readonly HashSet<string> Operations = new HashSet<string>(StringComparer.Ordinal)
        {
            "category", "remove_elements", "remove_types", "parameter", "formula", "type", "material", "extrusion", "duct_connector",
        };

        internal static JArray Validate(JObject args)
        {
            if (!(args?["operations"] is JArray rows) || rows.Count == 0 || rows.Count > 100)
                throw new ToolFailure("Pass 1–100 family editor operations.");
            for (var i = 0; i < rows.Count; i++)
            {
                if (!(rows[i] is JObject op) || op["op"]?.Type != JTokenType.String || !Operations.Contains((string)op["op"]))
                    throw new ToolFailure("Unknown family editor operation at index " + (i + 1) + ".");
            }
            return rows;
        }
    }
}