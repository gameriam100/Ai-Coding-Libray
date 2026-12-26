using System.Globalization;
using System.IO;
using System.Text.Json;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed class SkyboxMesh : IDisposable
{
    private readonly int _program;
    private readonly int _vao;
    private readonly int _cameraForwardLocation;
    private readonly int _cameraRightLocation;
    private readonly int _cameraUpLocation;
    private readonly int _horizontalTanLocation;
    private readonly int _verticalTanLocation;
    private readonly int _zenithLocation;
    private readonly int _horizonLocation;
    private readonly int _upperHorizonLocation;
    private readonly int _sunDirectionLocation;
    private readonly int _moonDirectionLocation;
    private readonly int _sunColorLocation;
    private readonly int _moonColorLocation;
    private readonly int _sunEnabledLocation;
    private readonly int _moonEnabledLocation;
    private readonly int _sunDiscOuterDotLocation;
    private readonly int _sunDiscInnerDotLocation;
    private readonly int _moonDiscOuterDotLocation;
    private readonly int _moonDiscInnerDotLocation;
    private readonly int _sunVisibilityLocation;
    private readonly int _moonVisibilityLocation;
    private readonly bool _sunEnabled;
    private readonly bool _moonEnabled;
    private readonly Vector3 _sunColor;
    private readonly Vector3 _moonColor;
    private readonly float _sunAngularRadius;
    private readonly float _moonAngularRadius;
    private readonly float _moonPhaseOffset;
    private readonly float _sunDiscOuterDot;
    private readonly float _sunDiscInnerDot;
    private readonly float _moonDiscOuterDot;
    private readonly float _moonDiscInnerDot;
    private readonly bool _lightingEnabled;
    private readonly float _ambientDay;
    private readonly float _ambientNight;
    private readonly float _directIntensity;
    private readonly Vector3 _lightingSunColor;
    private readonly SkyTimeSystem _clock;
    private readonly SkyColorKeyframe[] _keyframes;
    private bool _disposed;

    public SkyboxMesh()
    {
        string skyDirectory = Path.Combine(AppContext.BaseDirectory, "Sky");
        string configPath = Path.Combine(skyDirectory, "sky.config.json");
        string shaderDirectory = Path.Combine(skyDirectory, "Shaders");
        string vertexPath = Path.Combine(shaderDirectory, "skybox.vert");
        string fragmentPath = Path.Combine(shaderDirectory, "skybox.frag");

        if (!File.Exists(configPath))
            throw new FileNotFoundException("Sky configuration was not copied to the application output.", configPath);
        if (!File.Exists(vertexPath) || !File.Exists(fragmentPath))
            throw new FileNotFoundException("Sky shader files were not copied to the application output.", vertexPath);

        using JsonDocument config = JsonDocument.Parse(File.ReadAllText(configPath));
        JsonElement skybox = config.RootElement.GetProperty("skybox");
        JsonElement celestial = skybox.GetProperty("celestial");
        JsonElement sunConfig = celestial.GetProperty("sun");
        JsonElement moonConfig = celestial.GetProperty("moon");
        _sunEnabled = sunConfig.GetProperty("enabled").GetBoolean();
        _moonEnabled = moonConfig.GetProperty("enabled").GetBoolean();
        _sunColor = ParseColor(sunConfig.GetProperty("color").GetString());
        _moonColor = ParseColor(moonConfig.GetProperty("color").GetString());
        _sunAngularRadius = (float)sunConfig.GetProperty("angularRadius").GetDouble();
        _moonAngularRadius = (float)moonConfig.GetProperty("angularRadius").GetDouble();
        _moonPhaseOffset = (float)moonConfig.GetProperty("phaseOffset").GetDouble();
        _sunDiscOuterDot = MathF.Cos(_sunAngularRadius * 1.18f);
        _sunDiscInnerDot = MathF.Cos(_sunAngularRadius * 0.88f);
        _moonDiscOuterDot = MathF.Cos(_moonAngularRadius * 1.20f);
        _moonDiscInnerDot = MathF.Cos(_moonAngularRadius * 0.88f);

        if (!float.IsFinite(_sunAngularRadius) || _sunAngularRadius <= 0f || _sunAngularRadius >= 0.1f ||
            !float.IsFinite(_moonAngularRadius) || _moonAngularRadius <= 0f || _moonAngularRadius >= 0.1f ||
            !float.IsFinite(_moonPhaseOffset) || _moonPhaseOffset < 0f || _moonPhaseOffset > 1f)
            throw new InvalidDataException("Sun and moon settings are outside their supported ranges.");

        JsonElement lighting = skybox.GetProperty("lighting");
        _lightingEnabled = lighting.GetProperty("enabled").GetBoolean();
        _ambientDay = (float)lighting.GetProperty("ambientDay").GetDouble();
        _ambientNight = (float)lighting.GetProperty("ambientNight").GetDouble();
        _directIntensity = (float)lighting.GetProperty("directIntensity").GetDouble();
        _lightingSunColor = ParseColor(lighting.GetProperty("sunColor").GetString());
        if (!float.IsFinite(_ambientDay) || !float.IsFinite(_ambientNight) ||
            !float.IsFinite(_directIntensity) || _ambientDay < 0f || _ambientDay > 1.5f ||
            _ambientNight < 0f || _ambientNight > 1.5f || _directIntensity < 0f || _directIntensity > 1.5f)
            throw new InvalidDataException("Sky lighting intensities must be between 0 and 1.5.");

        _keyframes = skybox.GetProperty("colorKeyframes")
            .EnumerateArray()
            .Select(item => new SkyColorKeyframe(
                item.GetProperty("time").GetDouble(),
                ParseColor(item.GetProperty("zenith").GetString()),
                ParseColor(item.GetProperty("horizon").GetString()),
                ParseColor(item.GetProperty("upperHorizon").GetString())))
            .OrderBy(item => item.Time)
            .ToArray();

        if (_keyframes.Length < 2)
            throw new InvalidDataException("Sky requires at least two color keyframes.");

        _clock = SkyTimeSystem.Load(configPath);
        string vertexSource = File.ReadAllText(vertexPath);
        string fragmentSource = File.ReadAllText(fragmentPath);
        _program = CreateProgram(vertexSource, fragmentSource);

        _cameraForwardLocation = GL.GetUniformLocation(_program, "uCameraForward");
        _cameraRightLocation = GL.GetUniformLocation(_program, "uCameraRight");
        _cameraUpLocation = GL.GetUniformLocation(_program, "uCameraUp");
        _horizontalTanLocation = GL.GetUniformLocation(_program, "uHorizontalTan");
        _verticalTanLocation = GL.GetUniformLocation(_program, "uVerticalTan");
        _zenithLocation = GL.GetUniformLocation(_program, "uZenithColor");
        _horizonLocation = GL.GetUniformLocation(_program, "uHorizonColor");
        _upperHorizonLocation = GL.GetUniformLocation(_program, "uUpperHorizonColor");
        _sunDirectionLocation = GL.GetUniformLocation(_program, "uSunDirection");
        _moonDirectionLocation = GL.GetUniformLocation(_program, "uMoonDirection");
        _sunColorLocation = GL.GetUniformLocation(_program, "uSunColor");
        _moonColorLocation = GL.GetUniformLocation(_program, "uMoonColor");
        _sunEnabledLocation = GL.GetUniformLocation(_program, "uSunEnabled");
        _moonEnabledLocation = GL.GetUniformLocation(_program, "uMoonEnabled");
        _sunDiscOuterDotLocation = GL.GetUniformLocation(_program, "uSunDiscOuterDot");
        _sunDiscInnerDotLocation = GL.GetUniformLocation(_program, "uSunDiscInnerDot");
        _moonDiscOuterDotLocation = GL.GetUniformLocation(_program, "uMoonDiscOuterDot");
        _moonDiscInnerDotLocation = GL.GetUniformLocation(_program, "uMoonDiscInnerDot");
        _sunVisibilityLocation = GL.GetUniformLocation(_program, "uSunVisibility");
        _moonVisibilityLocation = GL.GetUniformLocation(_program, "uMoonVisibility");

        _vao = GL.GenVertexArray();
    }

    public void Draw(RenderCameraState camera, int width, int height)
    {
        if (_disposed || width <= 0 || height <= 0)
            return;

        Vector3 forward = camera.Forward.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Forward)
            : -Vector3.UnitZ;
        Vector3 upHint = camera.Up.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Up)
            : Vector3.UnitY;
        Vector3 right = Vector3.Cross(forward, upHint);
        if (right.LengthSquared < 1e-8f)
            right = Vector3.UnitX;
        else
            right = Vector3.Normalize(right);
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));

        float aspect = width / (float)Math.Max(1, height);
        float horizontalTan = camera.Orthographic
            ? 1f
            : MathF.Tan(Math.Clamp(camera.FieldOfViewRadians, 0.05f, MathF.PI - 0.05f) * 0.5f);
        float verticalTan = horizontalTan / Math.Max(0.01f, aspect);

        double skyTime = _clock.getTime();
        (Vector3 zenith, Vector3 horizon, Vector3 upperHorizon) = SampleColors(skyTime);
        Vector3 sunDirection = GetSunDirection(skyTime);
        float moonAngle = GetSunAngle(skyTime) + MathF.PI + _moonPhaseOffset * MathF.PI * 2f;
        Vector3 moonDirection = Vector3.Normalize(new Vector3(
            MathF.Cos(moonAngle), MathF.Sin(moonAngle), 0f));

        GL.UseProgram(_program);
        GL.Uniform3(_cameraForwardLocation, forward.X, forward.Y, forward.Z);
        GL.Uniform3(_cameraRightLocation, right.X, right.Y, right.Z);
        GL.Uniform3(_cameraUpLocation, up.X, up.Y, up.Z);
        GL.Uniform1(_horizontalTanLocation, horizontalTan);
        GL.Uniform1(_verticalTanLocation, verticalTan);
        GL.Uniform3(_zenithLocation, zenith.X, zenith.Y, zenith.Z);
        GL.Uniform3(_horizonLocation, horizon.X, horizon.Y, horizon.Z);
        GL.Uniform3(_upperHorizonLocation, upperHorizon.X, upperHorizon.Y, upperHorizon.Z);
        GL.Uniform3(_sunDirectionLocation, sunDirection.X, sunDirection.Y, sunDirection.Z);
        GL.Uniform3(_moonDirectionLocation, moonDirection.X, moonDirection.Y, moonDirection.Z);
        GL.Uniform3(_sunColorLocation, _sunColor.X, _sunColor.Y, _sunColor.Z);
        GL.Uniform3(_moonColorLocation, _moonColor.X, _moonColor.Y, _moonColor.Z);
        GL.Uniform1(_sunEnabledLocation, _sunEnabled ? 1 : 0);
        GL.Uniform1(_moonEnabledLocation, _moonEnabled ? 1 : 0);
        float sunVisibility = SmoothStep(-0.075f, 0.035f, sunDirection.Y);
        float moonVisibility = 1f - SmoothStep(-0.16f, 0.08f, sunDirection.Y);
        GL.Uniform1(_sunDiscOuterDotLocation, _sunDiscOuterDot);
        GL.Uniform1(_sunDiscInnerDotLocation, _sunDiscInnerDot);
        GL.Uniform1(_moonDiscOuterDotLocation, _moonDiscOuterDot);
        GL.Uniform1(_moonDiscInnerDotLocation, _moonDiscInnerDot);
        GL.Uniform1(_sunVisibilityLocation, sunVisibility);
        GL.Uniform1(_moonVisibilityLocation, moonVisibility);

        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.DepthMask(false);
        GL.BindVertexArray(_vao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        GL.BindVertexArray(0);
        GL.DepthMask(true);
    }

    public double GetTime() => _clock.getTime();

    /// <summary>Current sky gradient, from the horizon haze upwards.</summary>
    public (Vector3 Horizon, Vector3 UpperHorizon, Vector3 Zenith) GetHazeColors()
    {
        (Vector3 zenith, Vector3 horizon, Vector3 upperHorizon) = SampleColors(_clock.getTime());
        return (horizon, upperHorizon, zenith);
    }

    public double GetTimeSpeed() => _clock.Speed;

    public void SetTime(double normalizedTime) => _clock.setTime(normalizedTime);

    public void SetTimeSpeed(double multiplier) => _clock.setSpeed(multiplier);

    public (Vector3 SunDirection, float AmbientIntensity, float DirectIntensity, Vector3 SunColor) GetLightingState()
    {
        Vector3 sunDirection = GetSunDirection(_clock.getTime());
        float daylight = Math.Clamp((sunDirection.Y + 0.12f) / 0.28f, 0f, 1f);
        daylight = daylight * daylight * (3f - 2f * daylight);
        float ambient = _lightingEnabled ? _ambientNight + (_ambientDay - _ambientNight) * daylight : 0.78f;
        float direct = _lightingEnabled ? _directIntensity * daylight : 0.22f;
        return (sunDirection, ambient, direct, _lightingEnabled ? _lightingSunColor : Vector3.One);
    }

    private static float SmoothStep(float edge0, float edge1, float value)
    {
        float t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // Daylight occupies 70% of the clock (sunrise 0.15, sunset 0.85).
    // The remaining 30% is a shorter night; noon remains at 0.50.
    private static float GetSunAngle(double time)
    {
        double phase = (time - 0.15 + 1.0) % 1.0;
        double angle = phase < 0.70
            ? phase / 0.70 * Math.PI
            : Math.PI + (phase - 0.70) / 0.30 * Math.PI;
        return (float)angle;
    }

    private static Vector3 GetSunDirection(double time)
    {
        float angle = GetSunAngle(time);
        return Vector3.Normalize(new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0f));
    }

    private (Vector3 Zenith, Vector3 Horizon, Vector3 UpperHorizon) SampleColors(double time)
    {
        double t = ((time % 1.0) + 1.0) % 1.0;
        int nextIndex = Array.FindIndex(_keyframes, frame => frame.Time > t);
        SkyColorKeyframe previous;
        SkyColorKeyframe next;
        double sampleTime = t;

        if (nextIndex < 0)
        {
            previous = _keyframes[^1];
            next = _keyframes[0] with { Time = 1.0 };
        }
        else if (nextIndex == 0)
        {
            previous = _keyframes[^1] with { Time = _keyframes[^1].Time - 1.0 };
            next = _keyframes[0];
            sampleTime -= 1.0;
        }
        else
        {
            previous = _keyframes[nextIndex - 1];
            next = _keyframes[nextIndex];
        }

        float blend = (float)Math.Clamp(
            (sampleTime - previous.Time) / Math.Max(1e-6, next.Time - previous.Time), 0.0, 1.0);
        blend = blend * blend * (3f - 2f * blend);
        return (
            Vector3.Lerp(previous.Zenith, next.Zenith, blend),
            Vector3.Lerp(previous.Horizon, next.Horizon, blend),
            Vector3.Lerp(previous.UpperHorizon, next.UpperHorizon, blend));
    }

    private static Vector3 ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 7 || hex[0] != '#')
            throw new InvalidDataException($"Invalid sky color '{hex}'. Expected #RRGGBB.");

        int r = int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int g = int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int b = int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new Vector3(r / 255f, g / 255f, b / 255f);
    }

    private static int CreateProgram(string vertexSource, string fragmentSource)
    {
        int vertex = CompileShader(ShaderType.VertexShader, vertexSource);
        int fragment = CompileShader(ShaderType.FragmentShader, fragmentSource);
        int program = GL.CreateProgram();
        GL.AttachShader(program, vertex);
        GL.AttachShader(program, fragment);
        GL.LinkProgram(program);
        GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linked);
        string log = GL.GetProgramInfoLog(program);
        GL.DetachShader(program, vertex);
        GL.DetachShader(program, fragment);
        GL.DeleteShader(vertex);
        GL.DeleteShader(fragment);
        if (linked == 0)
        {
            GL.DeleteProgram(program);
            throw new InvalidOperationException($"Sky shader link failed: {log}");
        }
        return program;
    }

    private static int CompileShader(ShaderType type, string source)
    {
        int shader = GL.CreateShader(type);
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int compiled);
        if (compiled == 0)
        {
            string log = GL.GetShaderInfoLog(shader);
            GL.DeleteShader(shader);
            throw new InvalidOperationException($"Sky {type} compilation failed: {log}");
        }
        return shader;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_vao != 0)
            GL.DeleteVertexArray(_vao);
        if (_program != 0)
            GL.DeleteProgram(_program);
    }

    private readonly record struct SkyColorKeyframe(
        double Time, Vector3 Zenith, Vector3 Horizon, Vector3 UpperHorizon);
}
