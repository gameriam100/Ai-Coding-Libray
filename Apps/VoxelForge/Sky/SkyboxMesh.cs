using System.IO;
using System.Globalization;
using System.Text.Json;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

/// <summary>
/// Camera-centered cube skybox for the Stage B sky system.
/// Translation is removed from the view transform; the cube follows the
/// camera position but its world-up gradient is unaffected by camera roll.
/// </summary>
internal sealed class SkyboxMesh : IDisposable
{
    private readonly int _program;
    private readonly int _vao;
    private readonly int _vbo;
    private readonly int _viewProjectionLocation;
    private readonly int _cameraRightLocation;
    private readonly int _cameraUpLocation;
    private readonly int _cameraForwardLocation;
    private readonly int _zenithLocation;
    private readonly int _horizonLocation;
    private readonly int _upperHorizonLocation;
    private readonly int _cameraPositionLocation;
    private readonly int _cloudRenderDistanceLocation;
    private readonly int _voidColorLocation;
    private readonly int _voidTransitionStartLocation;
    private readonly int _voidTransitionEndLocation;
    private readonly int _voidTransitionEnabledLocation;
    private readonly int _sunDirectionLocation;
    private readonly int _moonDirectionLocation;
    private readonly int _sunColorLocation;
    private readonly int _moonColorLocation;
    private readonly int _sunEnabledLocation;
    private readonly int _moonEnabledLocation;
    private readonly int _starsEnabledLocation;
    private readonly int _starColorLocation;
    private readonly int _starIntensityLocation;
    private readonly int _skyTimeLocation;
    private readonly int _cloudsEnabledLocation;
    private readonly int _cloudBaseHeightLocation;
    private readonly int _cloudTopHeightLocation;
    private readonly int _cloudCellSizeLocation;
    private readonly int _cloudCoverageLocation;
    private readonly int _cloudOpacityLocation;
    private readonly int _cloudDriftSpeedLocation;
    private readonly int _cloudColorLocation;
    private readonly bool _sunEnabled;
    private readonly bool _moonEnabled;
    private readonly bool _starsEnabled;
    private readonly Vector3 _starColor;
    private readonly float _starIntensity;
    private readonly bool _cloudsEnabled;
    private readonly float _cloudBaseHeight;
    private readonly float _cloudTopHeight;
    private readonly float _cloudCellSize;
    private readonly float _cloudCoverage;
    private readonly float _cloudOpacity;
    private readonly float _cloudDriftSpeed;
    private readonly Vector3 _cloudColor;
    private readonly bool _lightingEnabled;
    private readonly float _ambientDay;
    private readonly float _ambientNight;
    private readonly float _directIntensity;
    private readonly Vector3 _lightingSunColor;
    private readonly float _moonPhaseOffset;
    private readonly Vector3 _sunColor;
    private readonly Vector3 _moonColor;
    private readonly float _sunAngularRadius;
    private readonly float _moonAngularRadius;
    private readonly bool _voidTransitionEnabled;
    private readonly Vector3 _voidColor;
    private readonly float _voidTransitionStart;
    private readonly float _voidTransitionEnd;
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
            throw new FileNotFoundException("Skybox shader files were not copied to the application output.", vertexPath);

