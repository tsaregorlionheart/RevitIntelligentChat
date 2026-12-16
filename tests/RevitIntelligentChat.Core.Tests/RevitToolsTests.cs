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
        public async Task ExportSheets_PreviewsAndRequiresApprovalAndFolderGrant()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ric-sheet-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var arguments = new JObject { ["folder"] = dir, ["sheetIds"] = new JArray(22, 23), ["dryRun"] = true };
                var (denied, deniedGateway, _, _) = Create();
                Assert.True((await denied.CallAsync("export_sheets", arguments, CancellationToken.None)).IsError);
                Assert.Empty(deniedGateway.PrepareCalls);

                var policy = new FolderPolicy(new[] { new FolderGrant { Path = dir, Write = true } });
                var (tools, gateway, confirmations, _) = Create(filePolicy: () => policy);
                Assert.True(RevitTools.AlwaysAsksConfirmation("export_sheets"));
                var preview = await tools.CallAsync("export_sheets", arguments, CancellationToken.None);
                Assert.False(preview.IsError, preview.Text);
                Assert.Equal(new[] { 22, 23 }, (gateway.PrepareArguments.Single()["sheetIds"] as JArray).Values<int>());
                Assert.Empty(confirmations.Requests);
                Assert.Empty(gateway.ApplyCalls);

                arguments.Remove("dryRun");
                confirmations.Decision = ConfirmationDecision.Rejected;
                Assert.True((await tools.CallAsync("export_sheets", arguments, CancellationToken.None)).IsDeclined);
                Assert.Single(confirmations.Requests);
                Assert.Empty(gateway.ApplyCalls);
                confirmations.Decision = ConfirmationDecision.Approved;
                Assert.False((await tools.CallAsync("export_sheets", arguments, CancellationToken.None)).IsError);
                Assert.Equal("export_sheets", Assert.Single(gateway.ApplyCalls));
            }
            finally { Directory.Delete(dir); }
        }

        [Theory]
        [InlineData("ОВ-01", "План / этаж 1.", "ОВ-01 — План _ этаж 1")]
        [InlineData("CON.1", "Sheet", "_CON.1 — Sheet")]
        public void ExportSheets_GeneratesWindowsSafeNames(string number, string title, string expected) =>
            Assert.Equal(expected, SheetExportFiles.BaseName(number, title));

        [Fact]
        public void ExportSheets_PublishesOnlyStandaloneFilesAndNeverOverwrites()
        {
            var dir = Path.Combine(Path.GetTempPath(), "ric-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var path = Path.Combine(dir, "A — Sheet.pdf");
                SheetExportFiles.ExportOne(path, stage =>
                {
                    File.WriteAllText(Path.Combine(stage, "generated.pdf"), "first");
                    return true;
                });
                Assert.Throws<IOException>(() => SheetExportFiles.ExportOne(path, _ => true));
                Assert.Equal("first", File.ReadAllText(path));

                var dwg = Path.Combine(dir, "A — Sheet.dwg");
                Assert.Throws<IOException>(() => SheetExportFiles.ExportOne(dwg, stage =>
                {
                    File.WriteAllText(Path.Combine(stage, "sheet.dwg"), "drawing");
                    File.WriteAllText(Path.Combine(stage, "external.dwg"), "external reference");
                    return true;
                }));
                Assert.False(File.Exists(dwg));
                Assert.Throws<IOException>(() => SheetExportFiles.ExportOne(dwg, stage =>
                {
                    File.WriteAllText(Path.Combine(stage, "sheet.dwg"), "drawing");
                    File.WriteAllText(dwg, "created during export");
                    return true;
                }));
                Assert.Equal("created during export", File.ReadAllText(dwg));
                Assert.Empty(Directory.GetDirectories(dir));
            }
            finally { Directory.Delete(dir, true); }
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
            Assert.Equal("Чат с ИИ", RevitProfile.Create("ru-RU").Title);
            Assert.Equal("Chat with AI", RevitProfile.Create("en-US").Title);
        }
    }
}
