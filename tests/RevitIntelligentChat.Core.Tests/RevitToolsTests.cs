using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NetIntelligentChat.Core.Data;
using NetIntelligentChat.Core.Host;
using NetIntelligentChat.Core.Localization;
using NetIntelligentChat.Core.Mcp;
using NetIntelligentChat.Core.Settings;
using NetIntelligentChat.Core.Tools;
using RevitIntelligentChat.Core.Revit;
using Xunit;

namespace RevitIntelligentChat.Core.Tests
{
    public sealed class RevitToolsTests
    {
        private sealed class FakeGateway : IRevitGateway
        {
            public readonly List<string> ReadCalls = new List<string>();
            public readonly List<string> PrepareCalls = new List<string>();
            public readonly List<string> ApplyCalls = new List<string>();
            public readonly List<JObject> PrepareArguments = new List<JObject>();
            public Func<string, JObject, RevitReadResult> OnRead;
            public Func<string, JObject, RevitWritePlan> OnPrepare;
            public Func<string, RevitWritePlan, JObject> OnApply { get; set; }

            public Task<RevitReadResult> ReadAsync(string tool, JObject arguments, CancellationToken cancellation)
            {
                ReadCalls.Add(tool);
                var result = OnRead != null ? OnRead(tool, arguments) : RevitReadResult.FromJson(new JObject { ["tool"] = tool });
                return Task.FromResult(result ?? RevitReadResult.FromJson(new JObject()));
            }

            public Task<RevitWritePlan> PrepareWriteAsync(string tool, JObject arguments, CancellationToken cancellation)
            {
                PrepareCalls.Add(tool);
                PrepareArguments.Add((JObject)arguments.DeepClone());
                var plan = OnPrepare != null
                    ? OnPrepare(tool, arguments)
                    : new RevitWritePlan { Title = "Change: " + tool, Lines = new[] { "Line 1", "Line 2" }, Payload = new JObject { ["tool"] = tool } };
                return Task.FromResult(plan);
            }

            public Task<JObject> ApplyWriteAsync(string tool, RevitWritePlan plan, CancellationToken cancellation)
            {
                ApplyCalls.Add(tool);
                var result = OnApply != null ? OnApply(tool, plan) : new JObject { ["applied"] = true, ["tool"] = tool };
                return Task.FromResult(result ?? new JObject());
            }
        }

        private sealed class FakeConfirmations : IConfirmationService
        {
            public readonly List<ConfirmationRequest> Requests = new List<ConfirmationRequest>();
            public ConfirmationDecision Decision = ConfirmationDecision.Approved;

            public Task<ConfirmationDecision> RequestAsync(ConfirmationRequest request, TimeSpan timeout, CancellationToken cancellation)
            {
                Requests.Add(request);
                return Task.FromResult(Decision);
            }
        }

        private static (RevitTools Tools, FakeGateway Gateway, FakeConfirmations Confirmations, WriteModeSwitch Mode) Create(
            WriteMode initial = WriteMode.ReadWrite, Func<string, bool> groupEnabled = null, Func<FolderPolicy> filePolicy = null)
        {
            var gateway = new FakeGateway();
            var confirmations = new FakeConfirmations();
            var mode = new WriteModeSwitch(initial);
            var tools = new RevitTools(gateway, confirmations, mode, null, TimeSpan.FromSeconds(30), groupEnabled, filePolicy);
            return (tools, gateway, confirmations, mode);
        }

        private static JObject Parse(string json) => JObject.Parse(json);

        [Fact]
        public void Catalog_IsLargeUniqueAndConsistent()
        {
            var (tools, _, _, _) = Create();
            Assert.True(tools.AllTools.Count >= 100, "Expected at least 100 tools, got " + tools.AllTools.Count);
            Assert.Equal(tools.AllTools.Count, tools.AllTools.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count());
            var groups = new HashSet<string>(RevitToolGroups.Declared.Select(g => g.Id));
            foreach (var tool in tools.AllTools)
            {
                Assert.False(string.IsNullOrWhiteSpace(tool.Description), tool.Name);
                Assert.NotNull(tool.InputSchema);
                Assert.Equal("object", (string)tool.InputSchema["type"]);
                Assert.NotNull(tool.InputSchema["properties"]);
                var group = tools.GroupOf(tool.Name);
                Assert.Contains(group, groups);
            }
            Assert.Contains(tools.AllTools, t => t.Name == "query_elements" && t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "set_parameters" && !t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "capture_view" && t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "select_elements" && t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "get_material_layers" && t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "inspect_view_graphics" && t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "copy_view_filters" && !t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "isolate_elements" && !t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "create_room_elevations" && !t.ReadOnly);
            Assert.Contains(tools.AllTools, t => t.Name == "get_family_definition" && t.ReadOnly);
        }

        [Fact]
        public void Catalog_DescriptionsGuideFidelityAndVerification()
        {
            var (tools, _, _, _) = Create();
            var byName = tools.AllTools.ToDictionary(t => t.Name);
            Assert.Contains("explicitly", byName["create_view"].Description);
            Assert.Contains("analyze_sheet_layout", byName["place_views_on_sheet"].Description);
            Assert.Contains("analyze_sheet_layout", byName["place_schedules_on_sheet"].Description);
            Assert.Contains("itemized", byName["create_schedule"].Description);
            Assert.Contains("hidden fields", byName["create_schedule"].Description);
            Assert.Contains("materialClass", byName["create_material"].Description);
            Assert.Contains("explicit tags array", byName["tag_elements"].Description);
            Assert.Contains("definition/definitionPath", byName["create_family"].Description);
            Assert.Contains("fix all overlaps", byName["analyze_sheet_layout"].Description);
            Assert.Contains("never use it to hide modeling errors", byName["manage_warnings"].Description);
            Assert.Contains("reference mode", byName["create_dimensions"].Description);
            Assert.Contains("verify actual risers/treads/landings", byName["create_stairs"].Description);
        }

        [Fact]
        public async Task Catalog_CodeModeGatewayExposesSearchAndExecuteOverRevitTools()
        {
            Assert.True(RevitProfile.Create().ProvidesExternalCodeMode);
            var (tools, _, _, _) = Create();
            var codeMode = new RevitCodeModeToolProvider(tools);
            Assert.Equal(new[] { "search", "execute" }, codeMode.ListTools().Select(t => t.Name).ToArray());

            var search = await codeMode.CallAsync("search", new JObject { ["code"] = "async () => search('levels')" }, CancellationToken.None);
            Assert.False(search.IsError, search.Text);
            Assert.Contains("list_levels", search.Text);

            var executed = await codeMode.CallAsync("execute", new JObject
            {
                ["code"] = "async () => { await sleep(5); const r = await waitFor(() => tools.get_model_info({})); return r.tool; }",
            }, CancellationToken.None);
            Assert.False(executed.IsError, executed.Text);
            Assert.Contains("get_model_info", executed.Text);
            Assert.Contains("Code Mode is active", ((IPromptNoteSource)codeMode).PromptNotes());
        }

        [Fact]
        public async Task CodeMode_PreservesLargeStructuredResultsAndWideIdentifiers()
        {
            const long wideId = 9007199254740993;
            var (tools, gateway, _, _) = Create();
            gateway.OnRead = (name, args) => RevitReadResult.FromJson(new JObject
            {
                ["rows"] = new JArray(new JObject { ["elementId"] = wideId, ["text"] = new string('x', 260000) }),
                ["smallId"] = 42,
            });
            var codeMode = new RevitCodeModeToolProvider(tools);
            var result = await codeMode.CallAsync("execute", new JObject
            {
                ["code"] = "async () => { const r = await tools.get_model_info({}); " +
                    "await tools.delete_elements({elementIds: [r.rows[0].elementId], dryRun: true}); " +
                    "return {length: r.rows[0].text.length, kind: typeof r.rows[0].elementId, smallId: r.smallId}; }",
            }, CancellationToken.None);

            Assert.False(result.IsError, result.Text);
            Assert.Equal(260000, (int)Parse(result.Text)["length"]);
            Assert.Equal("string", (string)Parse(result.Text)["kind"]);
            Assert.Equal(42, (int)Parse(result.Text)["smallId"]);
            Assert.Equal(wideId, (long)Assert.Single(gateway.PrepareArguments)["elementIds"][0]);
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]
        public async Task CodeMode_OversizedValuesReturnExplicitErrors()
        {
            var (tools, gateway, _, _) = Create();
            gateway.OnRead = (name, args) => RevitReadResult.FromJson(new JObject { ["text"] = new string('x', 260) });
            var codeMode = new RevitCodeModeToolProvider(tools, new CodeModeOptions
            {
                MaxToolResultChars = 250,
                MaxResultChars = 120,
            });
            var upstream = await codeMode.CallAsync("execute", new JObject
            {
                ["code"] = "async () => (await tools.get_model_info({})).text",
            }, CancellationToken.None);
            var final = await codeMode.CallAsync("execute", new JObject
            {
                ["code"] = "async () => ({text: 'x'.repeat(130)})",
            }, CancellationToken.None);

            Assert.True(upstream.IsError);
            Assert.Contains("get_model_info exceeds 250 characters", upstream.Text);
            Assert.True(final.IsError);
            Assert.Contains("JSON result exceeds 120 characters", final.Text);
        }