        using JsonDocument config = JsonDocument.Parse(File.ReadAllText(configPath));
        JsonElement skybox = config.RootElement.GetProperty("skybox");
        JsonElement voidTransition = skybox.GetProperty("voidTransition");
        _voidTransitionEnabled = voidTransition.GetProperty("enabled").GetBoolean();
        _voidColor = ParseColor(voidTransition.GetProperty("color").GetString());
        _voidTransitionStart = (float)voidTransition.GetProperty("startElevation").GetDouble();
        _voidTransitionEnd = (float)voidTransition.GetProperty("endElevation").GetDouble();
        JsonElement celestial = skybox.GetProperty("celestial");
        _sunEnabled = celestial.GetProperty("sun").GetProperty("enabled").GetBoolean();
        _moonEnabled = celestial.GetProperty("moon").GetProperty("enabled").GetBoolean();
        JsonElement sunConfig = celestial.GetProperty("sun");
        JsonElement moonConfig = celestial.GetProperty("moon");
        // Older sky.config.json files may not contain the optional stars section.
        // Keep renderer startup resilient instead of failing the entire sky pass.
        if (celestial.TryGetProperty("stars", out JsonElement starsConfig))
        {
            _starsEnabled = starsConfig.TryGetProperty("enabled", out JsonElement starsEnabled)
                ? starsEnabled.GetBoolean() : true;
            _starColor = starsConfig.TryGetProperty("color", out JsonElement starColor)
                ? ParseColor(starColor.GetString()) : new Vector3(0.95f, 0.96f, 1f);
            _starIntensity = starsConfig.TryGetProperty("intensity", out JsonElement starIntensity)
                ? (float)starIntensity.GetDouble() : 0.85f;
        }
        else
        {
            _starsEnabled = true;
            _starColor = new Vector3(0.95f, 0.96f, 1f);
            _starIntensity = 0.85f;
        }
        if (!float.IsFinite(_starIntensity) || _starIntensity < 0f || _starIntensity > 2f)
            throw new InvalidDataException("Star intensity must be between 0 and 2.");
        JsonElement cloudsConfig = skybox.GetProperty("clouds");
        _cloudsEnabled = cloudsConfig.GetProperty("enabled").GetBoolean();
        _cloudBaseHeight = (float)cloudsConfig.GetProperty("baseHeight").GetDouble();
        _cloudTopHeight = (float)cloudsConfig.GetProperty("topHeight").GetDouble();
        _cloudCellSize = (float)cloudsConfig.GetProperty("cellSize").GetDouble();
        _cloudCoverage = (float)cloudsConfig.GetProperty("coverage").GetDouble();
        _cloudOpacity = (float)cloudsConfig.GetProperty("opacity").GetDouble();
        _cloudDriftSpeed = (float)cloudsConfig.GetProperty("driftSpeed").GetDouble();
        _cloudColor = ParseColor(cloudsConfig.GetProperty("color").GetString());
        if (!float.IsFinite(_cloudBaseHeight) || !float.IsFinite(_cloudTopHeight) || _cloudTopHeight <= _cloudBaseHeight ||
            !float.IsFinite(_cloudCellSize) || _cloudCellSize < 8f || _cloudCellSize > 512f ||
            !float.IsFinite(_cloudCoverage) || _cloudCoverage < 0f || _cloudCoverage > 1f ||
            !float.IsFinite(_cloudOpacity) || _cloudOpacity < 0f || _cloudOpacity > 1f ||
            !float.IsFinite(_cloudDriftSpeed) || _cloudDriftSpeed < 0f || _cloudDriftSpeed > 256f)
            throw new InvalidDataException("Cloud settings contain values outside their supported ranges.");
        JsonElement lightingConfig = skybox.GetProperty("lighting");
        _lightingEnabled = lightingConfig.GetProperty("enabled").GetBoolean();
        _ambientDay = (float)lightingConfig.GetProperty("ambientDay").GetDouble();
        _ambientNight = (float)lightingConfig.GetProperty("ambientNight").GetDouble();
        _directIntensity = (float)lightingConfig.GetProperty("directIntensity").GetDouble();
        _lightingSunColor = ParseColor(lightingConfig.GetProperty("sunColor").GetString());
        if (!float.IsFinite(_ambientDay) || !float.IsFinite(_ambientNight) || !float.IsFinite(_directIntensity) ||
            _ambientDay < 0f || _ambientDay > 1.5f || _ambientNight < 0f || _ambientNight > 1.5f ||
            _directIntensity < 0f || _directIntensity > 1.5f)
            throw new InvalidDataException("Lighting intensities must be between 0 and 1.5.");
        _sunColor = ParseColor(sunConfig.GetProperty("color").GetString());
        _moonColor = ParseColor(moonConfig.GetProperty("color").GetString());
        _sunAngularRadius = (float)sunConfig.GetProperty("angularRadius").GetDouble();
        _moonAngularRadius = (float)moonConfig.GetProperty("angularRadius").GetDouble();
        _moonPhaseOffset = (float)moonConfig.GetProperty("phaseOffset").GetDouble();
        if (_sunAngularRadius <= 0f || _sunAngularRadius >= 0.1f || _moonAngularRadius <= 0f || _moonAngularRadius >= 0.1f)
            throw new InvalidDataException("Celestial angular radii must be greater than zero and less than 0.1 radians.");
        if (!float.IsFinite(_moonPhaseOffset) || _moonPhaseOffset < 0f || _moonPhaseOffset > 1f)
            throw new InvalidDataException("Moon phaseOffset must be between 0 and 1.");
        if (_voidTransitionStart <= _voidTransitionEnd || _voidTransitionStart > 0f || _voidTransitionEnd < -1f)
            throw new InvalidDataException("Void transition elevations must satisfy -1 <= end < start <= 0.");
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
            throw new InvalidDataException("Skybox requires at least two color keyframes.");

