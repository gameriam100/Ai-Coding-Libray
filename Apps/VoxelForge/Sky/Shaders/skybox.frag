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
uniform float uSunDiscOuterDot;
uniform float uSunDiscInnerDot;
uniform float uMoonDiscOuterDot;
uniform float uMoonDiscInnerDot;
uniform float uSunVisibility;
uniform float uMoonVisibility;
uniform float uHorizonStart;

out vec4 FragColor;

void main()
{
    vec2 screen = vUv * 2.0 - 1.0;
    vec3 ray = uCameraForward
        + uCameraRight * (screen.x * uHorizontalTan)
        + uCameraUp * (screen.y * uVerticalTan);
    vec3 direction = ray * inversesqrt(max(dot(ray, ray), 0.000001));

    float elevation = direction.y;
    // -0.16 is the 1.6 sky. With the haze on it is 0, so that everything below the horizon
    // is the colour distant blocks fade into (keep in step with ApplyHaze in RendererTypes.cs).
    float horizonBlend = smoothstep(uHorizonStart, 0.24, elevation);
    float zenithBlend = smoothstep(0.20, 0.86, elevation);
    vec3 sky = mix(mix(uHorizonColor, uUpperHorizonColor, horizonBlend),
                   uZenithColor, zenithBlend);

    if (uSunEnabled != 0)
    {
        float sunDisc = smoothstep(
            uSunDiscOuterDot,
            uSunDiscInnerDot,
            dot(direction, uSunDirection));
        sky = mix(sky, uSunColor, sunDisc * uSunVisibility);
    }

    if (uMoonEnabled != 0)
    {
        float moonDisc = smoothstep(
            uMoonDiscOuterDot,
            uMoonDiscInnerDot,
            dot(direction, uMoonDirection));
        sky = mix(sky, uMoonColor, moonDisc * uMoonVisibility);
    }

    FragColor = vec4(sky, 1.0);
}
