using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Walgelijk.Android;

/// <summary>
/// Direct P/Invoke bindings to Android's native OpenGL ES 3.0 library (libGLESv3.so).
/// Avoids JNI overhead and Java.Nio.Buffer allocations on every draw call.
/// </summary>
internal static unsafe class GL30
{
    private const string Lib = "libGLESv3.so";

    // Primitives
    public const int GL_POINTS = 0x0000;
    public const int GL_LINES = 0x0001;
    public const int GL_LINE_LOOP = 0x0002;
    public const int GL_LINE_STRIP = 0x0003;
    public const int GL_TRIANGLES = 0x0004;
    public const int GL_TRIANGLE_STRIP = 0x0005;
    public const int GL_TRIANGLE_FAN = 0x0006;

    // Clear masks
    public const int GL_DEPTH_BUFFER_BIT = 0x00000100;
    public const int GL_STENCIL_BUFFER_BIT = 0x00000400;
    public const int GL_COLOR_BUFFER_BIT = 0x00004000;

    // Capabilities
    public const int GL_CULL_FACE = 0x0B44;
    public const int GL_DEPTH_TEST = 0x0B71;
    public const int GL_STENCIL_TEST = 0x0B90;
    public const int GL_BLEND = 0x0BE2;
    public const int GL_SCISSOR_TEST = 0x0C11;

    // CullFace
    public const int GL_BACK = 0x0405;

    // Stencil
    public const int GL_EQUAL = 0x0202;
    public const int GL_NOTEQUAL = 0x0205;
    public const int GL_ALWAYS = 0x0207;
    public const int GL_KEEP = 0x1E00;
    public const int GL_REPLACE = 0x1E01;

    // Blend factors & equations
    public const int GL_ZERO = 0;
    public const int GL_ONE = 1;
    public const int GL_SRC_COLOR = 0x0300;
    public const int GL_ONE_MINUS_SRC_COLOR = 0x0301;
    public const int GL_SRC_ALPHA = 0x0302;
    public const int GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    public const int GL_DST_ALPHA = 0x0304;
    public const int GL_ONE_MINUS_DST_ALPHA = 0x0305;
    public const int GL_DST_COLOR = 0x0306;
    public const int GL_ONE_MINUS_DST_COLOR = 0x0307;

    public const int GL_FUNC_ADD = 0x8006;
    public const int GL_MIN = 0x8007;
    public const int GL_MAX = 0x8008;
    public const int GL_FUNC_SUBTRACT = 0x800A;

    // Data types
    public const int GL_UNSIGNED_BYTE = 0x1401;
    public const int GL_INT = 0x1404;
    public const int GL_UNSIGNED_INT = 0x1405;
    public const int GL_FLOAT = 0x1406;
    public const int GL_UNSIGNED_INT_24_8 = 0x84FA;

    // Textures
    public const int GL_TEXTURE_2D = 0x0DE1;
    public const int GL_TEXTURE_EXTERNAL_OES = 0x8D65;
    public const int GL_TEXTURE0 = 0x84C0;
    public const int GL_TEXTURE_MAG_FILTER = 0x2800;
    public const int GL_TEXTURE_MIN_FILTER = 0x2801;
    public const int GL_TEXTURE_WRAP_S = 0x2802;
    public const int GL_TEXTURE_WRAP_T = 0x2803;
    public const int GL_NEAREST = 0x2600;
    public const int GL_LINEAR = 0x2601;
    public const int GL_LINEAR_MIPMAP_LINEAR = 0x2703;
    public const int GL_REPEAT = 0x2901;
    public const int GL_CLAMP_TO_EDGE = 0x812F;
    public const int GL_MIRRORED_REPEAT = 0x8370;

    // Pixel formats
    public const int GL_RGBA = 0x1908;
    public const int GL_RGBA8 = 0x8058;
    public const int GL_RGBA16F = 0x881A;
    public const int GL_DEPTH_STENCIL = 0x84F9;
    public const int GL_DEPTH24_STENCIL8 = 0x88F0;

    // Framebuffers
    public const int GL_FRAMEBUFFER = 0x8D40;
    public const int GL_READ_FRAMEBUFFER = 0x8CA8;
    public const int GL_DRAW_FRAMEBUFFER = 0x8CA9;
    public const int GL_FRAMEBUFFER_BINDING = 0x8CA6;
    public const int GL_COLOR_ATTACHMENT0 = 0x8CE0;
    public const int GL_DEPTH_STENCIL_ATTACHMENT = 0x821A;
    public const int GL_FRAMEBUFFER_COMPLETE = 0x8CD5;