        _clock = SkyTimeSystem.Load(configPath);
        string vertexSource = File.ReadAllText(vertexPath);
        string fragmentSource = File.ReadAllText(fragmentPath);
        _program = CreateProgram(vertexSource, fragmentSource);

        _viewProjectionLocation = GL.GetUniformLocation(_program, "uViewProjection");
        _cameraRightLocation = GL.GetUniformLocation(_program, "uCameraRight");
        _cameraUpLocation = GL.GetUniformLocation(_program, "uCameraUp");
        _cameraForwardLocation = GL.GetUniformLocation(_program, "uCameraForward");
        _zenithLocation = GL.GetUniformLocation(_program, "uZenithColor");
        _horizonLocation = GL.GetUniformLocation(_program, "uHorizonColor");
        _upperHorizonLocation = GL.GetUniformLocation(_program, "uUpperHorizonColor");
        _cameraPositionLocation = GL.GetUniformLocation(_program, "uCameraPosition");
        _cloudRenderDistanceLocation = GL.GetUniformLocation(_program, "uCloudRenderDistance");
        _voidColorLocation = GL.GetUniformLocation(_program, "uVoidColor");
        _voidTransitionStartLocation = GL.GetUniformLocation(_program, "uVoidTransitionStart");
        _voidTransitionEndLocation = GL.GetUniformLocation(_program, "uVoidTransitionEnd");
        _voidTransitionEnabledLocation = GL.GetUniformLocation(_program, "uVoidTransitionEnabled");
        _sunDirectionLocation = GL.GetUniformLocation(_program, "uSunDirection");
        _moonDirectionLocation = GL.GetUniformLocation(_program, "uMoonDirection");
        _sunColorLocation = GL.GetUniformLocation(_program, "uSunColor");
        _moonColorLocation = GL.GetUniformLocation(_program, "uMoonColor");
        _sunEnabledLocation = GL.GetUniformLocation(_program, "uSunEnabled");
        _moonEnabledLocation = GL.GetUniformLocation(_program, "uMoonEnabled");
        _starsEnabledLocation = GL.GetUniformLocation(_program, "uStarsEnabled");
        _starColorLocation = GL.GetUniformLocation(_program, "uStarColor");
        _starIntensityLocation = GL.GetUniformLocation(_program, "uStarIntensity");
        _skyTimeLocation = GL.GetUniformLocation(_program, "uSkyTime");
        _cloudsEnabledLocation = GL.GetUniformLocation(_program, "uCloudsEnabled");
        _cloudBaseHeightLocation = GL.GetUniformLocation(_program, "uCloudBaseHeight");
        _cloudTopHeightLocation = GL.GetUniformLocation(_program, "uCloudTopHeight");
        _cloudCellSizeLocation = GL.GetUniformLocation(_program, "uCloudCellSize");
        _cloudCoverageLocation = GL.GetUniformLocation(_program, "uCloudCoverage");
        _cloudOpacityLocation = GL.GetUniformLocation(_program, "uCloudOpacity");
        _cloudDriftSpeedLocation = GL.GetUniformLocation(_program, "uCloudDriftSpeed");
        _cloudColorLocation = GL.GetUniformLocation(_program, "uCloudColor");

