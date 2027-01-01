// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

namespace Prowl.Scribe;


internal class BinPacker
{
    private int _currentAtlasWidth;
    private int _currentAtlasHeight;
    private readonly List<AtlasNode> _skyline;

    public BinPacker(int initialWidth, int initialHeight)
    {
        _currentAtlasWidth = initialWidth;
        _currentAtlasHeight = initialHeight;
        _skyline = [new AtlasNode(0, 0, initialWidth)];
    }

    public void Clear(int newWidth, int newHeight)
    {
        _currentAtlasWidth = newWidth;
        _currentAtlasHeight = newHeight;
        _skyline.Clear();
        if (newWidth > 0 && newHeight > 0)
        {
            _skyline.Add(new AtlasNode(0, 0, newWidth));
        }
    }

    public bool TryPack(int rectWidth, int rectHeight, out int packedX, out int packedY)
    {
        packedX = 0;
        packedY = 0;

        int bestHeight = int.MaxValue;
        int bestWastage = int.MaxValue;
        int bestIndex = -1;
        (int X, int Y) bestPosition = (X: 0, Y: 0);

        // Try Best-Fit heuristic: minimize wasted area
        for (int i = 0; i < _skyline.Count; i++)
        {
            (int X, int Y) fit = RectangleFits(i, rectWidth, rectHeight);
            if (fit.Y == -1) continue;

            // Calculate horizontal wastage
            int wastage = 0;
            int x = _skyline[i].X;
            int widthLeft = rectWidth;
            int j = i;

            while (widthLeft > 0 && j < _skyline.Count)
            {
                wastage += Math.Max(0, _skyline[j].Y - fit.Y);
                widthLeft -= _skyline[j].Width;
                j++;
            }

            // Prefer lower Y, then less wastage
            if (fit.Y < bestHeight || fit.Y == bestHeight && wastage < bestWastage)
            {
                bestHeight = fit.Y;
                bestWastage = wastage;
                bestIndex = i;
                bestPosition = fit;
            }
        }

        if (bestIndex == -1)
            return false;

        AddRectangleToSkyline(bestIndex, bestPosition.X, bestPosition.Y, rectWidth, rectHeight);

        packedX = bestPosition.X;
        packedY = bestPosition.Y;
        return true;
    }

    private (int X, int Y) RectangleFits(int skylineNodeIndex, int width, int height)
    {
        int x = _skyline[skylineNodeIndex].X;

        // Check if rectangle would extend beyond right edge
        if (x + width > _currentAtlasWidth)
            return (-1, -1);

        int y = _skyline[skylineNodeIndex].Y;
        int widthLeft = width;
        int i = skylineNodeIndex;

        // Find the maximum Y coordinate across all nodes this rect would span
        while (widthLeft > 0 && i < _skyline.Count)
        {
            y = Math.Max(y, _skyline[i].Y);

            // Check if rectangle would extend beyond top edge
            if (y + height > _currentAtlasHeight)
                return (-1, -1);

            widthLeft -= _skyline[i].Width;
            i++;
        }

        // Make sure we covered the entire width
        return widthLeft <= 0 ? (x, y) : (-1, -1);
    }

    private void AddRectangleToSkyline(int skylineNodeIndex, int x, int y, int width, int height)
    {
        // First, handle the node at the left edge
        if (_skyline[skylineNodeIndex].X < x)
        {
            // Split the first node
            AtlasNode left = _skyline[skylineNodeIndex];
            int oldWidth = left.Width;
            int leftX = left.X;
            int originalY = left.Y;

            _skyline[skylineNodeIndex] = new AtlasNode(leftX, originalY, x - leftX);
            _skyline.Insert(skylineNodeIndex + 1,
                new AtlasNode(x, originalY, oldWidth - (x - leftX)));
            skylineNodeIndex++;

            //int oldWidth = skyline[skylineNodeIndex].Width;
            //skyline[skylineNodeIndex] = new AtlasNode(
            //    skyline[skylineNodeIndex].X,
            //    skyline[skylineNodeIndex].Y,
            //    x - skyline[skylineNodeIndex].X);
            //skyline.Insert(skylineNodeIndex + 1, new AtlasNode(x, y, oldWidth - (x - skyline[skylineNodeIndex].X)));
            //skylineNodeIndex++;
        }

        // Remove or modify nodes that are completely or partially covered
        int currentIndex = skylineNodeIndex;
        while (currentIndex < _skyline.Count && _skyline[currentIndex].X < x + width)
        {
            if (_skyline[currentIndex].X + _skyline[currentIndex].Width <= x + width)
            {
                // Completely covered - remove it
                _skyline.RemoveAt(currentIndex);
            }
            else
            {
                // Partially covered - shrink it
                int newX = x + width;
                int newWidth = _skyline[currentIndex].X + _skyline[currentIndex].Width - newX;
                _skyline[currentIndex] = new AtlasNode(newX, _skyline[currentIndex].Y, newWidth);
                break;
            }
        }

        // Add the new skyline segment
        _skyline.Insert(currentIndex, new AtlasNode(x, y + height, width));

        // Merge adjacent segments with the same height
        MergeSkylineNodes();
    }

    private void MergeSkylineNodes()
    {
        for (int i = 0; i < _skyline.Count - 1;)
        {
            if (_skyline[i].Y == _skyline[i + 1].Y)
            {
                // Merge the nodes
                _skyline[i] = new AtlasNode(
                    _skyline[i].X,
                    _skyline[i].Y,
                    _skyline[i].Width + _skyline[i + 1].Width);
                _skyline.RemoveAt(i + 1);
            }
            else
            {
                i++;
            }
        }
    }
}
