#version 330 core
in vec3 vCubeDirection;

uniform vec3 uCameraRight;
uniform vec3 uCameraUp;
uniform vec3 uCameraForward;
uniform vec3 uCameraPosition;
uniform float uCloudRenderDistance;
uniform vec3 uZenithColor;
uniform vec3 uHorizonColor;
uniform vec3 uUpperHorizonColor;
uniform vec3 uSunDirection;
uniform vec3 uMoonDirection;
uniform vec3 uSunColor;
uniform vec3 uMoonColor;
uniform int uSunEnabled;
uniform int uMoonEnabled;
uniform float uSunAngularRadius;
uniform float uMoonAngularRadius;
uniform int uStarsEnabled;
uniform vec3 uStarColor;
uniform float uStarIntensity;
uniform float uSkyTime;
uniform int uCloudsEnabled;
uniform float uCloudBaseHeight;
uniform float uCloudTopHeight;
uniform float uCloudCellSize;
uniform float uCloudCoverage;
uniform float uCloudOpacity;
uniform float uCloudDriftSpeed;
uniform vec3 uCloudColor;

out vec4 FragColor;

float hash3(vec3 p)
{
    p = fract(p * 0.1031);
    p += dot(p, p.yxz + 33.33);
    return fract((p.x + p.y) * p.z);
}

float hash2(vec2 p)
{
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float valueNoise(vec2 p)
{
    vec2 cell = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash2(cell);
    float b = hash2(cell + vec2(1.0, 0.0));
    float c = hash2(cell + vec2(0.0, 1.0));
    float d = hash2(cell + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float cloudDensity(vec2 worldXZ)
{
    float scale = max(uCloudCellSize, 24.0);
    vec2 p = worldXZ / scale;
    float broad = valueNoise(p * 0.72);
    float detail = valueNoise(p * 1.85 + vec2(17.3, 9.1));
    float shape = broad * 0.78 + detail * 0.22;
    float threshold = mix(0.78, 0.48, clamp(uCloudCoverage, 0.0, 1.0));
    return smoothstep(threshold - 0.07, threshold + 0.09, shape);
}

void main()
{
    // Convert the camera-relative cube ray back to a world-space direction.
    // This keeps the sky anchored to the world while the camera rotates.
    vec3 worldDirection = normalize(
        uCameraRight * vCubeDirection.x +
        uCameraUp * vCubeDirection.y -
        uCameraForward * vCubeDirection.z);

    float elevation = clamp(worldDirection.y, 0.0, 1.0);
    float horizonToBand = smoothstep(0.0, 0.24, elevation);
    float bandToZenith = smoothstep(0.24, 0.88, elevation);
    vec3 lowerSky = mix(uHorizonColor, uUpperHorizonColor, horizonToBand);
    vec3 skyColor = mix(lowerSky, uZenithColor, bandToZenith);

    // Sun and moon use twice their previous angular radius.
    if (uSunEnabled != 0)
    {
        float sunDot = dot(worldDirection, normalize(uSunDirection));
        float sunDisc = smoothstep(cos(uSunAngularRadius * 1.8), cos(uSunAngularRadius), sunDot);
        float sunVisibility = smoothstep(-0.035, 0.025, uSunDirection.y);
        skyColor = mix(skyColor, uSunColor, sunDisc * sunVisibility);
    }

    if (uMoonEnabled != 0)
    {
        float moonDot = dot(worldDirection, normalize(uMoonDirection));
        float moonDisc = smoothstep(cos(uMoonAngularRadius * 1.8), cos(uMoonAngularRadius), moonDot);
        float moonVisibility = smoothstep(-0.035, 0.025, uMoonDirection.y);
        float moonIllumination = smoothstep(-0.10, 0.10,
            dot(-normalize(worldDirection), normalize(uSunDirection)));
        skyColor = mix(skyColor, uMoonColor, moonDisc * moonVisibility * moonIllumination);
    }

    // Sparse 3D hash cells avoid the latitude/longitude rows of an equirectangular grid.
    if (uStarsEnabled != 0)
    {
        vec3 starCell = floor(worldDirection * 240.0);
        float seed = hash3(starCell + 19.7);
        if (seed > 0.99965)
        {
            vec3 jitter = vec3(
                hash3(starCell + 3.1),
                hash3(starCell + 7.7),
                hash3(starCell + 13.9));
            vec3 starDirection = normalize(starCell + mix(vec3(0.18), vec3(0.82), jitter));
            float starDot = dot(worldDirection, starDirection);
            float radius = mix(0.0010, 0.0018, hash3(starCell + 29.4));
            float starDisc = smoothstep(cos(radius * 1.5), cos(radius), starDot);
            float night = 1.0 - smoothstep(-0.18, 0.12, uSunDirection.y);
            float twinkle = 0.86 + 0.14 * sin(uSkyTime * 6.2831853 *
                mix(0.7, 2.1, hash3(starCell + 41.2)) + seed * 6.2831853);
            skyColor = mix(skyColor, uStarColor,
                clamp(starDisc * night * twinkle * uStarIntensity, 0.0, 1.0));
        }
    }

    // One world-space cloud-plane sample per pixel replaces up to 512 ray-march steps.
    // A smooth noise field removes the old blocky cell edges and gray square artifacts.
    if (uCloudsEnabled != 0 && worldDirection.y > 0.035)
    {
        float cloudHeight = (uCloudBaseHeight + uCloudTopHeight) * 0.5;
        float rayDistance = (cloudHeight - uCameraPosition.y) / worldDirection.y;
        if (rayDistance > 0.0 && rayDistance < uCloudRenderDistance)
        {
            vec3 cloudWorld = uCameraPosition + worldDirection * rayDistance;
            vec2 drift = vec2(uSkyTime * uCloudDriftSpeed,
                              uSkyTime * uCloudDriftSpeed * 0.37);
            float density = cloudDensity(cloudWorld.xz - drift);
            if (density > 0.01)
            {
                float daylight = smoothstep(-0.12, 0.20, uSunDirection.y);
                float sunset = 1.0 - smoothstep(0.02, 0.42, abs(uSunDirection.y));
                vec3 nightTint = vec3(0.34, 0.40, 0.58);
                vec3 dayTint = uCloudColor * (0.88 + 0.12 * max(uSunDirection.y, 0.0));
                vec3 sunsetTint = mix(dayTint, vec3(1.0, 0.58, 0.38), sunset * 0.72);
                vec3 cloudLight = mix(nightTint, sunsetTint, daylight);
                float alpha = density * uCloudOpacity;
                skyColor = mix(skyColor, cloudLight, alpha);
            }
        }
    }

    FragColor = vec4(skyColor, 1.0);
}
