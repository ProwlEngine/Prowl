using System;
using System.Collections.Generic;

using Prowl.Vector;

using Color = Prowl.Vector.Color;

namespace Prowl.Quill;

/// <summary>
/// Provides methods for rendering parsed SVG elements to a Canvas.
/// </summary>
public static class SVGRenderer
{
    /// <summary>
    /// The current color used when SVG elements specify "currentColor".
    /// </summary>
    public static Color32 CurrentColor { get; set; } = Color.White;

    /// <summary>
    /// When true, outputs debug information during rendering.
    /// </summary>
    public static bool Debug { get; set; }

    /// <summary>
    /// Draws an SVG element and all its children to a canvas at the specified position.
    /// </summary>
    /// <param name="canvas">The canvas to draw to.</param>
    /// <param name="position">The position offset for rendering.</param>
    /// <param name="svgElement">The root SVG element to render.</param>
    public static void DrawToCanvas(Canvas canvas, Float2 position, SvgElement svgElement)
    {
        List<SvgElement> elements = svgElement.Flatten();
        canvas.SaveState();

        for (int i = 0; i < elements.Count; i++)
        {
            SvgElement element = elements[i];

            SetState(canvas, element);

            if (element is SvgPathElement pathElement)
                DrawPath(canvas, position, pathElement);
            else if (element is SvgCircleElement circleElement)
                DrawCircle(canvas, position, circleElement);
            else if (element is SvgRectElement rectElement)
                DrawRect(canvas, position, rectElement);
            else if (element is SvgLineElement lineElement)
                DrawLine(canvas, position, lineElement);
            else if (element is SvgEllipseElement ellipseElement)
                DrawEllipse(canvas, position, ellipseElement);
            else if (element is SvgPolylineElement polylineElement)
                DrawPolyline(canvas, position, polylineElement);
            else if (element is SvgPolygonElement polygonElement)
                DrawPolygon(canvas, position, polygonElement);
        }

        canvas.RestoreState();
        Debug = false;
    }

    static void SetState(Canvas canvas, SvgElement pathElement)
    {
        switch (pathElement.StrokeType)
        {
            case SvgElement.ColorType.specific:
                canvas.SetStrokeColor(pathElement.Stroke);
                break;
            case SvgElement.ColorType.currentColor:
                canvas.SetStrokeColor(CurrentColor);
                break;
        }
        switch (pathElement.FillType)
        {
            case SvgElement.ColorType.specific:
                canvas.SetFillColor(pathElement.Fill);
                break;
            case SvgElement.ColorType.currentColor:
                canvas.SetFillColor(CurrentColor);
                break;
        }

        canvas.SetStrokeWidth(pathElement.StrokeWidth);
    }

    static void DrawPath(Canvas canvas, Float2 position, SvgPathElement element)
    {
        if (element.DrawCommands == null)
            return;

        if (element.FillType != SvgElement.ColorType.none)
        {
            DrawElement(canvas, element, position);
            canvas.FillComplexAA();
        }

        if (element.StrokeType != SvgElement.ColorType.none)
        {
            DrawElement(canvas, element, position);
            canvas.Stroke();
        }
    }

    static void DrawElement(Canvas canvas, SvgPathElement element, Float2 position)
    {
        canvas.BeginPath();
        Float2 lastControlPoint = Float2.Zero;

        for (int i = 0; i < element.DrawCommands.Length; i++)
        {
            DrawCommand cmd = element.DrawCommands[i];
            Float2 currentPoint = i == 0 ? position : canvas.CurrentPoint;
            Float2 offset = cmd.Relative ? currentPoint : position;

            // A smooth curve only mirrors the control point of a curve of its own kind right before it.
            DrawType previous = i == 0 ? DrawType.MoveTo : element.DrawCommands[i - 1].Type;
            bool mirrors = cmd.Type switch
            {
                DrawType.SmoothCubicCurveTo => previous is DrawType.CubicCurveTo or DrawType.SmoothCubicCurveTo,
                DrawType.SmoothQuadraticCurveTo => previous is DrawType.QuadraticCurveTo or DrawType.SmoothQuadraticCurveTo,
                _ => false,
            };
            Float2 cp = mirrors ? ReflectPoint(canvas.CurrentPoint, lastControlPoint) : canvas.CurrentPoint;
            if (Debug)
                Console.WriteLine($"[{i}]{offset} cmd:{cmd}");

            switch (cmd.Type)
            {
                case DrawType.MoveTo:
                    canvas.MoveTo(offset.X + cmd.Param[0], offset.Y + cmd.Param[1]);
                    break;
                case DrawType.LineTo:
                    canvas.LineTo(offset.X + cmd.Param[0], offset.Y + cmd.Param[1]);
                    break;
                case DrawType.HorizontalLineTo:
                    canvas.LineTo(offset.X + cmd.Param[0], canvas.CurrentPoint.Y);
                    break;
                case DrawType.VerticalLineTo:
                    canvas.LineTo(canvas.CurrentPoint.X, offset.Y + cmd.Param[0]);
                    break;
                case DrawType.QuadraticCurveTo:
                    canvas.QuadraticCurveTo(offset.X + cmd.Param[0], offset.Y + cmd.Param[1], offset.X + cmd.Param[2], offset.Y + cmd.Param[3]);
                    lastControlPoint = new Float2(offset.X + cmd.Param[0], offset.Y + cmd.Param[1]);
                    break;
                case DrawType.SmoothQuadraticCurveTo:
                    canvas.QuadraticCurveTo(cp.X, cp.Y, offset.X + cmd.Param[0], offset.Y + cmd.Param[1]);
                    lastControlPoint = cp;
                    break;
                case DrawType.CubicCurveTo:
                    canvas.BezierCurveTo(offset.X + cmd.Param[0], offset.Y + cmd.Param[1], offset.X + cmd.Param[2], offset.Y + cmd.Param[3], offset.X + cmd.Param[4], offset.Y + cmd.Param[5]);
                    lastControlPoint = new Float2(offset.X + cmd.Param[2], offset.Y + cmd.Param[3]);
                    break;
                case DrawType.SmoothCubicCurveTo:
                    canvas.BezierCurveTo(cp.X, cp.Y, offset.X + cmd.Param[0], offset.Y + cmd.Param[1], offset.X + cmd.Param[2], offset.Y + cmd.Param[3]);
                    lastControlPoint = new Float2(offset.X + cmd.Param[0], offset.Y + cmd.Param[1]);
                    break;
                case DrawType.ArcTo:
                    canvas.EllipticalArcTo(cmd.Param[0], cmd.Param[1], cmd.Param[2], cmd.Param[3] != 0, cmd.Param[4] != 0, offset.X + cmd.Param[5], offset.Y + cmd.Param[6]);
                    break;
                case DrawType.ClosePath:
                    canvas.ClosePath();
                    break;
            }
        }
    }

