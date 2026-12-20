#version 330 core
layout(location = 0) in vec3 aPosition;

uniform mat4 uViewProjection;

out vec3 vCubeDirection;

void main()
{
    vCubeDirection = aPosition;
    vec4 clip = vec4(aPosition, 1.0) * uViewProjection;
    // Keep the skybox at the far depth plane. It is drawn after opaque geometry
    // with LEQUAL depth testing, so covered pixels reject the sky fragment.
    gl_Position = clip.xyww;
}
