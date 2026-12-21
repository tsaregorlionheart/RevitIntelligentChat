using System;
using RevitIntelligentChat.Core.Revit;
using Xunit;

namespace RevitIntelligentChat.Core.Tests
{
    public sealed class MepNetworkSizeRulesTests
    {
        [Theory]
        [InlineData("round", 0, 0)]
        [InlineData("round", double.NaN, 0)]
        [InlineData("oval", 250, double.NaN)]
        [InlineData("rectangular", 250, 0)]
        public void InvalidDimensionsDoNotContributeArea(string shape, double width, double height) =>
            Assert.Equal(0d, MepNetworkSizeRules.Area(shape, width, height));
        [Fact]
        public void TeeWith550BranchAnd450Run_IsReportedRegardlessOfConnectorOrder()
        {
            var directions = new[] { new MepNetworkSizeRules.Direction3(0, 1, 0), new MepNetworkSizeRules.Direction3(1, 0, 0), new MepNetworkSizeRules.Direction3(0, -1, 0) };
            Assert.True(MepNetworkSizeRules.TryTeeRun(directions, out var a, out var b, out var branch));
            Assert.Equal(1, branch);
            var areas = new[] { 450.0 * 450, 550.0 * 550, 450.0 * 450 };
            Assert.True(MepNetworkSizeRules.BranchExceedsRun(areas[branch], areas[a], areas[b], 5));
        }

        [Fact]
        public void BranchLargerThanOnlyOneRunLeg_IsNotAutomaticallyAProblem()
        {
            Assert.False(MepNetworkSizeRules.BranchExceedsRun(400 * 400, 500 * 500, 300 * 300, 5));
            Assert.False(MepNetworkSizeRules.TryTeeRun(new[] { new MepNetworkSizeRules.Direction3(1,0,0), new MepNetworkSizeRules.Direction3(0,1,0), new MepNetworkSizeRules.Direction3(0,0,1) }, out _, out _, out _));
        }

        [Fact]
        public void SectionsAreComparedByAreaIncludingRoundAndFlatOval()
        {
            Assert.Equal(Math.PI * 100 * 100 / 4, MepNetworkSizeRules.Area("Round", 100), 7);
            Assert.Equal(40000, MepNetworkSizeRules.Area("Rectangular", 400, 100), 7);
            Assert.Equal(200 * 100 + Math.PI * 100 * 100 / 4, MepNetworkSizeRules.Area("Oval", 300, 100), 7);
            Assert.Equal(0, MepNetworkSizeRules.Area("unknown", 100, 100));
        }

        [Fact]
        public void DetectsAnIsolatedPinchOrBulgeButNotASteadySizeChange()
        {
            Assert.Equal("local_narrowing", MepNetworkSizeRules.LocalReversal(400, 100, 400, 5));
            Assert.Equal("local_widening", MepNetworkSizeRules.LocalReversal(100, 400, 100, 5));
            Assert.Null(MepNetworkSizeRules.LocalReversal(100, 200, 400, 5));
            Assert.Null(MepNetworkSizeRules.LocalReversal(100, 0, 400, 5));
        }

        [Fact]
        public void DirectionRuleHandlesSupplyReturnAndUnknownWithoutGuessing()
        {
            Assert.True(MepNetworkSizeRules.WrongFlowChange(100, 200, false, 5));
            Assert.False(MepNetworkSizeRules.WrongFlowChange(200, 100, false, 5));
            Assert.True(MepNetworkSizeRules.WrongFlowChange(200, 100, true, 5));
            Assert.False(MepNetworkSizeRules.WrongFlowChange(200, 100, null, 5));
            Assert.False(MepNetworkSizeRules.WrongFlowChange(100, 104, false, 5));
        }
    }
}
