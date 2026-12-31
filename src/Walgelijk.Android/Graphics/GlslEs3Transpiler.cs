using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Walgelijk.Android;

public enum UniformDefaultKind : byte
{
    Float,
    Int,
    Vec2,
    Vec3,
    Vec4
}

/// <summary>
/// Zero-boxing struct representing a uniform's default value (from a GLSL 330 inline initializer
/// or implicit zero default) so shared GLSL ES 3.00 programs reset un-overridden uniforms cleanly.
/// </summary>
public readonly struct UniformDefault
{
    public readonly string Name;
    public readonly UniformDefaultKind Kind;
    public readonly int IntValue;
    public readonly float X;
    public readonly float Y;
    public readonly float Z;
    public readonly float W;

    public UniformDefault(string name, int intValue)
    {
        Name = name;
        Kind = UniformDefaultKind.Int;
        IntValue = intValue;
    }

    public UniformDefault(string name, float x)
    {
        Name = name;
        Kind = UniformDefaultKind.Float;
        X = x;
    }

    public UniformDefault(string name, UniformDefaultKind kind, float x, float y, float z = 0f, float w = 0f)
    {
        Name = name;
        Kind = kind;
        X = x;
        Y = y;
        Z = z;
        W = w;
    }
}

/// <summary>
/// Transpiles desktop GLSL 330 core shaders used by Walgelijk and MIR into strict GLSL ES 3.00 (#version 300 es).
/// </summary>
public static partial class GlslEs3Transpiler
{
    private static readonly Regex VersionRegex = new(@"^\s*#version\s+\d+(\s+\w+)?\s*$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex UniformDeclRegex = new(
        @"^(\s*uniform\s+(float|int|vec2|vec3|vec4)\s+([A-Za-z_][A-Za-z0-9_]*))(?:\s*=\s*([^;]+))?\s*;",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static string Transpile(string source, bool isFragment, out List<UniformDefault> defaults)
    {
        defaults = new List<UniformDefault>();
        if (string.IsNullOrWhiteSpace(source))
            return source;

        // Normalize line endings
        string code = source.Replace("\r\n", "\n");

        // 1. Strip any existing #version directive
        code = VersionRegex.Replace(code, string.Empty).TrimStart();

        // 2. Extract all non-array scalar/vector uniform defaults & strip inline initializers (illegal in GLSL ES 3.00)
        var extracted = defaults;
        code = UniformDeclRegex.Replace(code, m =>
        {
            string decl = m.Groups[1].Value;
            string type = m.Groups[2].Value;
            string name = m.Groups[3].Value;
            bool hasInit = m.Groups[4].Success;

            if (hasInit)
            {
                string expr = m.Groups[4].Value.Trim();
                if (TryParseDefault(name, type, expr, out var parsed))
                    extracted.Add(parsed);
                else
                    extracted.Add(CreateZeroDefault(name, type));
            }
            else
            {
                extracted.Add(CreateZeroDefault(name, type));
            }

            return decl + ";";
        });

        if (isFragment)
        {
            code = FixFragmentStrictTyping(code);
        }

        // 3. Prepend #version 300 es and precision qualifiers
        var sb = new StringBuilder(code.Length + 128);
        sb.Append("#version 300 es\n");
        if (isFragment)
        {
            sb.Append("precision highp float;\n");
            sb.Append("precision highp int;\n");
            sb.Append("precision highp sampler2D;\n");
        }
        else
        {
            sb.Append("precision highp float;\n");
            sb.Append("precision highp int;\n");
        }
        sb.Append(code);
        return sb.ToString();
    }

    private static string FixFragmentStrictTyping(string code)
    {
        // Fix #define integer constants used in float expressions
        code = code.Replace("#define FOREGROUND_WITHOUT_DECALS 1", "#define FOREGROUND_WITHOUT_DECALS 1.0");
        code = code.Replace("#define THRESHOLD 1", "#define THRESHOLD 1.0");

        // Fix double unary plus typo in bodypart.frag
        code = code.Replace("0.23 + + SMOOTH_EDGE", "0.23 + SMOOTH_EDGE");

        // Emulate Desktop GL_CLAMP_TO_BORDER (transparent border) for bodypart.frag slashTex sampling
        // so GL_CLAMP_TO_EDGE never produces red streak edge artifacts across character bodies
        code = code.Replace(
            "vec4 sampled = texture(slashTex, slashUv);",
            "vec4 sampled = (slashUv.x < 0.0 || slashUv.x > 1.0 || slashUv.y < 0.0 || slashUv.y > 1.0) ? vec4(0.0) : texture(slashTex, slashUv);");

        // Fix ivec2 textureSize assigned directly to vec2 (DrawingMaterialCreator / AlphaClipDrawMat)
        code = Regex.Replace(code, @"\bvec2\s+size\s*=\s*textureSize\(([^;]+)\);", "vec2 size = vec2(textureSize($1));");

        // Fix ivec2 texSize arithmetic in apparel.frag, bodypart.frag, blur.frag
        code = code.Replace("vec2(texSize.x / float(texSize.y), 1)", "vec2(float(texSize.x) / float(texSize.y), 1.0)");
        code = code.Replace("2.0 / max(texSize.x, texSize.y)", "2.0 / float(max(texSize.x, texSize.y))");
        code = code.Replace("vec2 offset = 1.0 / texSize;", "vec2 offset = 1.0 / vec2(texSize);");

        // Fix local variables shadowing built-in min/max in getSlicedUv (SimpleDrawing / AlphaClipDrawMat)
        if (code.Contains("vec2 min = p * ratio;"))
        {
            code = code.Replace("vec2 min = p * ratio;", "vec2 _uvMin = p * ratio;");
            code = code.Replace("vec2 max = (p - 1.0) * ratio + 1.0;", "vec2 _uvMax = (p - 1.0) * ratio + 1.0;");
            code = code.Replace("max.x) : min.x", "_uvMax.x) : _uvMin.x");
            code = code.Replace("max.y) : min.y", "_uvMax.y) : _uvMin.y");
        }

        // Fix float variable initializations with bare integer literals (e.g. float g = 0; float weight = 0; float accDepth = 100000;)
        code = Regex.Replace(code, @"\b(float\s+[A-Za-z_][A-Za-z0-9_]*\s*=\s*)(-?\d+)(\s*;)", "$1$2.0$3");

        // Fix float component assignments to bare int 0 or 1 (e.g., color.a = 1; skin.a = 1; bg.a = 1;)
        code = Regex.Replace(code, @"(\.[rgbaXYZWxyzw]{1,4}\s*=\s*)(-?\d+)(\s*;)", "$1$2.0$3");

        // clamp(..., 0, 1) / clamp(1-thickness, 0, 1) / clamp(roundedness, 0, ...)
        code = code.Replace("clamp(1-thickness, 0, 1)", "clamp(1.0 - thickness, 0.0, 1.0)");
        code = code.Replace("clamp(skin.r * 1.2, 0, 1)", "clamp(skin.r * 1.2, 0.0, 1.0)");
        code = Regex.Replace(code, @"clamp\(([^,]+),\s*0,\s*min\(([^)]+)\)\s*/\s*2\)", "clamp($1, 0.0, min($2) / 2.0)");

        // fwidth(...) / 2
        code = Regex.Replace(code, @"(fwidth\([^)]+\)\)?)\s*/\s*2\b", "$1 / 2.0");

        // smoothstep(0, ...)
        code = code.Replace("smoothstep(0, SMOOTH_EDGE", "smoothstep(0.0, SMOOTH_EDGE");

        // max / min / mod with integer literals alongside floats
        code = code.Replace("max(1, magn * 4)", "max(1.0, magn * 4.0)");
        code = code.Replace("max(columns, 1)", "max(columns, 1.0)");
        code = code.Replace("max(rows, 1)", "max(rows, 1.0)");
        code = code.Replace("min(slashDepth, 1)", "min(slashDepth, 1.0)");
        code = code.Replace("mod(tUv.x + time, 1)", "mod(tUv.x + time, 1.0)");
        code = code.Replace("mod(x / PI - 0.5, 2) - 1) * 2 - 1", "mod(x / PI - 0.5, 2.0) - 1.0) * 2.0 - 1.0");
        code = code.Replace("max(cameraTransform.z * 3, 2)", "max(cameraTransform.z * 3.0, 2.0)");

        // Specific float * int / int - float expressions across MIR & Walgelijk shaders
        code = code.Replace("polar * 2,", "polar * 2.0,");
        code = code.Replace("polar * 8,", "polar * 8.0,");
        code = code.Replace("polar * 17,", "polar * 17.0,");
        code = code.Replace("polar * 4,", "polar * 4.0,");
        code = code.Replace("* 3;", "* 3.0;");
        code = code.Replace("obj * 16 * scl", "obj * 16.0 * scl");
        code = code.Replace("obj * 8 * scl", "obj * 8.0 * scl");
        code = code.Replace("obj * 7 * scl", "obj * 7.0 * scl");
        code = code.Replace("obj * 5 * scl", "obj * 5.0 * scl");
        code = code.Replace("1 - voronoi2d(", "1.0 - voronoi2d(");
        code = code.Replace("1 - smoothstep(", "1.0 - smoothstep(");
        code = code.Replace("(1 - uv.y)", "(1.0 - uv.y)");
        code = code.Replace("p = abs(p - 0.5) * 2 * ab;", "p = abs(p - 0.5) * 2.0 * ab;");
        code = code.Replace("sdEllipse(uv, scale) * 2,", "sdEllipse(uv, scale) * 2.0,");
        code = code.Replace("? 1 : 0;", "? 1.0 : 0.0;");
        code = code.Replace("? 0 : 1);", "? 0.0 : 1.0);");
        code = code.Replace("-outlineWidth + aa, d) : 0;", "-outlineWidth + aa, d) : 0.0;");
        code = code.Replace("< 1 ? 0 :", "< 1.0 ? 0.0 :");
        code = code.Replace("getGrid(b.x, 5 * i)", "getGrid(b.x, float(5 * i))");
        code = code.Replace("getGrid(-b.y, 5 * i)", "getGrid(-b.y, float(5 * i))");
        code = code.Replace("max(x, y) / (i * i)", "max(x, y) / float(i * i)");

        return code;
    }

    private static UniformDefault CreateZeroDefault(string name, string glslType) => glslType switch
    {
        "int" => new UniformDefault(name, 0),
        "vec2" => new UniformDefault(name, UniformDefaultKind.Vec2, 0f, 0f),
        "vec3" => new UniformDefault(name, UniformDefaultKind.Vec3, 0f, 0f, 0f),
        "vec4" => new UniformDefault(name, UniformDefaultKind.Vec4, 0f, 0f, 0f, 0f),
        _ => new UniformDefault(name, 0f)
    };

    private static bool TryParseDefault(string name, string glslType, string expr, out UniformDefault value)
    {
        value = default;
        try
        {
            switch (glslType)
            {
                case "float":
                    if (float.TryParse(expr, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                    {
                        value = new UniformDefault(name, f);
                        return true;
                    }
                    break;
                case "int":
                    if (int.TryParse(expr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                    {
                        value = new UniformDefault(name, iv);
                        return true;
                    }
                    break;
                case "vec2":
                {
                    var nums = ParseVectorComponents(expr, 2);
                    if (nums != null) { value = new UniformDefault(name, UniformDefaultKind.Vec2, nums[0], nums[1]); return true; }
                    break;
                }
                case "vec3":
                {
                    var nums = ParseVectorComponents(expr, 3);
                    if (nums != null) { value = new UniformDefault(name, UniformDefaultKind.Vec3, nums[0], nums[1], nums[2]); return true; }
                    break;
                }
                case "vec4":
                {
                    var nums = ParseVectorComponents(expr, 4);
                    if (nums != null) { value = new UniformDefault(name, UniformDefaultKind.Vec4, nums[0], nums[1], nums[2], nums[3]); return true; }
                    break;
                }
            }
        }
        catch
        {
            // Ignore unparseable defaults
        }
        return false;
    }

    private static float[]? ParseVectorComponents(string expr, int count)
    {
        int start = expr.IndexOf('(');
        int end = expr.LastIndexOf(')');
        if (start < 0 || end <= start) return null;

        string inner = expr.Substring(start + 1, end - start - 1);
        string[] parts = inner.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float single))
        {
            var res = new float[count];
            Array.Fill(res, single);
            return res;
        }
        if (parts.Length != count) return null;

        var result = new float[count];
        for (int i = 0; i < count; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]))
                return null;
        }
        return result;
    }
}
