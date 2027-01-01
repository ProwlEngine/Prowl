// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Xunit;

namespace Prowl.Vector.Tests;

public class RectTests
{
    private static readonly Rect s_rect = new(1, 2, 5, 4);
    private static readonly IntRect s_int = new(1, 2, 5, 4);

    [Fact]
    public void Measurements()
    {
        Assert.Equal((new Float2(3, 3), new Float2(4, 2), new Float2(2, 1), 8f), (s_rect.Center, s_rect.Size, s_rect.Extents, s_rect.Area));
        Assert.Equal((new Int2(3, 3), new Int2(4, 2), new Int2(2, 1), 8), (s_int.Center, s_int.Size, s_int.Extents, s_int.Area));
        Assert.Equal(s_rect, new Rect(5, 4, 1, 2));
        Assert.Equal(s_int, new IntRect(5, 4, 1, 2));
        Assert.Equal([new(1, 2), new(5, 2), new(5, 4), new(1, 4)], s_rect.GetCorners());
        Assert.Equal([new(1, 2), new(5, 2), new(5, 4), new(1, 4)], s_int.GetCorners());
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(s_rect.GetCorners()[i], s_rect.GetCorner(i));
            Assert.Equal(s_int.GetCorners()[i], s_int.GetCorner(i));
        }

        Assert.Throws<IndexOutOfRangeException>(() => s_rect.GetCorner(4));
        Assert.Throws<IndexOutOfRangeException>(() => s_int.GetCorner(4));
    }

    [Fact]
    public void FromCenterAndSizeKeepsTheSize()
    {
        Assert.Equal(s_rect, Rect.FromCenterAndSize(new Float2(3, 3), new Float2(4, 2)));
        Assert.Equal(s_int, IntRect.FromCenterAndSize(new Int2(3, 3), new Int2(4, 2)));
        Assert.Equal(new Int2(5, 3), IntRect.FromCenterAndSize(new Int2(3, 3), new Int2(5, 3)).Size);
    }

    [Theory]
    [InlineData(1, 2, true)]
    [InlineData(5, 4, true)]
    [InlineData(3, 3, true)]
    [InlineData(0, 3, false)]
    [InlineData(6, 3, false)]
    [InlineData(3, 1, false)]
    [InlineData(3, 5, false)]
    public void ContainsPointsUpToTheEdges(int x, int y, bool expected)
    {
        Assert.Equal(expected, s_rect.Contains(new Float2(x, y)));
        Assert.Equal(expected, s_int.Contains(new Int2(x, y)));
    }

    [Fact]
    public void ContainsAndIntersectsRects()
    {
        Assert.True(s_rect.Contains(s_rect) && s_int.Contains(s_int));
        Assert.False(s_rect.Contains(new Rect(0, 2, 5, 4)) || s_int.Contains(new IntRect(0, 2, 5, 4)));
        Assert.True(s_rect.Intersects(new Rect(5, 4, 9, 9)) && s_int.Intersects(new IntRect(5, 4, 9, 9)));
        Assert.False(s_rect.Intersects(new Rect(6, 2, 9, 9)) || s_int.Intersects(new IntRect(6, 2, 9, 9)));
        Assert.False(s_rect.Intersects(new Rect(1, 5, 9, 9)) || s_int.Intersects(new IntRect(1, 5, 9, 9)));
    }

    [Fact]
    public void ClosestPointAndDistance()
    {
        Assert.Equal(new Float2(5, 4), s_rect.ClosestPointTo(new Float2(8, 8)));
        Assert.Equal(new Int2(5, 4), s_int.ClosestPointTo(new Int2(8, 8)));
        Assert.Equal((25f, 5f), (s_rect.GetSqrDistanceToPoint(new Float2(8, 8)), s_rect.GetDistanceToPoint(new Float2(8, 8))));
        Assert.Equal((25f, 5f), (s_int.GetSqrDistanceToPoint(new Int2(8, 8)), s_int.GetDistanceToPoint(new Int2(8, 8))));
        Assert.Equal(0f, s_rect.GetDistanceToPoint(new Float2(2, 3)));
    }

    [Fact]
    public void Growing()
    {
        Assert.Equal(new Rect(0, 2, 5, 9), s_rect.Encapsulating(new Float2(0, 9)));
        Assert.Equal(new IntRect(0, 2, 5, 9), s_int.Encapsulating(new Int2(0, 9)));
        Assert.Equal(new Rect(0, 0, 9, 4), s_rect.Encapsulating(new Rect(0, 0, 9, 1)));
        Assert.Equal(new IntRect(0, 0, 9, 4), s_int.Encapsulating(new IntRect(0, 0, 9, 1)));
        Assert.Equal(new Rect(0, 1, 6, 5), s_rect.Expanded(1));
        Assert.Equal(new IntRect(0, 1, 6, 5), s_int.Expanded(1));
        Assert.Equal(new Rect(0, 0, 6, 6), s_rect.Expanded(new Float2(1, 2)));
        Assert.Equal(new IntRect(0, 0, 6, 6), s_int.Expanded(new Int2(1, 2)));

        // Shrunk past nothing
        Assert.True(s_rect.IsValid() && s_int.IsValid());
        Assert.False(s_rect.Expanded(-2).IsValid() || s_int.Expanded(-2).IsValid());
        Assert.True(new Rect(1, 2, 1, 4).IsEmpty() && new IntRect(1, 2, 1, 4).IsEmpty());
        Assert.False(s_rect.IsEmpty() || s_int.IsEmpty());
    }
}
