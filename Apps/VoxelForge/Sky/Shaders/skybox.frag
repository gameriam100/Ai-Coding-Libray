#version 330 core
in vec3 vCubeDirection;

uniform vec3 uCameraRight;
uniform vec3 uCameraUp;
uniform vec3 uCameraForward;
uniform vec3 uCameraPosition;
uniform float uCloudRenderDistance;
uniform vec3 uVoidColor;
uniform float uVoidTransitionStart;
uniform float uVoidTransitionEnd;
uniform int uVoidTransitionEnabled;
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

float hashCloudCell(vec2 p)
{
    p = fract(p * vec2(127.1, 311.7));
    p += dot(p, p + 19.19);
    return fract(p.x * p.y);
}

// Stage H: configurable, slowly drifting world-space cloud cells.
float cloudCellDensity(vec3 worldPos)
{
    vec2 cell = floor(worldPos.xz / uCloudCellSize);
    float density = 0.0;

    for (int z = -1; z <= 1; ++z)
    {
        for (int x = -1; x <= 1; ++x)
        {
            vec2 id = cell + vec2(float(x), float(z));
            float seed = hashCloudCell(id);
            if (seed < 1.0 - uCloudCoverage) continue;

            vec2 jitter = vec2(hashCloudCell(id + 13.7), hashCloudCell(id + 41.3));
            vec2 centerXZ = (id + 0.20 + jitter * 0.60) * uCloudCellSize;
            float halfX = uCloudCellSize * mix(0.19, 0.29, hashCloudCell(id + 7.1));
            float halfZ = uCloudCellSize * mix(0.19, 0.29, hashCloudCell(id + 29.4));
            float cloudThickness = uCloudTopHeight - uCloudBaseHeight;
            float centerY = uCloudBaseHeight + cloudThickness * (0.25 + hashCloudCell(id + 61.8) * 0.50);
            float halfY = cloudThickness * mix(0.18, 0.30, hashCloudCell(id + 83.2));

            vec3 q = abs(vec3(
                (worldPos.x - centerXZ.x) / halfX,
                (worldPos.y - centerY) / halfY,
                (worldPos.z - centerXZ.y) / halfZ));
            float boxDistance = max(q.x, max(q.y, q.z));
            float edge = 1.0 - smoothstep(0.78, 1.06, boxDistance);
            density = max(density, edge);
        }
    }
    return density;
}

