using System;

namespace Prowl.Runtime;

/// <summary>Hides a field from the inspector but keeps it serialized.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class HideInInspectorAttribute : Attribute { }

/// <summary>Draws a float/int field as a slider with min/max range.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class RangeAttribute : Attribute
{
    public float Min { get; }
    public float Max { get; }
    public RangeAttribute(float min, float max) { Min = min; Max = max; }

    public static object Clamp(object? value, RangeAttribute range, Type type)
     => type == typeof(float)
     ? (object)Math.Clamp((float)(value ?? 0f), range.Min, range.Max)
     : (object)Math.Clamp((int)(value ?? 0), (int)MathF.Round(range.Min), (int)MathF.Round(range.Max));

}

/// <summary>Draws a header label above the field in the inspector.</summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = true)]
public class HeaderAttribute : Attribute
{
    public string Text { get; }
    public HeaderAttribute(string text) => Text = text;
}

/// <summary>Adds vertical spacing before the field in the inspector.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class SpaceAttribute : Attribute
{
    public float Height { get; }
    public SpaceAttribute(float height = 8f) => Height = height;
}

/// <summary>Shows a tooltip when hovering the field label.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class TooltipAttribute : Attribute
{
    public string Text { get; }
    public TooltipAttribute(string text) => Text = text;
}

/// <summary>Makes the field read-only in the inspector.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class ReadOnlyAttribute : Attribute { }

/// <summary>Draws a button in the inspector that calls this method when clicked.</summary>
[AttributeUsage(AttributeTargets.Method)]
public class ButtonAttribute : Attribute
{
    public string? Label { get; }
    public ButtonAttribute(string? label = null) => Label = label;
}

/// <summary>Only shows the field when the named bool field/property is true.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class ShowIfAttribute : Attribute
{
    public string ConditionMember { get; }
    public ShowIfAttribute(string conditionMember) => ConditionMember = conditionMember;
}

/// <summary>Greys the field out (visible but not editable) unless the named bool
/// field/property is true. Use for values only meaningful behind an enabling toggle.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class EnableIfAttribute : Attribute
{
    public string ConditionMember { get; }
    public EnableIfAttribute(string conditionMember) => ConditionMember = conditionMember;
}

/// <summary>Overrides the display name the inspector shows for a field or an enum member,
/// without renaming the code symbol (e.g. keep an API-parity enum name but show "None").</summary>
[AttributeUsage(AttributeTargets.Field)]
public class InspectorNameAttribute : Attribute
{
    /// <summary>
    /// The name shown in the inspector, or <c>null</c> to use the nicified member name. When <see cref="LocalizationKey"/> is set,
    /// this is the fallback used if the key has no translation.
    /// </summary>
    public string? DisplayName { get; }

    /// <summary>An optional localization key the editor translates to get the displayed name, in preference to <see cref="DisplayName"/>.</summary>
    public string? LocalizationKey { get; set; }

    /// <summary>Overrides the inspector display name with a localization key only, as in <c>[InspectorName(LocalizationKey = "...")]</c>.</summary>
    public InspectorNameAttribute() { }

    /// <summary>Overrides the inspector display name of the field or enum member this is applied to.</summary>
    /// <param name="displayName">The name to show in the inspector.</param>
    public InspectorNameAttribute(string displayName) => DisplayName = displayName;
}

/// <summary>Draws a string field as a multi-line text area.</summary>
[AttributeUsage(AttributeTargets.Field)]
public class TextAreaAttribute : Attribute
{
    public int MinLines { get; }
    public int MaxLines { get; }
    public TextAreaAttribute(int minLines = 3, int maxLines = 5) { MinLines = minLines; MaxLines = maxLines; }
}

/// <summary>
/// Organizes a Component in the Add Component menu.
/// Path uses '/' for categories, e.g. "Physics/Rigidbody".
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class AddComponentMenuAttribute : Attribute
{
    public string Path { get; }
    public string Icon { get; }
    public AddComponentMenuAttribute(string path, string icon = "") { Path = path; Icon = icon; }
}
