// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Drawing;

namespace Prowl.Echo.Formatters;

/// <summary>Saves a <see cref="Color"/> as its packed ARGB value, since its own fields are private.</summary>
internal sealed class DrawingColorFormat : ISerializationFormat
{
    public bool CanHandle(Type type) => type == typeof(Color);

    public EchoObject Serialize(Type? targetType, object value, SerializationContext context)
    {
        if (value is Color color)
            return new EchoObject(color.ToArgb());

        throw new NotSupportedException($"Type '{value.GetType()}' is not supported by DrawingColorFormat.");
    }

    public object? Deserialize(EchoObject value, Type targetType, SerializationContext context)
    {
        if (value.TagType != EchoType.Int)
            throw new Exception($"Expected Int type for Color, got {value.TagType}");

        return Color.FromArgb(value.IntValue);
    }
}