        float[] vertices = CreateCubeVertices();
        _vao = GL.GenVertexArray();
        _vbo = GL.GenBuffer();
        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(vertices.Length * sizeof(float)), vertices, BufferUsageHint.StaticDraw);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        GL.BindVertexArray(0);
    }

    public void Draw(RenderCameraState camera, int width, int height, float renderDistance)
    {
        if (_disposed || width <= 0 || height <= 0) return;

        Vector3 forward = camera.Forward.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Forward)
            : -Vector3.UnitZ;
        Vector3 up = camera.Up.LengthSquared > 1e-8f
            ? Vector3.Normalize(camera.Up)
            : Vector3.UnitY;
        Vector3 right = Vector3.Cross(forward, up);
        if (right.LengthSquared < 1e-8f) right = Vector3.UnitX;
        else right.Normalize();
        up = Vector3.Normalize(Vector3.Cross(right, forward));

        float aspect = width / (float)Math.Max(1, height);
        float horizontalTan = camera.Orthographic
            ? 1f
            : MathF.Tan(camera.FieldOfViewRadians * 0.5f);
        float verticalFov = 2f * MathF.Atan(horizontalTan / Math.Max(0.01f, aspect));
        Matrix4 projection = Matrix4.CreatePerspectiveFieldOfView(
            Math.Clamp(verticalFov, 0.05f, MathF.PI - 0.05f),
            aspect, 0.05f, 10f);

        // Translation is deliberately zero: the skybox is camera-centered and
        // cannot reveal parallax or move when the player travels through the world.
        Matrix4 viewRotation = Matrix4.LookAt(Vector3.Zero, forward, up);
        Matrix4 viewProjection = viewRotation * projection;

        double skyTime = _clock.getTime();
        (Vector3 zenith, Vector3 horizon, Vector3 upperHorizon) = SampleColors(skyTime);
        float sunAngle = (float)((skyTime - 0.25) * Math.PI * 2.0);
        Vector3 sunDirection = Vector3.Normalize(new Vector3(MathF.Cos(sunAngle), MathF.Sin(sunAngle), 0.0f));
        float moonAngle = sunAngle + MathF.PI + _moonPhaseOffset * MathF.PI * 2.0f;
        Vector3 moonDirection = Vector3.Normalize(new Vector3(MathF.Cos(moonAngle), MathF.Sin(moonAngle), 0.0f));

        GL.UseProgram(_program);
        GL.UniformMatrix4(_viewProjectionLocation, true, ref viewProjection);
        GL.Uniform3(_cameraRightLocation, right.X, right.Y, right.Z);
        GL.Uniform3(_cameraUpLocation, up.X, up.Y, up.Z);
        GL.Uniform3(_cameraForwardLocation, forward.X, forward.Y, forward.Z);
        GL.Uniform3(_zenithLocation, zenith.X, zenith.Y, zenith.Z);
        GL.Uniform3(_horizonLocation, horizon.X, horizon.Y, horizon.Z);
        GL.Uniform3(_upperHorizonLocation, upperHorizon.X, upperHorizon.Y, upperHorizon.Z);
        GL.Uniform3(_cameraPositionLocation, camera.Position.X, camera.Position.Y, camera.Position.Z);
        GL.Uniform1(_cloudRenderDistanceLocation, Math.Clamp(renderDistance, 64f, 1024f));
        GL.Uniform3(_voidColorLocation, _voidColor.X, _voidColor.Y, _voidColor.Z);
        GL.Uniform1(_voidTransitionStartLocation, _voidTransitionEnabled ? _voidTransitionStart : -1.0f);
        GL.Uniform1(_voidTransitionEndLocation, _voidTransitionEnabled ? _voidTransitionEnd : -1.0f);
        GL.Uniform1(_voidTransitionEnabledLocation, _voidTransitionEnabled ? 1 : 0);
        GL.Uniform3(_sunDirectionLocation, sunDirection.X, sunDirection.Y, sunDirection.Z);
        GL.Uniform3(_moonDirectionLocation, moonDirection.X, moonDirection.Y, moonDirection.Z);
        GL.Uniform3(_sunColorLocation, _sunColor.X, _sunColor.Y, _sunColor.Z);
        GL.Uniform3(_moonColorLocation, _moonColor.X, _moonColor.Y, _moonColor.Z);
        GL.Uniform1(GL.GetUniformLocation(_program, "uSunAngularRadius"), _sunAngularRadius);
        GL.Uniform1(GL.GetUniformLocation(_program, "uMoonAngularRadius"), _moonAngularRadius);
        GL.Uniform1(_sunEnabledLocation, _sunEnabled ? 1 : 0);
        GL.Uniform1(_moonEnabledLocation, _moonEnabled ? 1 : 0);
        GL.Uniform1(_starsEnabledLocation, _starsEnabled ? 1 : 0);
        GL.Uniform3(_starColorLocation, _starColor.X, _starColor.Y, _starColor.Z);
        GL.Uniform1(_starIntensityLocation, _starIntensity);
        GL.Uniform1(_skyTimeLocation, (float)skyTime);
        GL.Uniform1(_cloudsEnabledLocation, _cloudsEnabled ? 1 : 0);
        GL.Uniform1(_cloudBaseHeightLocation, _cloudBaseHeight);
        GL.Uniform1(_cloudTopHeightLocation, _cloudTopHeight);
        GL.Uniform1(_cloudCellSizeLocation, _cloudCellSize);
        GL.Uniform1(_cloudCoverageLocation, _cloudCoverage);
        GL.Uniform1(_cloudOpacityLocation, _cloudOpacity);
        GL.Uniform1(_cloudDriftSpeedLocation, _cloudDriftSpeed);
        GL.Uniform3(_cloudColorLocation, _cloudColor.X, _cloudColor.Y, _cloudColor.Z);

        GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(false);
        GL.Disable(EnableCap.CullFace);
        GL.BindVertexArray(_vao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 36);
        GL.BindVertexArray(0);
        GL.DepthMask(true);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
    }

    public double GetTime() => _clock.getTime();

    public double GetTimeSpeed() => _clock.Speed;

    public void SetTime(double normalizedTime) => _clock.setTime(normalizedTime);

    public void SetTimeSpeed(double multiplier) => _clock.setSpeed(multiplier);

    public (Vector3 SunDirection, float AmbientIntensity, float DirectIntensity, Vector3 SunColor) GetLightingState()
    {
        double skyTime = _clock.getTime();
        float sunAngle = (float)((skyTime - 0.25) * Math.PI * 2.0);
        Vector3 sunDirection = Vector3.Normalize(new Vector3(MathF.Cos(sunAngle), MathF.Sin(sunAngle), 0.0f));
        float daylight = Math.Clamp((sunDirection.Y + 0.12f) / 0.28f, 0f, 1f);
        daylight = daylight * daylight * (3f - 2f * daylight);
        float ambient = _lightingEnabled ? _ambientNight + (_ambientDay - _ambientNight) * daylight : 0.78f;
        float direct = _lightingEnabled ? _directIntensity * daylight : 0.22f;
        return (sunDirection, ambient, direct, _lightingEnabled ? _lightingSunColor : Vector3.One);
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
        // Smoothstep interpolation avoids visible color pops at keyframes.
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
            throw new InvalidOperationException($"Skybox shader link failed: {log}");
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
            throw new InvalidOperationException($"Skybox {type} compilation failed: {log}");
        }
        return shader;
    }

    private static float[] CreateCubeVertices()
    {
        // 12 triangles, six faces. Winding is intentionally irrelevant because
        // the sky pass disables face culling and depth writes.
        return
        [
            -1,-1,-1,  -1, 1,-1,   1, 1,-1,  -1,-1,-1,   1, 1,-1,   1,-1,-1,
             1,-1, 1,   1, 1, 1,  -1, 1, 1,   1,-1, 1,  -1, 1, 1,  -1,-1, 1,
            -1,-1, 1,  -1, 1, 1,  -1, 1,-1,  -1,-1, 1,  -1, 1,-1,  -1,-1,-1,
             1,-1,-1,   1, 1,-1,   1, 1, 1,   1,-1,-1,   1, 1, 1,   1,-1, 1,
            -1, 1,-1,  -1, 1, 1,   1, 1, 1,  -1, 1,-1,   1, 1, 1,   1, 1,-1,
            -1,-1, 1,  -1,-1,-1,   1,-1,-1,  -1,-1, 1,   1,-1,-1,   1,-1, 1
        ];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_vao != 0) GL.DeleteVertexArray(_vao);
        if (_vbo != 0) GL.DeleteBuffer(_vbo);
        if (_program != 0) GL.DeleteProgram(_program);
    }

    private readonly record struct SkyColorKeyframe(
        double Time, Vector3 Zenith, Vector3 Horizon, Vector3 UpperHorizon);
}
