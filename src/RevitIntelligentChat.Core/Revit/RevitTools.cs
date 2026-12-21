using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Data;
using NetIntelligentChat.Core.Host;
using NetIntelligentChat.Core.Mcp;
using NetIntelligentChat.Core.Tools;

namespace RevitIntelligentChat.Core.Revit
{
    /// <summary>
    /// Revit tools for the agent. The data model and operations live in <see cref="IRevitGateway"/>; this class handles argument parsing,
    /// groups, write confirmations, “read only” mode, dryRun and result sets.
    /// </summary>
    public sealed partial class RevitTools : IMcpToolProvider, IToolCatalog
    {
        public const string ReadOnlyRefusal = WriteModeSwitch.ReadOnlyRefusal;

        private static readonly TimeSpan DefaultConfirmTimeout = TimeSpan.FromMinutes(2);

        private readonly IRevitGateway _gateway;
        private readonly IConfirmationService _confirmations;
        private readonly WriteModeSwitch _mode;
        private readonly TimeSpan _confirmTimeout;
        private readonly Action<string, object> _log;
        private readonly Func<string, bool> _groupEnabled;
        private readonly Func<FolderPolicy> _filePolicy;
        private readonly IReadOnlyList<ToolEntry> _entries;
        private readonly IReadOnlyList<McpToolDefinition> _all;