    // Buffers
    public const int GL_ARRAY_BUFFER = 0x8892;
    public const int GL_ELEMENT_ARRAY_BUFFER = 0x8893;
    public const int GL_STATIC_DRAW = 0x88E4;
    public const int GL_DYNAMIC_DRAW = 0x88E8;

    // Shaders
    public const int GL_FRAGMENT_SHADER = 0x8B30;
    public const int GL_VERTEX_SHADER = 0x8B31;
    public const int GL_COMPILE_STATUS = 0x8B81;
    public const int GL_LINK_STATUS = 0x8B82;
    public const int GL_INFO_LOG_LENGTH = 0x8B84;

    // GetString / GetInteger
    public const int GL_VENDOR = 0x1F00;
    public const int GL_RENDERER = 0x1F01;
    public const int GL_VERSION = 0x1F02;
    public const int GL_EXTENSIONS = 0x1F03;
    public const int GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS = 0x8B4D;

    // State
    [DllImport(Lib)] public static extern int glGetError();
    [DllImport(Lib)] public static extern byte* glGetString(int name);
    [DllImport(Lib)] public static extern void glGetIntegerv(int pname, out int data);
    [DllImport(Lib)] public static extern void glEnable(int cap);
    [DllImport(Lib)] public static extern void glDisable(int cap);
    [DllImport(Lib)] public static extern void glViewport(int x, int y, int width, int height);
    [DllImport(Lib)] public static extern void glScissor(int x, int y, int width, int height);
    [DllImport(Lib)] public static extern void glCullFace(int mode);
    [DllImport(Lib)] public static extern void glColorMask(byte r, byte g, byte b, byte a);
    [DllImport(Lib)] public static extern void glClearColor(float r, float g, float b, float a);
    [DllImport(Lib)] public static extern void glClearDepthf(float d);
    [DllImport(Lib)] public static extern void glClearStencil(int s);
    [DllImport(Lib)] public static extern void glClear(int mask);
    [DllImport(Lib)] public static extern void glStencilMask(uint mask);
    [DllImport(Lib)] public static extern void glStencilFunc(int func, int @ref, uint mask);
    [DllImport(Lib)] public static extern void glStencilOp(int fail, int zfail, int zpass);
    [DllImport(Lib)] public static extern void glBlendFuncSeparate(int sfactorRGB, int dfactorRGB, int sfactorAlpha, int dfactorAlpha);
    [DllImport(Lib)] public static extern void glBlendEquationSeparate(int modeRGB, int modeAlpha);
    [DllImport(Lib)] public static extern void glPixelStorei(int pname, int param);

    // Buffers & VAOs
    [DllImport(Lib)] public static extern void glGenVertexArrays(int n, out int arrays);
    [DllImport(Lib)] public static extern void glBindVertexArray(int array);
    [DllImport(Lib)] public static extern void glDeleteVertexArrays(int n, ref int arrays);
    [DllImport(Lib)] public static extern void glGenBuffers(int n, out int buffers);
    [DllImport(Lib)] public static extern void glBindBuffer(int target, int buffer);
    [DllImport(Lib)] public static extern void glDeleteBuffers(int n, ref int buffers);
    [DllImport(Lib)] public static extern void glDeleteBuffers(int n, int* buffers);
    [DllImport(Lib)] public static extern void glBufferData(int target, nint size, void* data, int usage);
    [DllImport(Lib)] public static extern void glEnableVertexAttribArray(int index);
    [DllImport(Lib)] public static extern void glVertexAttribPointer(int index, int size, int type, byte normalized, int stride, nint pointer);
    [DllImport(Lib)] public static extern void glVertexAttribIPointer(int index, int size, int type, int stride, nint pointer);
    [DllImport(Lib)] public static extern void glVertexAttribDivisor(int index, uint divisor);

    // Draw
    [DllImport(Lib)] public static extern void glDrawArrays(int mode, int first, int count);
    [DllImport(Lib)] public static extern void glDrawElements(int mode, int count, int type, nint indices);
    [DllImport(Lib)] public static extern void glDrawElementsInstanced(int mode, int count, int type, nint indices, int instancecount);

    // Textures
    [DllImport(Lib)] public static extern void glGenTextures(int n, out int textures);
    [DllImport(Lib)] public static extern void glBindTexture(int target, int texture);
    [DllImport(Lib)] public static extern void glDeleteTextures(int n, ref int textures);
    [DllImport(Lib)] public static extern void glActiveTexture(int texture);
    [DllImport(Lib)] public static extern void glTexParameteri(int target, int pname, int param);
    [DllImport(Lib)] public static extern void glTexImage2D(int target, int level, int internalformat, int width, int height, int border, int format, int type, void* pixels);
    [DllImport(Lib)] public static extern void glGenerateMipmap(int target);

