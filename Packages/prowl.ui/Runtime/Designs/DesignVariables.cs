// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Threading;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

using Color = Prowl.Vector.Color;

namespace Prowl.Runtime.GUI.Designs;

/// <summary>How designed text turns {#key} tokens into the player's language, through whatever localisation the game uses.</summary>
public static class UILocalization
{
    private static Func<string, string> s_translate;
    private static int s_version;

    /// <summary>Gives the text for a key in the current language. Unset, or returning null, shows the key itself.</summary>
    public static Func<string, string> Translate
    {
        get => s_translate;
        set
        {
            s_translate = value;
            Refresh();
        }
    }

    /// <summary>Goes up on every <see cref="Refresh"/>, so text built from translations knows to build again.</summary>
    public static int Version => Volatile.Read(ref s_version);

    /// <summary>Call after the language changes or translations reload, so the text on screen translates again.</summary>
    public static void Refresh() => Interlocked.Increment(ref s_version);

    public static string Lookup(string key) => s_translate?.Invoke(key) ?? key;
}

/// <summary>Current variable values. Anything never set reads as its declared default.</summary>
public sealed class VariableStore
{
    private readonly Dictionary<string, object> _values = new();
    private readonly Dictionary<(string Node, string Text), (int Version, int Locale, DesignDocument Doc, string Result)> _templates = new();
    private readonly StringBuilder _builder = new();
    private int _version;

    public void Clear()
    {
        _values.Clear();
        _version++;
    }

    /// <summary>Marks every value as possibly changed, after defaults were edited, so templated text fills in again.</summary>
    public void Touch() => _version++;

    private readonly List<string> _forget = new();