        public RevitTools(IRevitGateway gateway, IConfirmationService confirmations, WriteModeSwitch mode,
            Action<string, object> log = null, TimeSpan? confirmTimeout = null, Func<string, bool> groupEnabled = null,
            Func<FolderPolicy> filePolicy = null)
        {
            _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
            _confirmations = confirmations ?? throw new ArgumentNullException(nameof(confirmations));
            _mode = mode ?? throw new ArgumentNullException(nameof(mode));
            _log = log;
            _confirmTimeout = confirmTimeout ?? DefaultConfirmTimeout;
            _groupEnabled = groupEnabled ?? (id => true);
            _filePolicy = filePolicy ?? (() => null);

            var entries = new List<ToolEntry>();
            entries.AddRange(ReadEntries());
            entries.AddRange(EditEntries());
            entries.AddRange(StairEntries());
            entries.AddRange(ParameterEntries());
            entries.AddRange(FamilyEntries());
            entries.AddRange(DocumentationEntries());
            entries.AddRange(AnalysisEntries());
            entries.AddRange(MepEntries());
            entries.AddRange(LinkEntries());
            entries.AddRange(DocumentEntries());
            entries.AddRange(ProjectEntries());
            _entries = entries;
            _all = entries.Select(e => e.Definition).ToList();
            foreach (var duplicate in _all.GroupBy(d => d.Name).Where(g => g.Count() > 1))
                throw new InvalidOperationException("Tool declared twice: " + duplicate.Key);
            _mode.Changed += (s, e) => ToolsChanged?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler ToolsChanged;

        // External clients can query this script's sets, without enabling the chat's file tools.
        internal ToolSet CreateScriptSetTools(DataSetStore store) =>
            DataSetTools.Create(store, null, _mode, _confirmations, _log);

        /// <summary>All tools, including those hidden in “read only” mode or by disabled groups. Used by documentation and tests.</summary>
        public IReadOnlyList<McpToolDefinition> AllTools => _all;

        /// <summary>Group of each tool: settings and tests use it to determine what is enabled.</summary>
        public string GroupOf(string toolName) => _entries.FirstOrDefault(e => e.Definition.Name == toolName)?.Group;

        public IReadOnlyList<McpToolDefinition> ListTools() =>
            _entries.Where(e => _groupEnabled(e.Group) && (e.Definition.ReadOnly || _mode.Mode == WriteMode.ReadWrite))
                .Select(e => e.Definition).ToList();

        public async Task<McpToolResult> CallAsync(string name, JObject arguments, CancellationToken cancellation)
        {
            var entry = _entries.FirstOrDefault(e => e.Definition.Name == name);
            if (entry == null)
                return McpToolResult.Error("Unknown tool: " + name);
            if (!_groupEnabled(entry.Group))
                return McpToolResult.Error("The tool group “" + RevitToolGroups.TitleOf(entry.Group) + "” is disabled in the chat settings (the “Access” tab). Tell the user about this.");
            if (!entry.Definition.ReadOnly && _mode.Mode == WriteMode.ReadOnly)
            {
                _log?.Invoke("write-refused", new { tool = name, reason = "read-only" });
                return McpToolResult.Error(ReadOnlyRefusal);
            }

            try
            {
                return await entry.Handler(arguments ?? new JObject(), cancellation).ConfigureAwait(false);
            }
            catch (RevitToolException ex)
            {
                LogToolError(name, ex.Code ?? "refused", ex.Message);
                return McpToolResult.Error(ex.Message);
            }
            catch (ToolFailure ex)
            {
                LogToolError(name, ex.Declined ? "declined" : "tool-failure", ex.Message);
                return ex.Declined ? McpToolResult.Refused(ex.Message) : McpToolResult.Error(ex.Message);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && LogToolError(name, ex.GetType().Name, ex.Message))
            {
                throw;
            }
        }

        private const int LoggedErrorChars = 200;

        private bool LogToolError(string tool, string code, string message)
        {
            var text = (message ?? "").Replace("\r", " ").Replace("\n", " ");
            _log?.Invoke("tool-error", new { tool, code, message = text.Length > LoggedErrorChars ? text.Substring(0, LoggedErrorChars) + "…" : text });
            return false;
        }

        private sealed class ToolEntry
        {
            public McpToolDefinition Definition;
            public string Group;
            public Func<JObject, CancellationToken, Task<McpToolResult>> Handler;
        }

        private static ToolEntry ReadTool(string group, string name, string description, JObject schema, Func<JObject, CancellationToken, Task<McpToolResult>> handler) =>
            new ToolEntry { Group = group, Definition = new McpToolDefinition(name, description, schema, true), Handler = handler };

        private static ToolEntry WriteTool(string group, string name, string description, JObject schema, Func<JObject, CancellationToken, Task<McpToolResult>> handler) =>
            new ToolEntry { Group = group, Definition = new McpToolDefinition(name, description, schema, false), Handler = handler };

        /// <summary>A tool that only reads from the gateway and returns the result as is (table → set, JSON or image).</summary>
        private ToolEntry GatewayRead(string group, string name, string description, JObject schema) =>
            ReadTool(group, name, description, schema, (args, ct) => ReadFromGateway(name, args, ct));

        /// <summary>A write tool with no argument preparation of its own: dryRun from arguments, plan and apply.</summary>
        private ToolEntry GatewayWrite(string group, string name, string description, JObject schema) =>
            WriteTool(group, name, description, schema, (args, ct) => WriteAsync(name, args, ct, ToolArgs.Bool(args, "dryRun")));

        private async Task<McpToolResult> ReadFromGateway(string tool, JObject args, CancellationToken ct)
        {
            var result = await _gateway.ReadAsync(tool, args, ct).ConfigureAwait(false);
            return RenderRead(result);
        }

        private static McpToolResult RenderRead(RevitReadResult result)
        {
            if (result == null)
                return McpToolResult.Ok(new JObject());
            if (result.Table != null)
            {
                var table = result.Table;
                var answer = DataSetPublisher.Publish(table.Columns, table.Rows, table.Title, table.PreviewRows, table.Note, table.Truncated);
                if (result.Extra != null)
                {
                    foreach (var prop in result.Extra.Properties())
                        answer[prop.Name] = prop.Value;
                }
                if (result.Images != null && result.Images.Count > 0)
                    return McpToolResult.OkWithImages(answer.ToString(Newtonsoft.Json.Formatting.None), ToToolImages(result.Images));
                return McpToolResult.Ok(answer);
            }
            if (result.Images != null && result.Images.Count > 0)
            {
                var payload = result.Json == null ? "{}" :
                    result.Json.Type == JTokenType.String ? (string)result.Json :
                    result.Json.Type == JTokenType.Null ? "{}" : result.Json.ToString(Newtonsoft.Json.Formatting.None);
                return McpToolResult.OkWithImages(payload, ToToolImages(result.Images));
            }
            if (result.Json == null || result.Json.Type == JTokenType.Null)
                return McpToolResult.Ok(new JObject());
            if (result.Json.Type == JTokenType.String)
                return McpToolResult.Ok((string)result.Json);
            return McpToolResult.Ok(result.Json);
        }

        private static IEnumerable<ToolImage> ToToolImages(IList<RevitImage> images) =>
            images.Select(i => new ToolImage(i.MimeType, i.Data, i.Caption)).ToList();

        /// <summary>Tools whose confirmation card cannot be bypassed by “No confirmations” mode: deletion, cleanup, destructive rebuilds, saving, opening/closing, synchronization, export and file writes.</summary>
        private static readonly HashSet<string> AlwaysConfirmed = new HashSet<string>(StringComparer.Ordinal)
        {
            "delete_elements", "delete_cad_imports", "purge_unused", "delete_schedule",
            "save_document", "save_document_as", "open_document", "close_document", "sync_with_central", "export_document", "create_family_document", "edit_family_document",
            "create_project", "create_family", "create_title_block", "export_families", "fix_legacy_takeoff_fittings", "manage_project_parameters",
            "rebuild_piping_systems", "rebuild_curtain_grids", "rebuild_roof_curtain_grids", "recreate_group_type_definitions", "repair_rooms",
            "manage_curtain_mullions", "manage_view_templates", "manage_color_fill_schemes",
            "manage_project_location", "manage_stairs_types", "manage_phases",
            "manage_patterns", "manage_graphics_styles", "set_project_units", "manage_appearance_assets",
            "manage_family_types",
        };

        public static bool AlwaysAsksConfirmation(string tool) => AlwaysConfirmed.Contains(tool);

        public static string ConfirmationLabel(ConfirmationDecision decision, bool withoutCard) =>
            decision == ConfirmationDecision.Approved && withoutCard ? "AutoApproved" : decision.ToString();

        private async Task<McpToolResult> WriteAsync(string tool, JObject args, CancellationToken ct, bool dryRun)
        {
            args = ExpandWriteArguments(tool, args ?? new JObject(), ct);
            var plan = await _gateway.PrepareWriteAsync(tool, args, ct).ConfigureAwait(false);
            if (plan == null)
                throw new RevitToolException("The tool did not return a change plan.", "no-plan");
            if (dryRun)
            {
                return McpToolResult.Ok(new JObject
                {
                    ["dryRun"] = true,
                    ["title"] = plan.Title,
                    ["willChange"] = new JArray(plan.Lines ?? new string[0]),
                    ["nothingToDo"] = plan.NothingToDo != null,
                    ["hint"] = "Nothing has been changed. Repeat the call without dryRun to show the confirmation card and apply the change.",
                });
            }
            if (plan.NothingToDo != null)
            {
                return McpToolResult.Ok(new JObject
                {
                    ["applied"] = false,
                    ["nothingToDo"] = true,
                    ["message"] = plan.NothingToDo,
                });
            }

            var request = new ConfirmationRequest { Title = plan.Title, Lines = plan.Lines };
            var always = AlwaysConfirmed.Contains(tool);
            var withoutCard = !always && _mode.AutoApprove;
            var decision = always
                ? await _confirmations.RequestAsync(request, _confirmTimeout, ct).ConfigureAwait(false)
                : await _mode.ConfirmWriteAsync(_confirmations, request, _confirmTimeout, ct, _log, tool).ConfigureAwait(false);
            _log?.Invoke("confirmation", new { tool, decision = ConfirmationLabel(decision, withoutCard) });

            switch (decision)
            {
                case ConfirmationDecision.Rejected:
                    return McpToolResult.Refused("The user rejected the change in Revit. Do not repeat the request without a new user request.");
                case ConfirmationDecision.TimedOut:
                    return McpToolResult.Refused("The user did not answer the confirmation request within " + _confirmTimeout.TotalMinutes.ToString("0.#") + " min. The change was not applied.");
                case ConfirmationDecision.Cancelled:
                    return McpToolResult.Refused("The confirmation was cancelled (the chat was stopped or Revit is closing). The change was not applied.");
            }

            if (_mode.Mode == WriteMode.ReadOnly)
                return McpToolResult.Error(ReadOnlyRefusal + " The change was not applied.");

            var outcome = await _gateway.ApplyWriteAsync(tool, plan, ct).ConfigureAwait(false);
            return McpToolResult.Ok(outcome ?? new JObject());
        }

        /// <summary>
        /// Expands result set references: set="s1" into elementIds (for batch tools) or into items (for set_parameters).
        /// Sets live in the current conversation (DataSetScope), so expansion happens here rather than in the Revit gateway.
        /// </summary>
        private static JObject ExpandWriteArguments(string tool, JObject args, CancellationToken ct)
        {
            var setToken = args["set"];
            if (setToken == null || setToken.Type == JTokenType.Null)
                return args;
            var setId = (string)setToken;
            if (string.IsNullOrWhiteSpace(setId))
                return args;
            var store = DataSetScope.Current;
            if (store == null)
                throw new ToolFailure("No active result set store. Pass the elements as an elementIds or items list.");
            var set = store.Get(setId);
            var copy = (JObject)args.DeepClone();
            copy.Remove("set");

            if (string.Equals(tool, "set_parameters", StringComparison.Ordinal))
            {
                var idCol = FindColumn(set, "elementId", "id");
                if (idCol < 0)
                    throw new ToolFailure("Set " + set.Id + " has no elementId (or id) column. Columns: " + string.Join(", ", set.Columns) + ".");
                var parameterCol = FindColumn(set, "parameter", "parameterName");
                var valueCol = FindColumn(set, "value");
                var clearCol = FindColumn(set, "clear");
                var fixedParameter = copy["parameter"] == null || copy["parameter"].Type == JTokenType.Null ? null : (string)copy["parameter"];
                if (fixedParameter == null && parameterCol < 0)
                    throw new ToolFailure("Set " + set.Id + " has no parameter column, and no parameter was specified in the parameter argument. Columns: " + string.Join(", ", set.Columns) + ".");
                if (valueCol < 0 && clearCol < 0 && fixedParameter == null)
                    throw new ToolFailure("Set " + set.Id + " has no value column. Columns: " + string.Join(", ", set.Columns) + ".");
                var items = copy["items"] as JArray;
                if (items == null || items.Type != JTokenType.Array)
                {
                    items = new JArray();
                    copy["items"] = items;
                }
                var projection = new List<string>();
                int Project(int index)
                {
                    if (index < 0) return -1;
                    projection.Add(set.Columns[index]);
                    return projection.Count - 1;
                }
                idCol = Project(idCol);
                parameterCol = fixedParameter == null ? Project(parameterCol) : -1;
                valueCol = Project(valueCol);
                clearCol = Project(clearCol);
                foreach (var row in ReadWriteRows(set, projection.ToArray(), ct))
                {
                    if (row == null || row.Length == 0)
                        continue;
                    var idText = Cells.Text(row[idCol]).Trim();
                    if (idText.Length == 0)
                        continue;
                    long id;
                    if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                        throw new ToolFailure("In set " + set.Id + " the elementId value “" + idText + "” is not a number.");
                    var parameter = fixedParameter ?? (parameterCol >= 0 ? Cells.Text(row[parameterCol]).Trim() : "");
                    var item = new JObject { ["elementId"] = id };
                    if (!string.IsNullOrEmpty(parameter))
                        item["parameter"] = parameter;
                    if (valueCol >= 0)
                        item["value"] = Cells.Text(row[valueCol]);
                    if (clearCol >= 0 && Cells.Text(row[clearCol]).Trim().Length > 0)
                    {
                        bool clear;
                        if (bool.TryParse(Cells.Text(row[clearCol]).Trim(), out clear))
                            item["clear"] = clear;
                    }
                    items.Add(item);
                }
                return copy;
            }

            var elementCol = FindColumn(set, "elementId", "id");
            if (elementCol < 0)
                throw new ToolFailure("Set " + set.Id + " has no elementId (or id) column. Columns: " + string.Join(", ", set.Columns) + ".");
            var ids = copy["elementIds"] as JArray;
            if (ids == null || ids.Type != JTokenType.Array)
            {
                ids = new JArray();
                copy["elementIds"] = ids;
            }
            var seen = new HashSet<long>(ParseIds(ids));
            foreach (var row in ReadWriteRows(set, new[] { set.Columns[elementCol] }, ct))
            {
                if (row == null || row.Length == 0)
                    continue;
                var idText = Cells.Text(row[0]).Trim();
                if (idText.Length == 0)
                    continue;
                long id;
                if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                    throw new ToolFailure("In set " + set.Id + " the elementId value “" + idText + "” is not a number.");
                if (seen.Add(id))
                    ids.Add(id);
            }
            return copy;
        }

        private static IEnumerable<object[]> ReadWriteRows(DataSet set, string[] columns, CancellationToken ct)
        {
            const int pageSize = NetIntelligentChat.Parquet.ParquetTable.GroupSize;
            for (var offset = 0; offset < set.RowCount; offset += pageSize)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var row in set.ReadPage(offset, pageSize, columns))
                    yield return row;
            }
        }