    static Float2 ReflectPoint(Float2 mirrorPoint, Float2 inputPoint)
    {
        return 2 * mirrorPoint - inputPoint;
    }

    static void DrawCircle(Canvas canvas, Float2 position, SvgCircleElement element)
    {
        Float2 pos = position + new Float2(element.Cx, element.Cy);

        canvas.Circle(pos.X, pos.Y, element.R);

        if (element.FillType != SvgElement.ColorType.none)
            canvas.Fill();

        if (element.StrokeType != SvgElement.ColorType.none)
            canvas.Stroke();
    }

    static void DrawRect(Canvas canvas, Float2 position, SvgRectElement element)
    {
        Float2 pos = position + element.Pos;
        Float2 size = element.Size;
        bool rounded = element.Radius.X != 0;

        if (element.FillType != SvgElement.ColorType.none)
        {
            if (rounded)
                canvas.RoundedRect(pos.X, pos.Y, size.X, size.Y, element.Radius.X);
            else
                canvas.Rect(pos.X, pos.Y, size.X, size.Y);
            canvas.FillComplexAA();
        }

        if (element.StrokeType != SvgElement.ColorType.none)
        {
            if (rounded)
                canvas.RoundedRect(pos.X, pos.Y, size.X, size.Y, element.Radius.X);
            else
                canvas.Rect(pos.X, pos.Y, size.X, size.Y);
            canvas.Stroke();
        }
    }

    static void DrawLine(Canvas canvas, Float2 position, SvgLineElement element)
    {
        if (element.StrokeType == SvgElement.ColorType.none)
            return;

        canvas.BeginPath();
        canvas.MoveTo(position.X + element.X1, position.Y + element.Y1);
        canvas.LineTo(position.X + element.X2, position.Y + element.Y2);
        canvas.Stroke();
    }

    static void DrawEllipse(Canvas canvas, Float2 position, SvgEllipseElement element)
    {
        float cx = position.X + element.Cx;
        float cy = position.Y + element.Cy;

        if (element.FillType != SvgElement.ColorType.none)
        {
            canvas.BeginPath();
            canvas.Ellipse(cx, cy, element.Rx, element.Ry);
            canvas.FillComplexAA();
        }

        if (element.StrokeType != SvgElement.ColorType.none)
        {
            canvas.BeginPath();
            canvas.Ellipse(cx, cy, element.Rx, element.Ry);
            canvas.Stroke();
        }
    }

    static void DrawPolyline(Canvas canvas, Float2 position, SvgPolylineElement element)
    {
        DrawPoly(canvas, position, element.Points, element, false);
    }

    static void DrawPolygon(Canvas canvas, Float2 position, SvgPolygonElement element)
    {
        DrawPoly(canvas, position, element.Points, element, true);
    }

    static void DrawPoly(Canvas canvas, Float2 position, Float2[] points, SvgElement element, bool closed)
    {
        if (points == null || points.Length == 0)
            return;

        if (element.FillType != SvgElement.ColorType.none)
        {
            canvas.BeginPath();
            canvas.MoveTo(position.X + points[0].X, position.Y + points[0].Y);
            for (int i = 1; i < points.Length; i++)
                canvas.LineTo(position.X + points[i].X, position.Y + points[i].Y);
            if (closed)
                canvas.ClosePath();
            canvas.FillComplexAA();
        }

        if (element.StrokeType != SvgElement.ColorType.none)
        {
            canvas.BeginPath();
            canvas.MoveTo(position.X + points[0].X, position.Y + points[0].Y);
            for (int i = 1; i < points.Length; i++)
                canvas.LineTo(position.X + points[i].X, position.Y + points[i].Y);
            if (closed)
                canvas.ClosePath();
            canvas.Stroke();
        }
    }
}
