#version 330 core
in vec3 vCubeDirection;

uniform vec3 uCameraRight;
uniform vec3 uCameraUp;
uniform vec3 uCameraForward;
uniform vec3 uZenithColor;
uniform vec3 uHorizonColor;
uniform vec3 uUpperHorizonColor;

out vec4 FragColor;

void main()
{
    // Convert the camera-local cube direction into a world-space view ray.
    // The sky remains aligned to world-up while the camera looks around.
    vec3 worldDirection = normalize(
        uCameraRight * vCubeDirection.x +
        uCameraUp * vCubeDirection.y -
        uCameraForward * vCubeDirection.z);

    float elevation = clamp(worldDirection.y, 0.0, 1.0);
    float horizonToBand = smoothstep(0.0, 0.24, elevation);
    float bandToZenith = smoothstep(0.24, 0.88, elevation);

    vec3 lowerSky = mix(uHorizonColor, uUpperHorizonColor, horizonToBand);
    vec3 skyColor = mix(lowerSky, uZenithColor, bandToZenith);
    FragColor = vec4(skyColor, 1.0);
}