    // Framebuffers
    [DllImport(Lib)] public static extern void glGenFramebuffers(int n, out int framebuffers);
    [DllImport(Lib)] public static extern void glBindFramebuffer(int target, int framebuffer);
    [DllImport(Lib)] public static extern void glDeleteFramebuffers(int n, ref int framebuffers);
    [DllImport(Lib)] public static extern void glFramebufferTexture2D(int target, int attachment, int textarget, int texture, int level);
    [DllImport(Lib)] public static extern int glCheckFramebufferStatus(int target);
    [DllImport(Lib)] public static extern void glBlitFramebuffer(int srcX0, int srcY0, int srcX1, int srcY1, int dstX0, int dstY0, int dstX1, int dstY1, int mask, int filter);
    [DllImport(Lib)] public static extern void glReadBuffer(int src);
    [DllImport(Lib)] public static extern void glReadPixels(int x, int y, int width, int height, int format, int type, void* pixels);

    // Shaders & Programs
    [DllImport(Lib)] public static extern int glCreateShader(int type);
    [DllImport(Lib)] public static extern void glShaderSource(int shader, int count, byte** @string, int* length);
    [DllImport(Lib)] public static extern void glCompileShader(int shader);
    [DllImport(Lib)] public static extern void glGetShaderiv(int shader, int pname, out int @params);
    [DllImport(Lib)] public static extern void glGetShaderInfoLog(int shader, int bufSize, out int length, byte* infoLog);
    [DllImport(Lib)] public static extern void glDeleteShader(int shader);

    [DllImport(Lib)] public static extern int glCreateProgram();
    [DllImport(Lib)] public static extern void glAttachShader(int program, int shader);
    [DllImport(Lib)] public static extern void glLinkProgram(int program);
    [DllImport(Lib)] public static extern void glGetProgramiv(int program, int pname, out int @params);
    [DllImport(Lib)] public static extern void glGetProgramInfoLog(int program, int bufSize, out int length, byte* infoLog);
    [DllImport(Lib)] public static extern void glUseProgram(int program);
    [DllImport(Lib)] public static extern void glDeleteProgram(int program);
    [DllImport(Lib)] public static extern int glGetUniformLocation(int program, byte* name);

    // Uniforms (ES 3.0 requires glUseProgram before glUniform*)
    [DllImport(Lib)] public static extern void glUniform1i(int location, int v0);
    [DllImport(Lib)] public static extern void glUniform1f(int location, float v0);
    [DllImport(Lib)] public static extern void glUniform2f(int location, float v0, float v1);
    [DllImport(Lib)] public static extern void glUniform3f(int location, float v0, float v1, float v2);
    [DllImport(Lib)] public static extern void glUniform4f(int location, float v0, float v1, float v2, float v3);
    [DllImport(Lib)] public static extern void glUniform1iv(int location, int count, int* value);
    [DllImport(Lib)] public static extern void glUniform1fv(int location, int count, float* value);
    [DllImport(Lib)] public static extern void glUniform3fv(int location, int count, float* value);
    [DllImport(Lib)] public static extern void glUniformMatrix4fv(int location, int count, byte transpose, float* value);

    // Helpers
    public static string GetString(int name)
    {
        byte* ptr = glGetString(name);
        return ptr == null ? string.Empty : Marshal.PtrToStringUTF8((IntPtr)ptr) ?? string.Empty;
    }

    public static void ShaderSource(int shader, string source)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(source);
        int len = bytes.Length;
        fixed (byte* p = bytes)
        {
            byte* pp = p;
            glShaderSource(shader, 1, &pp, &len);
        }
    }

    public static string GetShaderInfoLog(int shader)
    {
        glGetShaderiv(shader, GL_INFO_LOG_LENGTH, out int len);
        if (len <= 1) return string.Empty;
        byte[] buf = new byte[len];
        fixed (byte* p = buf)
        {
            glGetShaderInfoLog(shader, len, out int actual, p);
            return Encoding.UTF8.GetString(buf, 0, Math.Max(0, actual));
        }
    }

    public static string GetProgramInfoLog(int program)
    {
        glGetProgramiv(program, GL_INFO_LOG_LENGTH, out int len);
        if (len <= 1) return string.Empty;
        byte[] buf = new byte[len];
        fixed (byte* p = buf)
        {
            glGetProgramInfoLog(program, len, out int actual, p);
            return Encoding.UTF8.GetString(buf, 0, Math.Max(0, actual));
        }
    }

    public static int GetUniformLocation(int program, string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name + '\0');
        fixed (byte* p = bytes)
            return glGetUniformLocation(program, p);
    }
}
