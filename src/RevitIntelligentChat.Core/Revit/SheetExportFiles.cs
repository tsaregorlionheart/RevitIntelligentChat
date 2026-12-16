using System;
using System.IO;
using System.Linq;

namespace RevitIntelligentChat.Core.Revit
{
    internal static class SheetExportFiles
    {
        public static string BaseName(string number, string title)
        {
            // Use Windows filename rules even when core tests run on another OS.
            const string forbidden = "<>:\"/\\|?*";
            var name = new string(((number ?? "").Trim() + " — " + (title ?? "").Trim())
                .Select(c => c < 32 || forbidden.IndexOf(c) >= 0 ? '_' : c).ToArray()).TrimEnd(' ', '.');
            if (name.Length > 180)
            {
                var length = char.IsHighSurrogate(name[179]) ? 179 : 180;
                name = name.Substring(0, length).TrimEnd(' ', '.');
            }
            var head = name.Split('.')[0].TrimEnd(' ');
            if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(head, StringComparer.OrdinalIgnoreCase)
                || (head.Length == 4 && (head.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || head.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "0123456789¹²³".Contains(head[3])))
                name = "_" + name;
            return name;
        }

        public static bool Occupied(string path) => File.Exists(path) || Directory.Exists(path);

        // Render into an empty folder beneath the approved destination. Only publish one
        // standalone file, using a move that cannot replace even a just-created target.
        public static void ExportOne(string destination, Func<string, bool> render)
        {
            if (Occupied(destination))
                throw new IOException("Destination already exists; it was not overwritten.");

            var stage = Path.Combine(Path.GetDirectoryName(destination), ".ric-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                if (!render(stage))
                    throw new IOException("Revit reported that the export failed.");

                var files = Directory.GetFiles(stage);
                var extension = Path.GetExtension(destination);
                var output = files.Where(f => string.Equals(Path.GetExtension(f), extension, StringComparison.OrdinalIgnoreCase)).ToArray();
                var dependencies = files.Except(output).Any(f =>
                    !string.Equals(Path.GetExtension(f), ".pcp", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Path.GetExtension(f), ".log", StringComparison.OrdinalIgnoreCase));
                if (output.Length != 1 || dependencies || Directory.GetDirectories(stage).Length != 0
                    || new FileInfo(output[0]).Length == 0)
                    throw new IOException("Revit did not produce exactly one non-empty, standalone " + extension.ToUpperInvariant() + " file.");
                File.Move(output[0], destination);
            }
            finally
            {
                try { Directory.Delete(stage, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