void main()
{
    vec3 worldDirection = normalize(
        uCameraRight * vCubeDirection.x +
        uCameraUp * vCubeDirection.y -
        uCameraForward * vCubeDirection.z);

    float elevation = clamp(worldDirection.y, 0.0, 1.0);
    float horizonToBand = smoothstep(0.0, 0.24, elevation);
    float bandToZenith = smoothstep(0.24, 0.88, elevation);
    vec3 lowerSky = mix(uHorizonColor, uUpperHorizonColor, horizonToBand);
    vec3 skyColor = mix(lowerSky, uZenithColor, bandToZenith);

    // Stage D: world-space lower-sky transition remains stable as the camera rotates.
    if (uVoidTransitionEnabled != 0)
    {
        float voidBlend = 1.0 - smoothstep(
            uVoidTransitionEnd, uVoidTransitionStart, worldDirection.y);
        skyColor = mix(skyColor, uVoidColor, clamp(voidBlend, 0.0, 1.0));
    }

    // Stage E: a soft-edged sun disc, visible only above the horizon.
    if (uSunEnabled != 0)
    {
        float sunDot = dot(worldDirection, normalize(uSunDirection));
        float sunDisc = smoothstep(cos(uSunAngularRadius * 1.8), cos(uSunAngularRadius), sunDot);
        float sunVisibility = smoothstep(-0.035, 0.025, uSunDirection.y);
        skyColor = mix(skyColor, uSunColor, sunDisc * sunVisibility);
    }

    // Stage F: a softly antialiased moon with a phase-dependent terminator.
    if (uMoonEnabled != 0)
    {
        float moonDot = dot(worldDirection, normalize(uMoonDirection));
        float moonDisc = smoothstep(cos(uMoonAngularRadius * 1.8), cos(uMoonAngularRadius), moonDot);
        float moonVisibility = smoothstep(-0.035, 0.025, uMoonDirection.y);
        float moonIllumination = smoothstep(-0.10, 0.10, dot(-normalize(worldDirection), normalize(uSunDirection)));
        float moonLight = moonDisc * moonVisibility * moonIllumination;
        skyColor = mix(skyColor, uMoonColor, moonLight);
    }

    // Stage G: deterministic spherical star field, revealed gradually as daylight fades.
    if (uStarsEnabled != 0)
    {
        const float TWO_PI = 6.28318530718;
        vec2 starUv = vec2(
            atan(worldDirection.z, worldDirection.x) / TWO_PI + 0.5,
            asin(clamp(worldDirection.y, -1.0, 1.0)) / 3.14159265359 + 0.5);
        vec2 starGrid = starUv * vec2(720.0, 360.0);
        vec2 starCell = floor(starGrid);
        vec2 localCell = fract(starGrid);
        float starSeed = hashCloudCell(starCell + 91.7);
        float starVisibility = 1.0 - smoothstep(-0.18, 0.12, uSunDirection.y);
        if (starSeed > 0.988)
        {
            vec2 starPosition = vec2(
                hashCloudCell(starCell + 17.1),
                hashCloudCell(starCell + 53.9));
            float starRadius = mix(0.08, 0.20, hashCloudCell(starCell + 31.4));
            float starDistance = length(localCell - starPosition);
            float starDisc = 1.0 - smoothstep(starRadius * 0.45, starRadius, starDistance);
            float twinkleRate = mix(1.2, 3.8, hashCloudCell(starCell + 71.2));
            float twinklePhase = hashCloudCell(starCell + 11.6) * TWO_PI;
            float twinkle = 0.72 + 0.28 * sin(uSkyTime * TWO_PI * twinkleRate + twinklePhase);
            float starAlpha = starDisc * starVisibility * twinkle * uStarIntensity;
            skyColor = mix(skyColor, uStarColor, clamp(starAlpha, 0.0, 1.0));
        }
    }

    // Adaptive world-space ray marching retains the existing clouds and keeps
    // their apparent positions stable as the camera moves and turns.
    if (uCloudsEnabled != 0 && abs(worldDirection.y) > 0.0005)
    {
        float t0 = (uCloudBaseHeight - uCameraPosition.y) / worldDirection.y;
        float t1 = (uCloudTopHeight - uCameraPosition.y) / worldDirection.y;
        float rayStart = max(min(t0, t1), 0.0);
        float rayEnd = min(max(t0, t1), uCloudRenderDistance);
        if (rayEnd > rayStart)
        {
            float segmentLength = rayEnd - rayStart;
            int steps = int(clamp(ceil(segmentLength / 2.0), 24.0, 512.0));
            float stepLength = segmentLength / float(steps);
            float opacity = 0.0;
            vec3 cloudLighting = vec3(0.0);

            for (int i = 0; i < 512; ++i)
            {
                if (i >= steps) break;
                float pixelJitter = fract(sin(dot(gl_FragCoord.xy, vec2(127.1, 311.7))) * 43758.5453);
                float t = rayStart + (float(i) + pixelJitter) * stepLength;
                vec3 samplePos = uCameraPosition + worldDirection * t;
                vec2 cloudDrift = vec2(uSkyTime * uCloudDriftSpeed, uSkyTime * uCloudDriftSpeed * 0.37);
                float density = cloudCellDensity(samplePos - vec3(cloudDrift.x, 0.0, cloudDrift.y));
                if (density > 0.015)
                {
                    float sampleAlpha = density * uCloudOpacity;
                    float remaining = 1.0 - opacity;
                    float cloudDaylight = smoothstep(-0.12, 0.16, uSunDirection.y);
                    vec3 nightCloudLight = uCloudColor * 0.24;
                    vec3 dayCloudLight = uCloudColor * (0.82 + 0.18 * max(uSunDirection.y, 0.0));
                    vec3 sunsetTint = mix(vec3(1.0), uSunColor, (1.0 - cloudDaylight) * 0.30);
                    vec3 sampleLight = mix(nightCloudLight, dayCloudLight * sunsetTint, cloudDaylight);
                    cloudLighting += sampleLight * sampleAlpha * remaining;
                    opacity += sampleAlpha * remaining;
                    if (opacity > 0.90) break;
                }
            }
            if (opacity > 0.0)
            {
                vec3 cloudColor = cloudLighting / max(opacity, 0.001);
                skyColor = mix(skyColor, cloudColor, min(opacity, 0.90));
            }
        }
    }

    FragColor = vec4(skyColor, 1.0);
}
