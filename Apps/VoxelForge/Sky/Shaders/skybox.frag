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
uniform float uStarDensity;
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

float hash21(vec2 p)
{
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float hash31(vec3 p)
{
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float valueNoise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float cloudNoise(vec2 p)
{
    float n = valueNoise(p) * 0.57;
    n += valueNoise(p * 2.03 + 17.4) * 0.28;
    n += valueNoise(p * 4.07 - 9.2) * 0.15;
    return n;
}

void main()
{
    // Convert the camera-local cube ray into a world-space direction. The
    // sky has no camera translation, so its celestial landmarks stay fixed.
    vec3 worldDirection = normalize(
        uCameraRight * vCubeDirection.x +
        uCameraUp * vCubeDirection.y -
        uCameraForward * vCubeDirection.z);

    float elevation = worldDirection.y;
    float horizonToBand = smoothstep(-0.18, 0.22, elevation);
    float bandToZenith = smoothstep(0.22, 0.88, elevation);
    vec3 lowerSky = mix(uHorizonColor, uUpperHorizonColor, horizonToBand);
    vec3 skyColor = mix(lowerSky, uZenithColor, bandToZenith);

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

    // Sparse stars use a 3D direction-space cell hash rather than a latitude /
    // longitude grid, avoiding visible rows and reducing the number of stars.
    if (uStarsEnabled != 0)
    {
        vec3 starCell = floor(worldDirection * 42.0);
        float starSeed = hash31(starCell + 91.7);
        if (starSeed < uStarDensity)
        {
            vec3 jitter = vec3(
                hash31(starCell + 17.1),
                hash31(starCell + 53.9),
                hash31(starCell + 31.4));
            vec3 starDirection = normalize((starCell + mix(vec3(0.28), vec3(0.72), jitter)) / 42.0);
            float starDot = dot(worldDirection, starDirection);
            float starRadius = mix(0.0010, 0.0018, hash31(starCell + 7.3));
            float starDisc = smoothstep(cos(starRadius * 0.45), cos(starRadius), starDot);
            float starVisibility = 1.0 - smoothstep(-0.18, 0.12, uSunDirection.y);
            float twinkleRate = mix(0.8, 2.2, hash31(starCell + 71.2));
            float twinklePhase = hash31(starCell + 11.6) * 6.2831853;
            float twinkle = 0.82 + 0.18 * sin(uSkyTime * 6.2831853 * twinkleRate + twinklePhase);
            skyColor = mix(skyColor, uStarColor,
                starDisc * starVisibility * twinkle * uStarIntensity);
        }
    }

    // One intersection and three inexpensive noise octaves replace hundreds
    // of ray-march samples. The cloud layer is world-space stable and drifts
    // slowly with the sky clock.
    if (uCloudsEnabled != 0 && worldDirection.y > 0.035)
    {
        float cloudHeight = (uCloudBaseHeight + uCloudTopHeight) * 0.5;
        float distanceToLayer = (cloudHeight - uCameraPosition.y) / worldDirection.y;
        if (distanceToLayer > 0.0 && distanceToLayer < uCloudRenderDistance)
        {
            vec3 cloudPosition = uCameraPosition + worldDirection * distanceToLayer;
            vec2 drift = vec2(uSkyTime * uCloudDriftSpeed,
                              uSkyTime * uCloudDriftSpeed * 0.37);
            vec2 cloudUv = (cloudPosition.xz - drift) / max(8.0, uCloudCellSize);
            float cloudField = cloudNoise(cloudUv);
            float cloudMask = smoothstep(0.61 - uCloudCoverage * 0.25,
                                         0.73 - uCloudCoverage * 0.18, cloudField);
            float cloudAlpha = cloudMask * uCloudOpacity;

            float daylight = smoothstep(-0.12, 0.20, uSunDirection.y);
            float twilight = (1.0 - smoothstep(0.08, 0.48, abs(uSunDirection.y))) *
                             (1.0 - daylight * 0.55);
            vec3 nightCloud = vec3(0.19, 0.24, 0.36);
            vec3 dayCloud = uCloudColor * (0.86 + 0.14 * max(uSunDirection.y, 0.0));
            vec3 duskCloud = mix(vec3(0.82, 0.39, 0.31), uCloudColor, 0.18);
            vec3 cloudLighting = mix(nightCloud, dayCloud, daylight);
            cloudLighting = mix(cloudLighting, duskCloud, clamp(twilight, 0.0, 0.85));
            skyColor = mix(skyColor, cloudLighting, cloudAlpha);
        }
    }

    FragColor = vec4(skyColor, 1.0);
}
