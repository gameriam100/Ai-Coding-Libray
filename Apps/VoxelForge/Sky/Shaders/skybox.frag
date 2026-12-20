#version 330 core
in vec3 vCubeDirection;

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
uniform sampler2D uCloudNoiseBase;
uniform sampler2D uCloudNoiseMid;
uniform sampler2D uCloudNoiseFine;

out vec4 FragColor;

float hash31(vec3 p)
{
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float sampleNoise(sampler2D noiseMap, vec2 p, float period)
{
    vec2 cell = mod(floor(p), vec2(period));
    vec2 blend = fract(p);
    blend = blend * blend * (3.0 - 2.0 * blend);
    vec2 uv = (cell + blend + vec2(0.5)) / period;
    return texture(noiseMap, uv).r;
}

float cloudNoise(vec2 p)
{
    float n = sampleNoise(uCloudNoiseBase, p, 256.0) * 0.57;
    n += sampleNoise(uCloudNoiseMid, p * 2.03125 + 17.4, 520.0) * 0.28;
    n += sampleNoise(uCloudNoiseFine, p * 4.0625 - 9.2, 1040.0) * 0.15;
    return n;
}

void main()
{
    // Cube vertices are already expressed in world axes. The view matrix
    // rotates the cube for the camera; applying the camera basis again here
    // would rotate the sky twice and make it swim as the camera turns.
    vec3 worldDirection = normalize(vCubeDirection);

    float elevation = worldDirection.y;
    float horizonToBand = smoothstep(-0.18, 0.22, elevation);
    float bandToZenith = smoothstep(0.24, 0.88, elevation);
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

    // One intersection and three cached lattice samples replace repeated
    // per-pixel hash functions while retaining smooth three-octave noise.
    if (uCloudsEnabled != 0 && worldDirection.y > 0.035)
    {
        float cloudHeight = (uCloudBaseHeight + uCloudTopHeight) * 0.5;
        float distanceToLayer = (cloudHeight - uCameraPosition.y) / worldDirection.y;
        if (distanceToLayer > 0.0 && distanceToLayer < uCloudRenderDistance)
        {
            vec3 cloudPosition = uCameraPosition + worldDirection * distanceToLayer;
            vec2 drift = vec2(uSkyTime * uCloudDriftSpeed,
                              uSkyTime * uCloudDriftSpeed * 0.37);
            float cloudCellDensity = max(8.0, uCloudCellSize);
            vec2 cloudUv = (cloudPosition.xz - drift) / cloudCellDensity;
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