    /// <summary>Drops the values of variables declared on a layer that is gone.</summary>
    public void Forget(string nodeId)
    {
        string prefix = nodeId + "/";
        _forget.Clear();
        foreach (var key in _values.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal)) _forget.Add(key);
        foreach (var key in _forget) _values.Remove(key);
        _forget.Clear();
        foreach (var key in _templates.Keys)
            if (key.Node == nodeId) _forget.Add(key.Text);
        foreach (var text in _forget) _templates.Remove((nodeId, text));
        _version++;
    }

    /// <summary>Finds a variable by name from a node: the nearest layer declaring it, then the document.</summary>
    public static (string key, Variable def) Find(DesignDocument doc, DesignNode node, string name)
    {
        if (string.IsNullOrEmpty(name)) return (null, null);
        for (var n = node; n != null; n = n.Parent)
            foreach (var v in n.Variables)
                if (v.Name == name) return (n.Id + "/" + name, v);
        foreach (var v in doc.Variables)
            if (v.Name == name) return ("/" + name, v);
        foreach (var v in doc.ComponentVariables)
            if (v.Name == name) return ("/" + name, v);
        return (null, null);
    }

    public object Get(DesignDocument doc, DesignNode node, string name)
    {
        var (key, def) = Find(doc, node, name);
        if (key == null) return null;
        return _values.TryGetValue(key, out var v) ? v : def.Default;
    }

    public void Set(DesignDocument doc, DesignNode node, string name, object value)
    {
        var (key, def) = Find(doc, node, name);
        if (key == null) return;
        Store(key, Coerce(value, def));
    }

    public void SetGlobal(string name, object value)
    {
        Store("/" + name, value);
    }

    // Text built from variables is only built again when one of them really changes
    private void Store(string key, object value)
    {
        if (_values.TryGetValue(key, out object old) && Equals(old, value)) return;
        _values[key] = value;
        _version++;
    }

    public object GetGlobal(DesignDocument doc, string name) => Get(doc, null, name);

    /// <summary>A value as the variable's type. Numbers keep any value: the range only bounds sliders and steps.</summary>
    public static object Coerce(object value, Variable def) => def.Type switch
    {
        VarType.Bool => Truthy(value),
        VarType.Text => Format(value),
        _ => Number(value),
    };

    public static bool Truthy(object v) => v switch
    {
        bool b => b,
        float f => f != 0,
        string s => s.Length > 0 && s != "0" && !s.Equals("false", StringComparison.OrdinalIgnoreCase),
        IConvertible c => Convert.ToDouble(c, CultureInfo.InvariantCulture) != 0,
        _ => false,
    };

    public static float Number(object v) => v switch
    {
        float f => f,
        bool b => b ? 1 : 0,
        string s when float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) => f,
        string => 0,
        IConvertible c => Convert.ToSingle(c, CultureInfo.InvariantCulture),
        _ => 0,
    };

    public static string Format(object v, string format = null) => v switch
    {
        float f => f.ToString(string.IsNullOrEmpty(format) ? "0.##" : format, CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        null => "",
        _ => v.ToString(),
    };

    /// <summary>
    /// Replaces {name} and {name:format} in text with variable values seen from <paramref name="node"/>, and {#key}
    /// with the key's text from <see cref="UILocalization"/>, whose own {name} placeholders fill in too.
    /// </summary>
    public string Template(DesignDocument doc, DesignNode node, string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('{') < 0) return text;
        string nodeId = node?.Id ?? "";
        int locale = UILocalization.Version;
        if (_templates.TryGetValue((nodeId, text), out var cached) && cached.Version == _version && cached.Locale == locale && ReferenceEquals(cached.Doc, doc)) return cached.Result;
        var sb = _builder.Clear();
        Append(sb, doc, node, text, true);
        string result = sb.ToString();
        _templates[(nodeId, text)] = (_version, locale, doc, result);
        return result;
    }

    private void Append(StringBuilder sb, DesignDocument doc, DesignNode node, string text, bool translate)
    {
        int i = 0;
        while (i < text.Length)
        {
            int open = text.IndexOf('{', i);
            int close = open < 0 ? -1 : text.IndexOf('}', open);
            if (open < 0 || close < 0)
            {
                sb.Append(text, i, text.Length - i);
                break;
            }
            sb.Append(text, i, open - i);
            string token = text.Substring(open + 1, close - open - 1);
            if (token.StartsWith('#'))
            {
                if (translate && token.Length > 1) Append(sb, doc, node, UILocalization.Lookup(token[1..]), false);
                else sb.Append(text, open, close - open + 1);
                i = close + 1;
                continue;
            }
            int colon = token.IndexOf(':');
            string name = colon < 0 ? token : token[..colon];
            var value = Get(doc, node, name);
            if (value == null) sb.Append(text, open, close - open + 1);
            else sb.Append(Format(value, colon < 0 ? null : token[(colon + 1)..]));
            i = close + 1;
        }
    }

    /// <summary>The value a binding gives its property right now.</summary>
    public object Evaluate(DesignDocument doc, DesignNode node, Binding binding)
    {
        var value = Get(doc, node, binding.Variable);
        if (value == null) return null;
        var type = Props.Info(binding.Prop).Type;
        switch (binding.Mode)
        {
            case BindMode.Toggle: return Truthy(value) ? binding.A : binding.B;
            case BindMode.Equals: return Format(value) == binding.Compare ? binding.A : binding.B;
            case BindMode.Range:
                float span = binding.InMax - binding.InMin;
                float t = span == 0 ? 0 : Math.Clamp((Number(value) - binding.InMin) / span, 0f, 1f);
                return Lerp(binding.A, binding.B, t);
            default:
                if (type == typeof(string)) return Format(value);
                if (type == typeof(bool)) return Truthy(value);
                if (type == typeof(float)) return Number(value);
                if (type == typeof(int)) return (int)Number(value);
                if (type == typeof(UnitValue)) return UnitValue.Pixels(Number(value));
                return null;
        }
    }

    private static object Lerp(object a, object b, float t) => (a, b) switch
    {
        (float x, float y) => x + (y - x) * t,
        (UnitValue x, UnitValue y) => UnitValue.Lerp(x, y, t),
        (Color x, Color y) => new Color(x.R + (y.R - x.R) * t, x.G + (y.G - x.G) * t, x.B + (y.B - x.B) * t, x.A + (y.A - x.A) * t),
        (Float4 x, Float4 y) => new Float4(x.X + (y.X - x.X) * t, x.Y + (y.Y - x.Y) * t, x.Z + (y.Z - x.Z) * t, x.W + (y.W - x.W) * t),
        _ => t < 0.5f ? a : b,
    };
}
