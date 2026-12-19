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

out vec4 FragColor;

float hashCloudCell(vec2 p)
{
    p = fract(p * vec2(127.1, 311.7));
    p += dot(p, p + 19.19);
    return fract(p.x * p.y);
}

// Preserve the current sparse 3D cloud chunks while the new skybox replaces
// only the sky geometry. Stage H will move these values into cloud config.
float cloudCellDensity(vec3 worldPos)
{
    const float cellSize = 64.0;
    const float cloudBase = 34.0;
    vec2 cell = floor(worldPos.xz / cellSize);
    float density = 0.0;

    for (int z = -1; z <= 1; ++z)
    {
        for (int x = -1; x <= 1; ++x)
        {
            vec2 id = cell + vec2(float(x), float(z));
            float seed = hashCloudCell(id);
            if (seed < 0.55) continue;

            vec2 jitter = vec2(hashCloudCell(id + 13.7), hashCloudCell(id + 41.3));
            vec2 centerXZ = (id + 0.20 + jitter * 0.60) * cellSize;
            float halfX = mix(12.0, 18.0, hashCloudCell(id + 7.1));
            float halfZ = mix(12.0, 18.0, hashCloudCell(id + 29.4));
            float centerY = cloudBase + 4.0 + hashCloudCell(id + 61.8) * 5.0;
            float halfY = mix(3.5, 5.0, hashCloudCell(id + 83.2));

            vec3 q = abs(vec3(
                (worldPos.x - centerXZ.x) / halfX,
                (worldPos.y - centerY) / halfY,
                (worldPos.z - centerXZ.y) / halfZ));
            float boxDistance = max(q.x, max(q.y, q.z));
            float edge = 1.0 - smoothstep(0.82, 1.04, boxDistance);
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

    // Adaptive world-space ray marching retains the existing clouds and keeps
    // their apparent positions stable as the camera moves and turns.
    const float cloudBase = 34.0;
    const float cloudTop = 48.0;
    if (abs(worldDirection.y) > 0.0005)
    {
        float t0 = (cloudBase - uCameraPosition.y) / worldDirection.y;
        float t1 = (cloudTop - uCameraPosition.y) / worldDirection.y;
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
                float density = cloudCellDensity(samplePos);
                if (density > 0.015)
                {
                    float sampleAlpha = density * 0.22;
                    float remaining = 1.0 - opacity;
                    cloudLighting += vec3(0.98, 0.99, 1.0) * sampleAlpha * remaining;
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