        private static int FindColumn(DataSet set, params string[] names)
        {
            foreach (var name in names)
            {
                var index = set.TryColumnIndex(name);
                if (index >= 0)
                    return index;
            }
            return -1;
        }

        private static IEnumerable<long> ParseIds(JArray array)
        {
            if (array == null)
                yield break;
            foreach (var token in array)
            {
                long id;
                if (token.Type == JTokenType.Integer)
                    yield return (long)token;
                else if (long.TryParse((string)token, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                    yield return id;
            }
        }

        // ---- file access (shared by tools that read and write files) ----

        private FolderPolicy RequireFiles() =>
            _filePolicy() ?? throw new ToolFailure("Working with computer files is disabled in the chat settings. Enable “Allow the agent to work with files on this computer” (the “Access” tab, “Files” section) and specify a folder.");

        private async Task<string> AuthorizeReadFileAsync(string path, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ToolFailure("File path (path) is not specified.");
            var policy = RequireFiles();
            return await policy.AuthorizeAsync(path, false, ct).ConfigureAwait(false);
        }

        private async Task<string> AuthorizeWriteFileAsync(string path, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ToolFailure("File path (path) is not specified.");
            var policy = RequireFiles();
            return await policy.AuthorizeAsync(path, true, ct).ConfigureAwait(false);
        }

        private async Task<string> AuthorizeWriteFolderAsync(string folder, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(folder))
                throw new ToolFailure("Folder (folder) is not specified.");
            var policy = RequireFiles();
            return await policy.AuthorizeAsync(folder, true, ct, pathIsFolder: true).ConfigureAwait(false);
        }
    }
}

