#version 330 core

in vec2 vUv;

uniform vec3 uCameraForward;
uniform vec3 uCameraRight;
uniform vec3 uCameraUp;
uniform float uHorizontalTan;
uniform float uVerticalTan;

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

void main()
{
    vec2 screen = vUv * 2.0 - 1.0;
    vec3 viewRay = uCameraForward
        + uCameraRight * (screen.x * uHorizontalTan)
        + uCameraUp * (screen.y * uVerticalTan);
    vec3 direction = normalize(viewRay);

    float elevation = direction.y;
    float horizonBlend = smoothstep(-0.16, 0.24, elevation);
    float zenithBlend = smoothstep(0.20, 0.86, elevation);
    vec3 horizonBand = mix(uHorizonColor, uUpperHorizonColor, horizonBlend);
    vec3 sky = mix(horizonBand, uZenithColor, zenithBlend);

    float sunHeight = uSunDirection.y;
    float sunVisibility = smoothstep(-0.075, 0.035, sunHeight);
    float horizonBandMask = 1.0 - smoothstep(0.02, 0.42, abs(elevation));
    vec3 sunAcrossHorizon = vec3(uSunDirection.x, 0.0, uSunDirection.z);
    float sunHorizontalLength = dot(sunAcrossHorizon, sunAcrossHorizon);
    sunAcrossHorizon = sunHorizontalLength > 0.000001
        ? sunAcrossHorizon * inversesqrt(sunHorizontalLength)
        : vec3(1.0, 0.0, 0.0);
    float horizonAlignment = max(dot(direction, sunAcrossHorizon), 0.0);
    float horizonGlow = smoothstep(0.58, 0.98, horizonAlignment) *
                        horizonBandMask * sunVisibility;
    vec3 glowColor = mix(vec3(1.0, 0.36, 0.16), uSunColor, 0.45);
    sky = mix(sky, glowColor, horizonGlow * 0.22);

    if (uSunEnabled != 0)
    {
        float sunDot = dot(direction, uSunDirection);
        float sunDisc = smoothstep(
            cos(uSunAngularRadius * 1.18),
            cos(uSunAngularRadius * 0.88),
            sunDot);
        sky = mix(sky, uSunColor, sunDisc * sunVisibility);
    }

    if (uMoonEnabled != 0)
    {
        float moonDot = dot(direction, uMoonDirection);
        float moonDisc = smoothstep(
            cos(uMoonAngularRadius * 1.20),
            cos(uMoonAngularRadius * 0.88),
            moonDot);
        float moonVisibility = 1.0 - smoothstep(-0.16, 0.08, sunHeight);
        float moonLight = smoothstep(-0.1, 0.15, dot(-direction, uSunDirection));
        sky = mix(sky, uMoonColor, moonDisc * moonVisibility * moonLight);
    }

    FragColor = vec4(sky, 1.0);
}