        [Fact]
        public async Task ExternalCodeMode_QueriesParquetAndDiscardsSetsAfterEachScript()
        {
            var (tools, gateway, _, _) = Create();
            const long first = 9007199254740993L;
            var label = new string('x', 260);
            gateway.OnRead = (_, _) => RevitReadResult.FromTable(new RevitTable("Elements",
                new[] { "id", "label" }, Enumerable.Range(0, 1025)
                    .Select(i => new object[] { first + i, label }).ToList()));
            var external = new RevitCodeModeToolProvider(tools);
            var result = await external.CallAsync("execute", new JObject
            {
                ["code"] = "const q = await tools.query_elements({});" +
                    "const p = await tools.set_view({set:q.set,offset:1023,limit:2,columns:['id']});" +
                    "const g = await tools.set_transform({set:q.set,steps:[{group:{by:[],aggs:[{op:'max',field:'id',as:'last'}]}}]});" +
                    "await tools.delete_elements({elementIds:[p.items[1].id],dryRun:true});" +
                    "return {first:q.rows[0][0],label:q.items[0].label,next:q.nextOffset,end:p.nextOffset,last:g.items[0].last};",
            }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            var json = Parse(result.Text);
            Assert.Equal("9007199254740993", (string)json["first"]);
            Assert.Equal(label, (string)json["label"]);
            Assert.Equal(25, (int)json["next"]);
            Assert.Equal(JTokenType.Null, json["end"].Type);
            Assert.Equal("9007199254742017", (string)json["last"]);
            Assert.Equal(first + 1024, (long)Assert.Single(gateway.PrepareArguments)["elementIds"][0]);
            Assert.Empty(gateway.ApplyCalls);
            var expired = await external.CallAsync("execute", new JObject
            {
                ["code"] = "return await tools.set_view({set:'s1'});",
            }, CancellationToken.None);
            Assert.True(expired.IsError);
            Assert.Contains("not found", expired.Text);
            Assert.Null(DataSetScope.Current);
        }

        [Fact]
        public async Task BuiltInCodeMode_WrapsTheConversationOnceAndKeepsItsSets()
        {
            var (tools, gateway, confirmations, mode) = Create();
            gateway.OnRead = (_, _) => RevitReadResult.FromTable(new RevitTable("Model", new[] { "id" },
                new List<object[]> { new object[] { 9007199254740993L } }));
            var store = new DataSetStore();
            var providers = new List<IMcpToolProvider>
            {
                new RevitCodeModeToolProvider(tools),
                DataSetTools.Create(store, null, mode, confirmations, null),
            };
            new RevitCodeModeModule().ContributeTools(new ToolModuleContext { Providers = providers, DataSets = store });
            Assert.NotNull(store.PageFactory);
            using var session = new CompositeToolProvider(providers, dataSets: store).UseCodeMode(RevitCodeModeToolProvider.Options());
            await session.InitializeAsync(CancellationToken.None);
            Assert.Equal(new[] { "search", "execute" }, session.ListTools().Select(t => t.Name));
            var found = await session.CallAsync("search", new JObject
            {
                ["code"] = "describe(['query_elements','set_transform']).map(t=>t.name)",
            }, CancellationToken.None);
            Assert.False(found.IsError, found.Text);
            Assert.Equal(new[] { "query_elements", "set_transform" }, JArray.Parse(found.Text).Values<string>());
            var first = await session.CallAsync("execute", new JObject
            {
                ["code"] = "return (await tools.query_elements({})).set;",
            }, CancellationToken.None);
            Assert.Equal("s1", first.Text);
            var page = await session.CallAsync("execute", new JObject
            {
                ["code"] = "return (await tools.set_view({set:'s1'})).items[0];",
            }, CancellationToken.None);
            Assert.False(page.IsError, page.Text);
            Assert.Equal(JTokenType.String, Parse(page.Text)["id"].Type);
            Assert.Equal("9007199254740993", (string)Parse(page.Text)["id"]);
            Assert.Equal(9007199254740993L, store.Get("s1").ReadPage(0, 1)[0][0]);
        }

        [Fact]
        public async Task ExternalCodeMode_RespectsReadOnlyAndDoesNotExposeFileModules()
        {
            var (tools, gateway, _, mode) = Create(WriteMode.ReadOnly);
            var external = new RevitCodeModeToolProvider(tools);
            Assert.All(external.ListTools(), t => Assert.True(t.ReadOnly));
            var result = await external.CallAsync("execute", new JObject
            {
                ["code"] = "return [typeof tools.set_view,typeof tools.set_export,typeof tools.set_load,typeof tools.delete_elements];",
            }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            Assert.Equal(new[] { "function", "undefined", "undefined", "undefined" }, JArray.Parse(result.Text).Values<string>());
            Assert.Empty(gateway.PrepareCalls);
            mode.Set(WriteMode.ReadWrite);
            Assert.False(external.ListTools().Single(t => t.Name == "execute").ReadOnly);
        }

        [Fact]
        public void Parquet_UsesCompleteGroupsAndKeepsAmbiguousHeadingsPositional()
        {
            var rows = Enumerable.Range(0, 1024).Select(i => new object[] { (long)i, i % 2 == 0 ? "a" : null }).ToList();
            var cols = new[] { "id", "name" };
            Assert.Null(RevitParquetPages.Create(cols, rows.Take(1023).ToList()));
            Assert.Null(RevitParquetPages.Create(new[] { "name", "Name" }, rows));
            Assert.Null(RevitParquetPages.Create(new[] { "name", "" }, rows));
            var pages = RevitParquetPages.Create(cols, rows);
            Assert.Equal(new object[] { null, 1023L }, Assert.Single(pages.Read(1023, 2, new[] { "name", "id" })));
            Assert.Equal(1024, Assert.IsAssignableFrom<IDataSetScan>(pages).Scan(new[] { "id" }).Count());
            Assert.Equal(-1, Cells.Compare(9007199254740992L, "9007199254740993"));
            Assert.Equal(1, Cells.Compare(long.MaxValue, long.MaxValue - 1));
            Assert.True(Cells.Compare("1.5", 2L) < 0);
        }

        [Fact]
        public async Task CodeMode_ExactIdFilterCannotAddANeighborToTheWritePlan()
        {
            var (tools, gateway, _, _) = Create();
            gateway.OnRead = (_, _) => RevitReadResult.FromTable(new RevitTable("Elements", new[] { "id" },
                Enumerable.Range(0, 1024).Select(i => new object[] { 9007199254740992L + i }).ToList()));
            var external = new RevitCodeModeToolProvider(tools);
            var result = await external.CallAsync("execute", new JObject
            {
                ["code"] = "const q = await tools.query_elements({});" +
                    "const filtered = await tools.set_transform({set:q.set,steps:[{where:[{column:'id',op:'eq',value:q.items[1].id}]}]});" +
                    "return await tools.delete_elements({set:filtered.set,dryRun:true});",
            }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            var ids = (JArray)Assert.Single(gateway.PrepareArguments)["elementIds"];
            Assert.Equal(9007199254740993L, (long)Assert.Single(ids));
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]
        public async Task SetWrites_ReadProjectedPagesAcrossGroupBoundary()
        {
            var (tools, gateway, _, _) = Create();
            var store = new DataSetStore { PageFactory = RevitParquetPages.Create };
            var rows = Enumerable.Range(0, 1025).Select(i => new object[] { "unused", "L" + i, 9007199254740993L + i, "Mark", false });
            var set = store.Add(new[] { "extra", "value", "id", "parameter", "clear" }, rows, "Values", out _);
            using (DataSetScope.Enter(store))
            {
                foreach (var name in new[] { "set_parameters", "delete_elements" })
                {
                    var result = await tools.CallAsync(name, new JObject { ["set"] = set.Id, ["dryRun"] = true }, CancellationToken.None);
                    Assert.False(result.IsError, result.Text);
                }
            }
            var items = (JArray)gateway.PrepareArguments[0]["items"];
            Assert.Equal(1025, items.Count);
            Assert.Equal("Mark", (string)items.Last["parameter"]);
            Assert.Equal("L1024", (string)items.Last["value"]);
            Assert.False((bool)items.Last["clear"]);
            Assert.Equal(9007199254742017L, (long)items.Last["elementId"]);
            Assert.Equal(9007199254742017L, (long)gateway.PrepareArguments[1]["elementIds"].Last);
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]
        public async Task CodeMode_PreservesADeclinedWriteWithoutApplyingIt()
        {
            var (tools, gateway, confirmations, mode) = Create();
            confirmations.Decision = ConfirmationDecision.Rejected;
            var codeMode = new RevitCodeModeToolProvider(tools);
            var arguments = new JObject { ["code"] = "async () => tools.delete_elements({elementIds: [123]})" };
            var declined = await codeMode.CallAsync("execute", arguments, CancellationToken.None);
            Assert.True(declined.IsDeclined, declined.Text);
            Assert.Contains("user rejected", declined.Text);
            Assert.Single(confirmations.Requests);
            Assert.Empty(gateway.ApplyCalls);

            mode.Set(WriteMode.ReadOnly);
            Assert.True(codeMode.ListTools().Single(t => t.Name == "execute").ReadOnly);
            var blocked = await codeMode.CallAsync("execute", arguments, CancellationToken.None);
            Assert.True(blocked.IsError);
            Assert.False(blocked.IsDeclined);
            Assert.Single(gateway.PrepareCalls);
        }

        [Fact]
        public void Catalog_IncludesProjectFamilyAndSheetToolsWithOptions()
        {
            var (tools, _, _, _) = Create();
            Assert.True(tools.AllTools.Count >= 155, "Expected at least 155 tools, got " + tools.AllTools.Count);
            var byName = tools.AllTools.ToDictionary(t => t.Name);
            foreach (var name in new[] { "create_project", "set_project_info", "create_family", "place_schedules_on_sheet", "create_dimensions", "set_view_properties", "modify_schedule", "create_family_instances", "orient_family_instances", "mirror_family_instances", "expose_family_parameters", "close_document", "load_family", "set_mep_routing", "manage_mep_routing", "manage_mep_system_types", "manage_pipe_segments", "create_pipe_insulations", "connect_mep_by_proximity", "manage_mep_connections", "bridge_mep_connectors", "recreate_mep_takeoffs", "manage_flex_pipe_types", "align_mep_geometry", "fix_legacy_takeoff_fittings", "rebuild_piping_systems", "assign_piping_system_members", "assign_piping_system_networks", "manage_assemblies", "recreate_group_type_definitions", "export_families", "manage_warnings", "manage_project_parameters", "manage_host_types", "rebuild_curtain_grids", "rebuild_roof_curtain_grids", "create_stairs", "create_railings", "configure_railing_type", "create_stairs_paths", "create_line_styles", "create_filled_region_types", "set_wall_joins" })
                Assert.False(byName[name].ReadOnly, name);
            Assert.True(byName["get_mep_routing"].ReadOnly);
            Assert.True(byName["get_mep_system_types"].ReadOnly);
            Assert.True(byName["get_project_parameters"].ReadOnly);
            Assert.False(byName["orient_family_instances"].ReadOnly);
            Assert.Equal(RevitToolGroups.Documents, tools.GroupOf("create_project"));
            Assert.Equal(RevitToolGroups.Documents, tools.GroupOf("set_project_info"));
            Assert.Equal(RevitToolGroups.Families, tools.GroupOf("create_family"));
            Assert.Equal(RevitToolGroups.Documentation, tools.GroupOf("place_schedules_on_sheet"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("create_roofs"));
            Assert.False(byName["create_roofs"].ReadOnly);

            Func<string, string[]> props = name => ((JObject)byName[name].InputSchema["properties"]).Properties().Select(p => p.Name).ToArray();
            Func<string, string, string[]> itemProps = (name, arrayName) =>
                ((JObject)((JObject)((JObject)((JObject)byName[name].InputSchema["properties"])[arrayName])["items"])["properties"]).Properties().Select(p => p.Name).ToArray();
            Assert.Contains("basisZ", itemProps("create_family_instances", "instances"));
            Assert.Contains("basisZ", itemProps("orient_family_instances", "items"));
            Assert.Contains("edgeSlopes", itemProps("create_roofs", "roofs"));
            Assert.Contains("rotationDeg", itemProps("orient_family_instances", "items"));
            Assert.Contains("raw", itemProps("set_parameters", "items"));
            Assert.Contains("skipPipeToPipe", props("connect_mep_by_proximity"));
            Assert.Contains("pairs", props("manage_mep_connections"));
            Assert.Contains("connectorId", itemProps("manage_mep_connections", "pairs"));
            Assert.Contains("otherConnectorId", itemProps("manage_mep_connections", "pairs"));
            Assert.Contains("pipeId", itemProps("bridge_mep_connectors", "items"));
            Assert.Contains("startConnectorId", itemProps("bridge_mep_connectors", "items"));
            Assert.Contains("endConnectorId", itemProps("bridge_mep_connectors", "items"));
            Assert.Contains("fittingId", itemProps("recreate_mep_takeoffs", "items"));
            Assert.Contains("branchConnectorId", itemProps("recreate_mep_takeoffs", "items"));
            Assert.Contains("trunkPipeId", itemProps("recreate_mep_takeoffs", "items"));
            Assert.Contains("points", itemProps("create_mep_runs", "runs"));
            Assert.Contains("origin", props("manage_links"));
            Assert.Contains("rotationDeg", props("manage_links"));
            Assert.Contains("preserveConnections", props("align_mep_geometry"));
            Assert.Contains("items", props("fix_legacy_takeoff_fittings"));
            Assert.Contains("sourceFamilyName", props("fix_legacy_takeoff_fittings"));
            Assert.Contains("familyFilePath", props("fix_legacy_takeoff_fittings"));
            Assert.Contains("takeoffLengthMm", itemProps("fix_legacy_takeoff_fittings", "items"));
            Assert.Contains("projectionLengthMm", itemProps("fix_legacy_takeoff_fittings", "items"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("fix_legacy_takeoff_fittings"));
            Assert.Contains("groups", props("assign_piping_system_members"));
            Assert.Contains("systemType", itemProps("assign_piping_system_members", "groups"));
            Assert.Contains("connectors", itemProps("assign_piping_system_members", "groups"));
            var memberConnectorProps = ((JObject)((JObject)((JObject)((JObject)((JObject)((JObject)((JObject)byName["assign_piping_system_members"].InputSchema["properties"])["groups"])["items"])["properties"])["connectors"])["items"])["properties"]);
            Assert.True(memberConnectorProps.ContainsKey("elementId"));
            Assert.True(memberConnectorProps.ContainsKey("connectorId"));
            Assert.Contains("systems", props("assign_piping_system_networks"));
            Assert.Contains("elementIds", itemProps("assign_piping_system_networks", "systems"));
            Assert.Contains("connectors", itemProps("assign_piping_system_networks", "systems"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("assign_piping_system_networks"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("assign_piping_system_members"));
            Assert.Contains("names", props("manage_flex_pipe_types"));
            Assert.Contains("namingCategory", props("manage_assemblies"));
            Assert.Contains("assemblyId", props("manage_assemblies"));
            Assert.Contains("definitions", props("recreate_group_type_definitions"));
            Assert.Contains("parameters", props("manage_project_parameters"));
            Assert.Contains("sharedParametersFile", props("manage_project_parameters"));
            Assert.Contains("axis", itemProps("mirror_family_instances", "items"));
            Assert.Contains("planeNormal", itemProps("mirror_family_instances", "items"));
            Assert.Contains("temporaryParameters", itemProps("mirror_family_instances", "items"));
            Assert.Contains("parameters", props("create_family"));
            Assert.Contains("familyNames", props("expose_family_parameters"));
            Assert.Contains("parameterNames", props("expose_family_parameters"));
            Assert.Contains("proxyPrefix", props("expose_family_parameters"));
            Assert.Contains("shapes", props("create_family"));
            Assert.Contains("definition", props("create_family"));
            Assert.Contains("definitionPath", props("create_family"));
            Assert.Contains("strict", props("create_family"));
            Assert.True(byName["get_family_definition"].ReadOnly);
            Assert.Equal(RevitToolGroups.Families, tools.GroupOf("get_family_definition"));
            Assert.Contains("path", props("get_family_definition"));
            Assert.Contains("includeGeometry", props("get_family_definition"));
            Assert.Contains("summaryOnly", props("get_family_definition"));
            Assert.Contains("overwrite", props("create_family"));
            Assert.Contains("overwrite", props("fix_legacy_takeoff_fittings"));
            Assert.Contains("overwriteParameterValues", props("load_family"));
            Assert.Contains("overwriteParameterValues", props("fix_legacy_takeoff_fittings"));
            Assert.Contains("dryRun", props("set_wall_joins"));
            Assert.Contains("hostId", itemProps("create_family_instances", "instances"));
            Assert.Contains("parameters", itemProps("create_family_instances", "instances"));
            Assert.Contains("reference", itemProps("create_family_instances", "instances"));
            Assert.Contains("loops", itemProps("create_floors", "floors"));
            Assert.Contains("loops", itemProps("create_ceilings", "ceilings"));
            Assert.Contains("materialClass", itemProps("create_material", "materials"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("manage_host_types"));
            Assert.Contains("types", props("manage_host_types"));
            Assert.Contains("layers", itemProps("manage_host_types", "types"));
            Assert.Contains("baseTypeName", itemProps("manage_host_types", "types"));
            Assert.Contains("cropBoxMin", props("set_view_properties"));
            Assert.Contains("cropBoxMax", props("set_view_properties"));
            Assert.Contains("viewRangeCutOffset", props("set_view_properties"));
            Assert.Contains("viewRangeTopOffset", props("set_view_properties"));
            Assert.Contains("nonControlledTemplateParams", props("set_view_properties"));
            Assert.Contains("sectionBox", itemProps("create_view", "views"));
            Assert.Contains("orientation", itemProps("create_view", "views"));
            Assert.Contains("areaSchemeName", itemProps("create_view", "views"));
            Assert.Contains("asTemplate", props("create_schedule"));
            Assert.Contains("areaScheme", props("create_schedule"));
            Assert.Contains("keyParameter", props("create_schedule"));
            Assert.Contains("lenient", props("create_schedule"));
            Assert.Contains("viewId", itemProps("create_family_instances", "instances"));
            Assert.Contains("viewName", itemProps("create_family_instances", "instances"));
            Assert.Contains("facingFlipped", itemProps("create_family_instances", "instances"));
            Assert.Contains("handFlipped", itemProps("create_family_instances", "instances"));
            Assert.Contains("lineStyleName", itemProps("create_detail_lines", "lines"));
            Assert.Contains("arc", itemProps("create_detail_lines", "lines"));
            Assert.Contains("fullCircle", itemProps("create_detail_lines", "lines"));
            Assert.Contains("center", itemProps("create_detail_lines", "lines"));
            Assert.Contains("radiusMm", itemProps("create_detail_lines", "lines"));
            Assert.Contains("styles", props("create_line_styles"));
            Assert.Contains("linePatternName", itemProps("create_line_styles", "styles"));
            Assert.Contains("types", props("create_filled_region_types"));
            Assert.Contains("foregroundPatternName", itemProps("create_filled_region_types", "types"));
            Assert.Contains("leaders", itemProps("create_text_notes", "notes"));
            Assert.Contains("keepRotatedTextReadable", itemProps("create_text_notes", "notes"));
            Assert.Contains("rotationDeg", itemProps("create_text_notes", "notes"));
            Assert.Contains("tags", props("tag_elements"));
            Assert.Contains("headPoint", itemProps("tag_elements", "tags"));
            Assert.Contains("leaderEndCondition", itemProps("tag_elements", "tags"));
            Assert.Contains("clouds", props("manage_revisions"));
            Assert.Contains("curves", itemProps("manage_revisions", "clouds"));
            Assert.Contains("axis", itemProps("create_dimensions", "dimensions"));
            Assert.Contains("kind", itemProps("create_dimensions", "dimensions"));
            Assert.Contains("arc", itemProps("create_dimensions", "dimensions"));
            Assert.Contains("origin", itemProps("create_dimensions", "dimensions"));
            Assert.Contains("refPt", itemProps("create_dimensions", "dimensions"));
            Assert.Contains("hasLeader", itemProps("create_dimensions", "dimensions"));
            Assert.Contains("types", props("create_dimension_types"));
            Assert.Contains("styleType", itemProps("create_dimension_types", "types"));
            Assert.Contains("unitsFormat", itemProps("create_dimension_types", "types"));
            Assert.Contains("lines", props("create_model_lines"));
            Assert.Contains("points", itemProps("create_model_lines", "lines"));
            Assert.Contains("lineStyleName", itemProps("create_model_lines", "lines"));
            Assert.Contains("slopeAngle", itemProps("create_roofs", "roofs"));
            Assert.Contains("loops", itemProps("create_roofs", "roofs"));
            Assert.Contains("baseOffset", itemProps("create_roofs", "roofs"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("rebuild_curtain_grids"));
            Assert.Contains("items", props("rebuild_curtain_grids"));
            Assert.Contains("gridLines", itemProps("rebuild_curtain_grids", "items"));
            Assert.Contains("clearExisting", itemProps("rebuild_curtain_grids", "items"));
            Assert.Contains("panelTypeId", itemProps("rebuild_curtain_grids", "items"));
            Assert.Contains("slopeEdges", itemProps("create_roofs", "roofs"));
            Assert.Contains("points", itemProps("create_roofs", "roofs"));
            Assert.Contains("thirdElementId", itemProps("connect_mep_elements", "connections"));
            Assert.Contains("fitting", itemProps("connect_mep_elements", "connections"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("set_mep_routing"));
            Assert.Contains("pipeElbowTypeId", props("set_mep_routing"));
            Assert.Contains("pipeTeeTypeId", props("set_mep_routing"));
            Assert.Contains("pipeTransitionTypeId", props("set_mep_routing"));
            Assert.Contains("ductElbowTypeId", props("set_mep_routing"));
            Assert.Contains("ductTeeTypeId", props("set_mep_routing"));
            Assert.Contains("ductTransitionTypeId", props("set_mep_routing"));
            Assert.Contains("rules", props("set_mep_routing"));
            Assert.Contains("mode", props("set_mep_routing"));
            Assert.Contains("preferredJunctionType", props("set_mep_routing"));
            Assert.Contains("kind", itemProps("set_mep_routing", "rules"));
            Assert.Contains("group", itemProps("set_mep_routing", "rules"));
            Assert.Contains("partId", itemProps("set_mep_routing", "rules"));
            Assert.Contains("minSizeMm", itemProps("set_mep_routing", "rules"));
            Assert.Contains("maxSizeMm", itemProps("set_mep_routing", "rules"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("get_mep_routing"));
            Assert.Contains("includeAvailableParts", props("get_mep_routing"));
            Assert.Contains("includeEmptyGroups", props("get_mep_routing"));
            Assert.Contains("group", props("get_mep_routing"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("get_mep_system_types"));
            Assert.Contains("kind", props("get_mep_system_types"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("manage_mep_system_types"));
            Assert.Contains("classification", props("manage_mep_system_types"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("manage_pipe_segments"));
            Assert.Contains("segments", props("manage_pipe_segments"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("create_pipe_insulations"));
            Assert.Contains("hostId", itemProps("create_pipe_insulations", "items"));
            Assert.Contains("thicknessMm", itemProps("create_pipe_insulations", "items"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("connect_mep_by_proximity"));
            Assert.Contains("toleranceMm", props("connect_mep_by_proximity"));
            Assert.Equal(RevitToolGroups.Families, tools.GroupOf("export_families"));
            Assert.Contains("folder", props("export_families"));
            Assert.Equal(RevitToolGroups.Analysis, tools.GroupOf("manage_warnings"));
            Assert.Contains("action", props("manage_warnings"));
            Assert.Equal(RevitToolGroups.Mep, tools.GroupOf("manage_mep_routing"));
            Assert.Contains("action", props("manage_mep_routing"));
            Assert.Contains("kind", props("manage_mep_routing"));
            Assert.Contains("partId", props("manage_mep_routing"));
            Assert.Contains("toIndex", props("manage_mep_routing"));
            Assert.Contains("preferredJunctionType", props("manage_mep_routing"));
            Assert.Contains("columnWidths", props("modify_schedule"));
            Assert.Contains("showGridLines", props("modify_schedule"));
            Assert.Contains("bodyTextStyle", props("modify_schedule"));
            Assert.Contains("itemize", props("modify_schedule"));
            Assert.Contains("placements", props("place_schedules_on_sheet"));
        }

        [Fact]
        public async Task ProjectAndFamilyFileTools_AuthorizeWritePath()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ric-tests-" + Guid.NewGuid().ToString("N"));
            var outsideDir = Path.Combine(Path.GetTempPath(), "ric-tests-outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(outsideDir);
            try
            {
                var familyPath = Path.Combine(dir, "new_family.rfa");
                var projectPath = Path.Combine(dir, "new_project.rvt");
                var exportFolder = Path.Combine(dir, "exports");
                var legacyRfa = Path.Combine(dir, "legacy.rfa");
                var sharedFile = Path.Combine(dir, "shared.txt");
                var templatePath = Path.Combine(dir, "template.rft");
                var outsideTemplate = Path.Combine(outsideDir, "outside.rft");
                var outsideWrite = Path.Combine(outsideDir, "outside.rfa");
                Directory.CreateDirectory(exportFolder);
                File.WriteAllText(templatePath, "template");
                File.WriteAllText(outsideTemplate, "template");
                var (toolsDenied, gatewayDenied, _, _) = Create();
                var refused = await toolsDenied.CallAsync("create_family", new JObject { ["name"] = "F", ["path"] = familyPath }, CancellationToken.None);
                Assert.True(refused.IsError);
                Assert.True((await toolsDenied.CallAsync("create_project", new JObject { ["path"] = projectPath }, CancellationToken.None)).IsError);
                Assert.True((await toolsDenied.CallAsync("export_families", new JObject { ["folder"] = exportFolder }, CancellationToken.None)).IsError);
                Assert.True((await toolsDenied.CallAsync("fix_legacy_takeoff_fittings", new JObject { ["items"] = new JArray(), ["sourceFamilyName"] = "F", ["familyFilePath"] = legacyRfa }, CancellationToken.None)).IsError);
                Assert.True((await toolsDenied.CallAsync("manage_project_parameters", new JObject { ["action"] = "bind", ["sharedParametersFile"] = sharedFile }, CancellationToken.None)).IsError);
                Assert.Empty(gatewayDenied.PrepareCalls);

                var policy = new FolderPolicy(new[] { new FolderGrant { Path = dir, Write = true } });
                var (tools, gateway, _, _) = Create(filePolicy: () => policy);
                var familyResult = await tools.CallAsync("create_family", new JObject { ["name"] = "F", ["path"] = familyPath, ["template"] = templatePath }, CancellationToken.None);
                Assert.False(familyResult.IsError, familyResult.Text);
                var familyArgs = gateway.PrepareArguments.Last();
                Assert.Equal(Path.GetFullPath(familyPath), (string)familyArgs["path"]);
                Assert.Equal(Path.GetFullPath(templatePath), (string)familyArgs["template"]);

                var projectResult = await tools.CallAsync("create_project", new JObject { ["path"] = projectPath, ["template"] = templatePath }, CancellationToken.None);
                Assert.False(projectResult.IsError, projectResult.Text);
                var projectArgs = gateway.PrepareArguments.Last();
                Assert.Equal(Path.GetFullPath(projectPath), (string)projectArgs["path"]);
                Assert.Equal(Path.GetFullPath(templatePath), (string)projectArgs["template"]);

                var exportResult = await tools.CallAsync("export_families", new JObject { ["folder"] = exportFolder }, CancellationToken.None);
                Assert.False(exportResult.IsError, exportResult.Text);
                Assert.Equal(Path.GetFullPath(exportFolder), (string)gateway.PrepareArguments.Last()["folder"]);

                var legacyResult = await tools.CallAsync("fix_legacy_takeoff_fittings", new JObject { ["items"] = new JArray(), ["sourceFamilyName"] = "F", ["familyFilePath"] = legacyRfa }, CancellationToken.None);
                Assert.False(legacyResult.IsError, legacyResult.Text);
                Assert.Equal(Path.GetFullPath(legacyRfa), (string)gateway.PrepareArguments.Last()["familyFilePath"]);

                var paramsResult = await tools.CallAsync("manage_project_parameters", new JObject { ["action"] = "bind", ["sharedParametersFile"] = sharedFile }, CancellationToken.None);
                Assert.False(paramsResult.IsError, paramsResult.Text);
                Assert.Equal(Path.GetFullPath(sharedFile), (string)gateway.PrepareArguments.Last()["sharedParametersFile"]);

                Assert.Contains("create_project", gateway.PrepareCalls);
                Assert.Contains("create_family", gateway.PrepareCalls);
                Assert.Contains("export_families", gateway.PrepareCalls);
                Assert.Contains("fix_legacy_takeoff_fittings", gateway.PrepareCalls);
                Assert.Contains("manage_project_parameters", gateway.PrepareCalls);

                var prepareCount = gateway.PrepareCalls.Count;
                foreach (var relativeTraversal in new[] { @"..\outside.rft", "sub/outside.rft", @"..\..\outside.rte" })
                {
                    var badProject = await tools.CallAsync("create_project", new JObject { ["path"] = Path.Combine(dir, "bad_traversal.rvt"), ["template"] = relativeTraversal }, CancellationToken.None);
                    Assert.True(badProject.IsError, "relative traversal template must be rejected: " + relativeTraversal);
                    var badFamily = await tools.CallAsync("create_family", new JObject { ["name"] = "Bad", ["path"] = Path.Combine(dir, "bad_traversal.rfa"), ["template"] = relativeTraversal }, CancellationToken.None);
                    Assert.True(badFamily.IsError, "relative traversal template must be rejected: " + relativeTraversal);
                }
                Assert.Equal(prepareCount, gateway.PrepareCalls.Count);
                var outsideTemplateProject = await tools.CallAsync("create_project", new JObject { ["path"] = Path.Combine(dir, "p2.rvt"), ["template"] = outsideTemplate }, CancellationToken.None);
                Assert.True(outsideTemplateProject.IsError);
                var outsideTemplateFamily = await tools.CallAsync("create_family", new JObject { ["name"] = "F2", ["path"] = Path.Combine(dir, "f2.rfa"), ["template"] = outsideTemplate }, CancellationToken.None);
                Assert.True(outsideTemplateFamily.IsError);
                var outsideWriteLegacy = await tools.CallAsync("fix_legacy_takeoff_fittings", new JObject { ["items"] = new JArray(), ["sourceFamilyName"] = "F", ["familyFilePath"] = outsideWrite }, CancellationToken.None);
                Assert.True(outsideWriteLegacy.IsError);
                Assert.Equal(prepareCount, gateway.PrepareCalls.Count);
            }
            finally
            {
                Directory.Delete(dir, true);
                Directory.Delete(outsideDir, true);
            }
        }

        [Fact]
        public void AlwaysConfirmed_DescriptionPhraseOnlyOnAlwaysAsksTools()
        {
            var (tools, _, _, _) = Create();
            const string phrase = "Always confirmed with a card";
            var claimed = tools.AllTools.Where(t => (t.Description ?? "").IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            Assert.NotEmpty(claimed);
            foreach (var tool in claimed)
                Assert.True(RevitTools.AlwaysAsksConfirmation(tool.Name), "Description promises always-confirmed but tool is not in AlwaysConfirmed: " + tool.Name);
            foreach (var name in new[] { "create_project", "create_family", "export_families", "fix_legacy_takeoff_fittings", "manage_project_parameters", "rebuild_piping_systems", "rebuild_curtain_grids", "rebuild_roof_curtain_grids", "recreate_group_type_definitions" })
                Assert.True(RevitTools.AlwaysAsksConfirmation(name), name);
        }

        [Fact]
        public void TemplatePathPolicy_RejectsTraversalAndForeignRoots()
        {
            Assert.True(RevitTemplatePaths.IsRooted(Path.Combine(Path.GetTempPath(), "x.rft")));
            Assert.False(RevitTemplatePaths.IsRooted("Metric Generic Model.rft"));
            Assert.False(RevitTemplatePaths.ContainsTraversalOrSeparator("Metric Generic Model.rft"));
            Assert.True(RevitTemplatePaths.ContainsTraversalOrSeparator(@"..\outside.rft"));
            Assert.True(RevitTemplatePaths.ContainsTraversalOrSeparator("sub/outside.rft"));
            Assert.Throws<ToolFailure>(() => RevitTemplatePaths.ValidateTemplateArgument(@"..\outside.rft", false));
            var root = Path.Combine(Path.GetTempPath(), "ric-root");
            var inside = Path.Combine(root, "English", "Metric.rft");
            var outside = Path.Combine(Path.GetTempPath(), "ric-root2", "Metric.rft");
            Assert.True(RevitTemplatePaths.IsUnderRoot(inside, root));
            Assert.False(RevitTemplatePaths.IsUnderRoot(outside, root));
        }

        [Fact]
        public void ListTools_ReadOnlyHidesWrites_WriteModeShowsAll()
        {
            var (tools, _, _, mode) = Create(WriteMode.ReadOnly);
            var readOnly = tools.ListTools();
            Assert.All(readOnly, t => Assert.True(t.ReadOnly));
            Assert.Equal(tools.AllTools.Count(t => t.ReadOnly), readOnly.Count);

            mode.Set(WriteMode.ReadWrite);
            var write = tools.ListTools();
            Assert.Equal(tools.AllTools.Count, write.Count);
        }

        [Fact]
        public async Task CallWrite_InReadOnly_IsRefusedWithoutGateway()
        {
            var (tools, gateway, confirmations, _) = Create(WriteMode.ReadOnly);
            var result = await tools.CallAsync("create_levels", new JObject(), CancellationToken.None);
            Assert.True(result.IsError);
            Assert.Contains("Read only", result.Text);
            Assert.Empty(gateway.PrepareCalls);
            Assert.Empty(confirmations.Requests);
        }

        [Fact]
        public async Task Write_AskFirst_ShowsCardAndApplies()
        {
            var (tools, gateway, confirmations, _) = Create();
            var result = await tools.CallAsync("create_levels", Parse("{\"levels\":[{\"name\":\"L1\",\"elevation\":0}]}"), CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            Assert.Single(confirmations.Requests);
            Assert.Equal("Change: create_levels", confirmations.Requests[0].Title);
            Assert.Equal(new[] { "Line 1", "Line 2" }, confirmations.Requests[0].Lines);
            Assert.Single(gateway.PrepareCalls);
            Assert.Single(gateway.ApplyCalls);
            Assert.True((bool)JObject.Parse(result.Text)["applied"]);
        }

        [Fact]
        public async Task Write_Declined_DoesNotApply()
        {
            var (tools, gateway, confirmations, _) = Create();
            confirmations.Decision = ConfirmationDecision.Rejected;
            var result = await tools.CallAsync("create_levels", new JObject { ["levels"] = new JArray() }, CancellationToken.None);
            Assert.True(result.IsError);
            Assert.True(result.IsDeclined);
            Assert.Single(gateway.PrepareCalls);
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]
        public async Task Write_DryRun_ReturnsPlanWithoutCardOrApply()
        {
            var (tools, gateway, confirmations, _) = Create();
            var result = await tools.CallAsync("create_levels", new JObject { ["dryRun"] = true }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            var json = JObject.Parse(result.Text);
            Assert.True((bool)json["dryRun"]);
            Assert.NotNull(json["willChange"]);
            Assert.Empty(confirmations.Requests);
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]
        public async Task Write_NothingToDo_ReturnsMessageWithoutCard()
        {
            var (tools, gateway, confirmations, _) = Create();
            gateway.OnPrepare = (tool, args) => new RevitWritePlan { Title = "Nothing", Lines = new string[0], Payload = new JObject(), NothingToDo = "Nothing to change" };
            var result = await tools.CallAsync("delete_elements", new JObject(), CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            Assert.Contains("nothingToDo", result.Text);
            Assert.Empty(confirmations.Requests);
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]
        public async Task AlwaysConfirmed_StillAsksInAutoMode()
        {
            var (tools, gateway, confirmations, mode) = Create();
            mode.Set(AccessLevel.Auto);
            var result = await tools.CallAsync("delete_elements", new JObject { ["elementIds"] = new JArray(1) }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            Assert.Single(confirmations.Requests);
            Assert.Single(gateway.ApplyCalls);

            confirmations.Requests.Clear();
            var regular = await tools.CallAsync("create_levels", new JObject(), CancellationToken.None);
            Assert.False(regular.IsError, regular.Text);
            Assert.Empty(confirmations.Requests);
            Assert.Equal(2, gateway.ApplyCalls.Count);
        }

        [Fact]
        public async Task DisabledGroup_HidesAndRefusesTools()
        {
            var (tools, gateway, _, _) = Create(groupEnabled: id => id != RevitToolGroups.Mep);
            Assert.DoesNotContain(tools.ListTools(), t => t.Name == "analyze_mep_network");
            var result = await tools.CallAsync("analyze_mep_network", new JObject(), CancellationToken.None);
            Assert.True(result.IsError);
            Assert.Contains("disabled", result.Text);
            Assert.Empty(gateway.ReadCalls);
        }

        [Fact]
        public async Task ReadTools_AllReachGatewayByName()
        {
            var (tools, gateway, _, _) = Create();
            var readTools = tools.AllTools.Where(t => t.ReadOnly).ToList();
            foreach (var tool in readTools)
            {
                var result = await tools.CallAsync(tool.Name, new JObject(), CancellationToken.None);
                Assert.False(result.IsError, tool.Name + ": " + result.Text);
            }
            Assert.Equal(readTools.Select(t => t.Name).OrderBy(n => n), gateway.ReadCalls.OrderBy(n => n));
        }

        [Fact]
        public async Task ReadTable_IsPublishedToConversationSet()
        {
            var (tools, gateway, _, _) = Create();
            var store = new DataSetStore();
            gateway.OnRead = (tool, args) => RevitReadResult.FromTable(new RevitTable("Table", new[] { "a", "b" }, new List<object[]>
            {
                new object[] { 1L, "x" }, new object[] { 2L, "y" }, new object[] { 3L, "z" },
            }, previewRows: 2), new JObject { ["extra"] = 7 });
            McpToolResult result;
            using (DataSetScope.Enter(store))
                result = await tools.CallAsync("list_categories", new JObject(), CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            var json = JObject.Parse(result.Text);
            Assert.Equal("s1", (string)json["set"]);
            Assert.Equal(3, (int)json["total"]);
            Assert.Equal(2, ((JArray)json["rows"]).Count);
            Assert.Equal(7, (int)json["extra"]);
            Assert.Single(store.List());
            Assert.Equal(3, store.Get("s1").Rows.Count);
        }

        [Fact]
        public async Task ReadImages_AreReturnedAsToolImages()
        {
            var (tools, gateway, _, _) = Create();
            gateway.OnRead = (tool, args) =>
            {
                var r = RevitReadResult.FromJson(new JObject { ["viewId"] = 5 });
                r.Images = new List<RevitImage> { new RevitImage("image/png", new byte[] { 1, 2, 3 }, "View") };
                return r;
            };
            var result = await tools.CallAsync("capture_view", new JObject(), CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            Assert.Single(result.Images);
            Assert.Equal("image/png", result.Images[0].MimeType);
            Assert.Equal(new byte[] { 1, 2, 3 }, result.Images[0].Data);
        }

        [Fact]
        public async Task SetParameters_ExpandsDataSetToItems()
        {
            var (tools, gateway, _, _) = Create();
            var store = new DataSetStore();
            store.Add(new[] { "id", "parameter", "value" }, new[]
            {
                new object[] { 10L, "Mark", "A-1" },
                new object[] { 11L, "Mark", "A-2" },
            }, "Parameters", out _);
            McpToolResult result;
            using (DataSetScope.Enter(store))
                result = await tools.CallAsync("set_parameters", new JObject { ["set"] = "s1", ["dryRun"] = true }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            var args = Assert.Single(gateway.PrepareArguments);
            Assert.Null(args["set"]);
            var items = (JArray)args["items"];
            Assert.Equal(2, items.Count);
            Assert.Equal(10L, (long)items[0]["elementId"]);
            Assert.Equal("Mark", (string)items[0]["parameter"]);
            Assert.Equal("A-1", (string)items[0]["value"]);
        }

        [Fact]
        public async Task BatchWrite_ExpandsDataSetToElementIds()
        {
            var (tools, gateway, _, _) = Create();
            var store = new DataSetStore();
            store.Add(new[] { "id", "name" }, new[]
            {
                new object[] { 5L, "a" }, new object[] { 6L, "b" },
            }, "Elements", out _);
            using (DataSetScope.Enter(store))
            {
                var result = await tools.CallAsync("delete_elements", new JObject { ["set"] = "s1", ["dryRun"] = true }, CancellationToken.None);
                Assert.False(result.IsError, result.Text);
            }
            var args = Assert.Single(gateway.PrepareArguments);
            Assert.Null(args["set"]);
            Assert.Equal(new long[] { 5, 6 }, ((JArray)args["elementIds"]).Select(t => (long)t).ToArray());
        }

        [Fact]
        public async Task FileTools_RequireFileAccessAndAuthorizePath()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ric-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var file = Path.Combine(dir, "family.rfa");
                File.WriteAllText(file, "x");
                var (toolsNoFiles, gatewayNoFiles, _, _) = Create();
                var refused = await toolsNoFiles.CallAsync("load_family", new JObject { ["path"] = file }, CancellationToken.None);
                Assert.True(refused.IsError);
                Assert.Empty(gatewayNoFiles.PrepareCalls);

                var policy = new FolderPolicy(new[] { new FolderGrant { Path = dir, Write = true } });
                var (tools, gateway, _, _) = Create(filePolicy: () => policy);
                var result = await tools.CallAsync("load_family", new JObject { ["path"] = file }, CancellationToken.None);
                Assert.False(result.IsError, result.Text);
                var args = Assert.Single(gateway.PrepareArguments);
                Assert.Equal(Path.GetFullPath(file), (string)args["path"]);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void Catalog_Issue5ProjectFidelityToolsAndSchemas()
        {
            var (tools, _, _, _) = Create();
            var byName = tools.AllTools.ToDictionary(t => t.Name);
            foreach (var name in new[]
            {
                "manage_phases", "set_project_units", "manage_project_location", "manage_stairs_types",
                "create_topography", "create_building_pads", "create_room_separation_lines", "repair_rooms",
                "manage_curtain_mullions", "get_curtain_grid", "manage_view_templates", "manage_patterns",
                "manage_graphics_styles", "create_title_block", "list_color_fill_schemes", "manage_color_fill_schemes",
                "list_appearance_assets", "manage_appearance_assets",
            })
            {
                Assert.Contains(name, byName.Keys);
                Assert.False(string.IsNullOrWhiteSpace(byName[name].Description), name);
            }
            Assert.True(byName["get_curtain_grid"].ReadOnly);
            Assert.True(byName["list_color_fill_schemes"].ReadOnly);
            Assert.True(byName["list_appearance_assets"].ReadOnly);
            Assert.False(byName["manage_phases"].ReadOnly);
            Assert.False(byName["create_title_block"].ReadOnly);
            Assert.Equal(RevitToolGroups.Documents, tools.GroupOf("manage_phases"));
            Assert.Equal(RevitToolGroups.Documents, tools.GroupOf("set_project_units"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("create_topography"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("manage_curtain_mullions"));
            Assert.Equal(RevitToolGroups.Documentation, tools.GroupOf("manage_view_templates"));
            Assert.Equal(RevitToolGroups.Families, tools.GroupOf("create_title_block"));
            Assert.Equal(RevitToolGroups.Read, tools.GroupOf("get_curtain_grid"));
            Assert.Equal(RevitToolGroups.Edit, tools.GroupOf("manage_appearance_assets"));

            Func<string, string[]> props = name => ((JObject)byName[name].InputSchema["properties"]).Properties().Select(p => p.Name).ToArray();
            Func<string, string, string[]> itemProps = (name, arrayName) =>
                ((JObject)((JObject)((JObject)((JObject)byName[name].InputSchema["properties"])[arrayName])["items"])["properties"]).Properties().Select(p => p.Name).ToArray();
            Assert.Contains("kind", itemProps("create_roofs", "roofs"));
            Assert.Contains("profile", itemProps("create_roofs", "roofs"));
            Assert.Contains("plane", itemProps("create_roofs", "roofs"));
            Assert.Contains("extrusionEnd", itemProps("create_roofs", "roofs"));
            Assert.Contains("closed", itemProps("create_railings", "items"));
            Assert.Contains("railingTypeName", itemProps("create_stairs", "stairs"));
            Assert.Contains("imagePath", itemProps("create_view", "views"));
            Assert.Contains("phaseFilter", itemProps("create_view", "views"));
            Assert.Contains("view", props("create_view_template"));
            Assert.Contains("phaseFilter", props("set_view_properties"));
            Assert.Contains("keywords", itemProps("create_material", "materials"));
            Assert.Contains("duplicateAppearanceFrom", itemProps("create_material", "materials"));
            Assert.Contains("useRenderAppearanceForShading", itemProps("create_material", "materials"));
            Assert.Contains("targets", props("purge_unused"));
            Assert.Contains("noteBlockFamilyName", props("create_schedule"));
            Assert.Contains("category", props("create_family"));
            Assert.Contains("placementType", props("create_family"));
            Assert.Contains("replaceEntries", props("manage_color_fill_schemes"));
            Assert.Contains("properties", props("manage_appearance_assets"));
            Assert.Contains("replaceEntries", byName["manage_color_fill_schemes"].Description);
            Assert.Contains("ShowOverriden", byName["manage_phases"].Description);
            Assert.DoesNotContain("ShowHidden", byName["manage_phases"].Description);
            Assert.Contains("DontShow", byName["manage_phases"].Description);
            Assert.Contains("noteBlock", byName["create_schedule"].Description);
            Assert.Contains("open polyline", byName["create_roofs"].Description);
            Assert.True(RevitTools.AlwaysAsksConfirmation("repair_rooms"));
            Assert.True(RevitTools.AlwaysAsksConfirmation("manage_curtain_mullions"));
            Assert.True(RevitTools.AlwaysAsksConfirmation("create_title_block"));
            Assert.True(RevitTools.AlwaysAsksConfirmation("manage_view_templates"));
            foreach (var name in new[] { "manage_project_location", "manage_stairs_types", "manage_phases", "manage_patterns", "manage_graphics_styles", "set_project_units", "manage_appearance_assets" })
                Assert.True(RevitTools.AlwaysAsksConfirmation(name), name);
            foreach (var field in new[] { "siteId", "siteName", "latitudeDeg", "longitudeDeg", "timeZone", "placeName" })
                Assert.Contains(field, props("manage_project_location"));
            var presentationsSchema = (JObject)((JObject)((JObject)byName["manage_phases"].InputSchema["properties"])["presentations"]);
            var presentationsDesc = (string)presentationsSchema["description"];
            Assert.Contains("DontShow", presentationsDesc);
            Assert.Contains("ShowOverriden", presentationsDesc);
            Assert.DoesNotContain("ShowHidden", presentationsDesc);
            Assert.Contains("excludes views and schedules", byName["purge_unused"].Description);
            Assert.Contains("key schedules", byName["purge_unused"].Description);
            Assert.Contains("Document.GetUnusedElements", byName["purge_unused"].Description);
            Assert.Contains("cascade", byName["purge_unused"].Description);
            Assert.Contains("25 names", byName["purge_unused"].Description);
            Assert.Contains("rolls back", byName["repair_rooms"].Description);
            Assert.Contains("no references", byName["manage_patterns"].Description);
            Assert.Contains("Always confirmed with a card", byName["manage_patterns"].Description);
            Assert.Contains("replaceEntries=false", byName["manage_color_fill_schemes"].Description);
        }

        [Fact]
        public void Catalog_Issue5Batch3FidelityComparisonAndFamilyTypeValues()
        {
            var (tools, _, _, _) = Create();
            var byName = tools.AllTools.ToDictionary(t => t.Name);
            Assert.Contains("compare_models", byName.Keys);
            Assert.True(byName["compare_models"].ReadOnly);
            Assert.Equal(RevitToolGroups.Read, tools.GroupOf("compare_models"));
            Func<string, string[]> props = name => ((JObject)byName[name].InputSchema["properties"]).Properties().Select(p => p.Name).ToArray();
            Assert.Contains("otherDocument", props("compare_models"));
            Assert.Contains("sections", props("compare_models"));
            Assert.Contains("maxRows", props("compare_models"));
            Assert.Contains("source", byName["compare_models"].Description);
            Assert.Contains("target", byName["compare_models"].Description);
            Assert.Contains("compared=false", byName["compare_models"].Description);
            Assert.Contains("system element types", byName["compare_models"].Description);
            Assert.Contains("compare_models", RevitPrompt.System);

            Assert.Contains("values", props("manage_family_types"));
            Assert.Contains("strict", props("manage_family_types"));
            Assert.Contains("update", byName["manage_family_types"].Description);
            Assert.Contains("valuesApplied", byName["manage_family_types"].Description);
            Assert.Contains("values", byName["manage_family_types"].Description);
            Assert.Contains("not applied", byName["manage_family_types"].Description);
            Assert.True(RevitTools.AlwaysAsksConfirmation("manage_family_types"));
            Assert.Contains("Always confirmed with a card", byName["manage_family_types"].Description);

            Assert.Contains("Planting", byName["create_family"].Description);
            Assert.Contains("OST_PlantingTags", byName["create_family"].Description);
            Assert.Contains("OST_SitePropertyLineSegmentTags", byName["create_family"].Description);
            Assert.Contains("OST_SitePropertyTags", byName["create_family"].Description);
            Assert.Contains("Property Line Tags", byName["create_family"].Description);
            var prompt = RevitProfile.Create().SystemPrompt;
            Assert.Contains("compare_models", prompt);
        }

        [Fact]
        public void RevitToolLogic_EntryMergeAndRollbackDecisions()
        {
            var existing = new[] { "Bath", "Bedroom", "Unused" };
            var incoming = new HashSet<string> { "Bath" };
            Assert.Equal(new[] { 1, 2 }, RevitToolLogic.PreserveExistingEntryIndexes(existing, incoming, false));
            Assert.Empty(RevitToolLogic.PreserveExistingEntryIndexes(existing, incoming, true));
            Assert.Equal(new[] { 0, 1, 2 }, RevitToolLogic.PreserveExistingEntryIndexes(existing, new HashSet<string>(), false));
            Assert.Equal(new[] { 2 }, RevitToolLogic.PreserveExistingEntryIndexes(new List<string> { null, "A", "B" }, new[] { "A" }, false));
            Assert.Empty(RevitToolLogic.PreserveExistingEntryIndexes<string>(null, incoming, false));

            Assert.True(RevitToolLogic.ShouldRollbackMullionReplacement(true, 4, 0));
            Assert.True(RevitToolLogic.ShouldRollbackMullionReplacement(true, 4, 3));
            Assert.False(RevitToolLogic.ShouldRollbackMullionReplacement(true, 4, 4));
            Assert.False(RevitToolLogic.ShouldRollbackMullionReplacement(false, 4, 0));
            Assert.False(RevitToolLogic.ShouldRollbackMullionReplacement(true, 0, 0));
            Assert.True(RevitToolLogic.ShouldRollbackRoomReplacement(false));
            Assert.False(RevitToolLogic.ShouldRollbackRoomReplacement(true));
        }

        [Fact]
        public void FamilyOperationBatch_RejectsMalformedOperationsBeforeRevit()
        {
            Assert.Throws<ToolFailure>(() => FamilyOperationBatch.Validate(new JObject()));
            Assert.Throws<ToolFailure>(() => FamilyOperationBatch.Validate(Parse("{'operations':[{'op':'bad'}]}")));
            Assert.Throws<ToolFailure>(() => FamilyOperationBatch.Validate(Parse("{'operations':[42]}")));
            var batch = FamilyOperationBatch.Validate(Parse("{'operations':[{'op':'type','name':'A'},{'op':'remove_types','names':['Old']}]}"));
            Assert.Equal(new[] { "type", "remove_types" }, batch.Select(row => (string)row["op"]));
        }

        [Fact]        public async Task PortedTools_UseCodeModeAndKeepFamilyDeletionBehindConfirmation()
        {
            var (tools, gateway, confirmations, _) = Create();
            var provider = new RevitCodeModeToolProvider(tools);
            var result = await provider.CallAsync("execute", new JObject
            {
                ["code"] = "async () => tools.list_export_setups({})",
            }, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            Assert.Equal(new[] { "list_export_setups" }, gateway.ReadCalls);
            Assert.True(RevitTools.AlwaysAsksConfirmation("create_family_document"));
            Assert.True(RevitTools.AlwaysAsksConfirmation("edit_family_document"));
            Assert.True(RevitTools.AlwaysAsksConfirmation("export_document"));
            confirmations.Decision = ConfirmationDecision.Rejected;
            var denied = await provider.CallAsync("execute", new JObject
            {
                ["code"] = "async () => tools.edit_family_document({operations:[{op:'remove_types',names:['Old']}]})",
            }, CancellationToken.None);
            Assert.True(denied.IsDeclined, denied.Text);
            Assert.Equal(new[] { "edit_family_document" }, gateway.PrepareCalls);
            Assert.Single(confirmations.Requests);
            Assert.Empty(gateway.ApplyCalls);
        }

        [Fact]        public void Catalog_AllToolSchemasAreWellFormed()
        {
            var (tools, _, _, _) = Create();
            Assert.Equal(188, tools.AllTools.Count);
            Assert.Equal(tools.AllTools.Count, tools.AllTools.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count());
            foreach (var tool in tools.AllTools)
            {
                Assert.False(string.IsNullOrWhiteSpace(tool.Name), "tool name");
                Assert.False(string.IsNullOrWhiteSpace(tool.Description), tool.Name);
                var schema = tool.InputSchema as JObject;
                Assert.NotNull(schema);
                var properties = schema["properties"] as JObject;
                if (properties != null)
                {
                    foreach (var prop in properties.Properties())
                        Assert.IsType<JObject>(prop.Value);
                }
                var required = schema["required"] as JArray;
                if (required != null && properties != null)
                {
                    foreach (var r in required)
                        Assert.True(properties[r.ToString()] != null, tool.Name + " requires undeclared property " + r);
                }
            }
        }

        [Fact]
        public void Profile_IsConfiguredForRevit()
        {
            var profile = RevitProfile.Create();
            Loc.Use(LanguageCodes.Russian);
            Assert.Equal("RevitIntelligentChat", profile.ProductId);
            Assert.Equal("Revit", profile.AppName);
            Assert.Equal("revit", profile.ToolServerName);
            Assert.Equal("RevitChat", profile.AutomationPrefix);
            Assert.Contains("query_elements", profile.SystemPrompt);
            Assert.Contains("set_parameters", profile.SystemPrompt);
            Assert.Contains("Tool discipline: inspect first, then act, then verify", profile.SystemPrompt);
            Assert.Contains("Never silently replace required fidelity", profile.SystemPrompt);
            Assert.Contains("Verification: treat warnings and problems", profile.SystemPrompt);
            Assert.True(profile.ToolGroups.Count >= 8);
            Assert.NotEmpty(profile.Branding.Suggestions);
            Assert.Equal("Модель", profile.Branding.ContextLabel);
            Assert.NotNull(RevitDefaults.FirstRun());
            Assert.Equal(WriteMode.ReadWrite, RevitDefaults.FirstRun().DefaultWriteMode);
        }

        [Fact]
        public void UiText_FollowsLanguage()
        {
            Assert.Equal("Чат с ИИ", RevitUiText.ChatTitle("ru-RU"));
            Assert.Equal("Чат с ИИ", RevitUiText.ChatTitle("ru"));
            Assert.Equal("Chat with AI", RevitUiText.ChatTitle("en-US"));
            Assert.Equal("Chat with AI", RevitUiText.ChatTitle(null));
            Assert.Contains("ИИ", RevitUiText.ButtonToolTip("ru"));
            Assert.Contains("Revit", RevitUiText.ButtonDescription("en"));
            // The hint names the ribbon button, so it must match its caption.
            Assert.Contains(RevitUiText.ChatTitle("ru"), RevitUiText.EmptyPane("ru"));
            Assert.Contains(RevitUiText.ChatTitle("en"), RevitUiText.EmptyPane("en"));
            Assert.Equal("Чат с ИИ", RevitProfile.Create("ru-RU").Title);
            Assert.Equal("Chat with AI", RevitProfile.Create("en-US").Title);
        }
    }
}
