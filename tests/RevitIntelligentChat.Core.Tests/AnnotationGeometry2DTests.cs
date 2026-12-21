using RevitIntelligentChat.Core.Revit;
using Xunit;

namespace RevitIntelligentChat.Core.Tests
{
    public sealed class AnnotationGeometry2DTests
    {
        [Fact]
        public void SegmentRectangle_DetectsCrossingAndClearanceWithoutTreatingBoundingBoxAsGeometry()
        {
            var a = new AnnotationGeometry2D.Point(0, 0);
            var b = new AnnotationGeometry2D.Point(10, 10);
            Assert.True(AnnotationGeometry2D.SegmentIntersectsRectangle(a, b, 4, 4, 6, 6, 0));
            Assert.False(AnnotationGeometry2D.SegmentIntersectsRectangle(a, b, 0, 8, 2, 10, 0));
            Assert.True(AnnotationGeometry2D.SegmentIntersectsRectangle(a, b, 4, 4.9, 4.5, 6, 0.3));
            Assert.False(AnnotationGeometry2D.SegmentIntersectsRectangle(a, b, 4, 8, 6, 9, 0.3));
        }

        [Fact]
        public void LeaderSegments_DetectCrossingCollinearOverlapAndClearance()
        {
            var a = new AnnotationGeometry2D.Point(0, 0);
            var b = new AnnotationGeometry2D.Point(10, 0);
            Assert.True(AnnotationGeometry2D.SegmentsIntersect(a, b, new AnnotationGeometry2D.Point(5, -2), new AnnotationGeometry2D.Point(5, 2)));
            Assert.True(AnnotationGeometry2D.SegmentsIntersect(a, b, new AnnotationGeometry2D.Point(8, 0), new AnnotationGeometry2D.Point(12, 0)));
            Assert.False(AnnotationGeometry2D.SegmentsWithinDistance(a, b, new AnnotationGeometry2D.Point(0, 2), new AnnotationGeometry2D.Point(10, 2), 1));
            Assert.True(AnnotationGeometry2D.SegmentsWithinDistance(a, b, new AnnotationGeometry2D.Point(0, 0.5), new AnnotationGeometry2D.Point(10, 0.5), 1));
            var closest = AnnotationGeometry2D.ClosestPoint(a, b, new AnnotationGeometry2D.Point(15, 2));
            Assert.Equal(10, closest.X); Assert.Equal(0, closest.Y);
        }
    }
}
