using System.Numerics;
using Android.Opengl;

namespace BeastSpace.Droid;

/// <summary>Шейдерная программа с uniform-переменными по имени. Живёт в потоке GL.</summary>
public sealed class GlProgram
{
    private readonly int _id;
    private readonly Dictionary<string, int> _places = [];

    public GlProgram(string vertex, string fragment)
    {
        int v = Compile(GLES30.GlVertexShader, vertex), f = Compile(GLES30.GlFragmentShader, fragment);
        _id = GLES30.GlCreateProgram();
        GLES30.GlAttachShader(_id, v);
        GLES30.GlAttachShader(_id, f);
        GLES30.GlLinkProgram(_id);
        var ok = new int[1];
        GLES30.GlGetProgramiv(_id, GLES30.GlLinkStatus, ok, 0);
        if (ok[0] == 0) throw new InvalidOperationException($"Шейдер не собрался: {GLES30.GlGetProgramInfoLog(_id)}");
        GLES30.GlDeleteShader(v);
        GLES30.GlDeleteShader(f);
    }

    private static int Compile(int type, string source)
    {
        int s = GLES30.GlCreateShader(type);
        GLES30.GlShaderSource(s, source);
        GLES30.GlCompileShader(s);
        var ok = new int[1];
        GLES30.GlGetShaderiv(s, GLES30.GlCompileStatus, ok, 0);
        return ok[0] != 0 ? s : throw new InvalidOperationException($"Шейдер не принят: {GLES30.GlGetShaderInfoLog(s)}");
    }

    public void Use() => GLES30.GlUseProgram(_id);
    private int At(string name) { if (!_places.TryGetValue(name, out int at)) _places[name] = at = GLES30.GlGetUniformLocation(_id, name); return at; }
    public void Set(string name, int value) => GLES30.GlUniform1i(At(name), value);
    public void Set(string name, float x, float y, float z, float w) => GLES30.GlUniform4f(At(name), x, y, z, w);
    public void Set(string name, Vector4 v) => Set(name, v.X, v.Y, v.Z, v.W);
    public void Set(string name, float[] matrix) => GLES30.GlUniformMatrix4fv(At(name), 1, false, matrix, 0);

    /// <summary>Матрица .NET умножает строку слева. GLSL прочтёт её строки как столбцы, и M * v в шейдере даст то же самое.</summary>
    public void Set(string name, in Matrix4x4 m) => Set(name, [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44]);

    public static void Check(string where)
    {
        int e = GLES30.GlGetError();
        if (e != 0) throw new InvalidOperationException($"OpenGL, {where}: 0x{e:X}");
    }

    /// <summary>Текстура, в которую пишет декодер или система.</summary>
    public static int ExternalTexture()
    {
        var id = new int[1];
        GLES30.GlGenTextures(1, id, 0);
        GLES30.GlBindTexture(GLES11Ext.GlTextureExternalOes, id[0]);
        GLES30.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES30.GlTextureMinFilter, GLES30.GlLinear);
        GLES30.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES30.GlTextureMagFilter, GLES30.GlLinear);
        GLES30.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES30.GlTextureWrapS, GLES30.GlClampToEdge);
        GLES30.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES30.GlTextureWrapT, GLES30.GlClampToEdge);
        return id[0];
    }

    public const string FullScreen = """
        #version 300 es
        out vec2 Ndc;
        void main()
        {
            Ndc = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
            gl_Position = vec4(Ndc, 0.0, 1.0);
        }
        """;
}
