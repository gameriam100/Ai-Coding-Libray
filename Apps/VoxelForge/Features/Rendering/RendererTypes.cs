using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private readonly record struct GraphicsRegionKey(int X, int Y, int Z);
    private readonly record struct RenderChunkEntry(
        GraphicsRegionKey Region, Matrix4 RegionModel, int ChunkX, int ChunkY, int ChunkZ, ChunkGpuMesh Mesh);
    private readonly record struct RenderRegionEntry(GraphicsRegionKey Region, Matrix4 RegionModel, int FirstChunkIndex, int ChunkCount);
    private sealed record ChunkGpuMesh(int VertexOffsetBytes, int VertexCount,
        int IndexCount, int VertexCapacityBytes, int LightSlot, bool FarOnly)
    {
        public int BaseVertex => VertexOffsetBytes / PackedVoxelVertexBuilder.Stride;
    }

    private const string PresentVertexShader = """
        #version 330 core
        out vec2 vUv;
        void main()
        {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            vUv = p;
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    private const string PresentFragmentShader = """
        #version 330 core
        in vec2 vUv;
        uniform sampler2D uSource;
        uniform vec2 uUvScale;
        uniform vec2 uUvMax;
        out vec4 FragColor;
        void main() { FragColor = texture(uSource, min(vUv * uUvScale, uUvMax)); }
        """;

    // Distance fade into the sky gradient of the view direction (see Sky/Shaders/skybox.frag),
    // (only with Far fade on) and the dot dissolve at the render distance. With both on the haze stays thin enough
    // (uHazeCap) for them to show against the sky.
    private const string HazeFunctions = """
        uniform vec3 uHazeHorizon;
        uniform vec3 uHazeUpper;
        uniform vec3 uHazeZenith;
        uniform vec4 uFog; // horizontal start, end, vertical start, end
        uniform vec4 uDots; // the same four for the dots
        uniform float uHazeCap;
        vec3 ApplyHaze(vec3 color, vec3 delta)
        {
            float fade = max(smoothstep(uFog.x, uFog.y, length(delta.xz)),
                             smoothstep(uFog.z, uFog.w, abs(delta.y)));
            if (fade <= 0.0) return color;
            float elevation = delta.y / max(length(delta), 0.0001);
            vec3 sky = mix(mix(uHazeHorizon, uHazeUpper, smoothstep(0.0, 0.24, elevation)),
                           uHazeZenith, smoothstep(0.20, 0.86, elevation));
            return mix(color, sky, fade * uHazeCap);
        }
        // True where this pixel is one of the holes: a 4x4 ordered pattern, four dots to the
        // block, anchored to the world on the face plane so it does not crawl with the camera.
        // fade is a level swap (RegionFade.Code), 0 for none.
        bool Dissolved(vec3 world, vec3 normal, vec3 delta, int fade)
        {
            vec3 n = abs(normal);
            vec2 plane = n.y >= n.x && n.y >= n.z ? world.xz : (n.x >= n.z ? world.zy : world.xy);
            ivec2 at = ivec2(floor(plane * 4.0)) & 3;
            const int order[16] = int[16](0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5);
            int dotValue = order[at.y * 4 + at.x];
            if (fade != 0 && (fade >= 32) != (dotValue < (fade & 31))) return true;
            float cover = min(1.0 - smoothstep(uDots.x, uDots.y, length(delta.xz)),
                              1.0 - smoothstep(uDots.z, uDots.w, abs(delta.y)));
            return (float(dotValue) + 0.5) / 16.0 >= cover;
        }

        """;

    // Light volume lookup and shading shared by the block and ray shaders, so both
    // representations of a block look the same.
    private const string ShadeFunctions = """
        uniform sampler2DArray uAtlas;
        uniform sampler3D uLight;
        uniform vec3 uLightTexel;
        uniform vec3 uCameraPosition;
        uniform vec3 uSunDirection;
        uniform float uAmbientIntensity;
        uniform float uDirectIntensity;
        uniform vec3 uSunColor;
        // Red is skylight, green block light, sampled half a cell in front of the face.
        vec2 ChunkLight(int slot, vec3 chunkPosition, vec3 normal)
        {
            vec3 local = clamp(chunkPosition + normal * 0.5 + 1.0, vec3(0.5), vec3(17.5));
            vec3 origin = vec3(float(slot % 14), float((slot / 14) % 14), float(slot / 196)) * 18.0;
            return textureLod(uLight, (origin + local) * uLightTexel, 0.0).rg;
        }
        vec3 Shade(vec3 albedo, vec3 normal, vec2 light)
        {
            float sun = max(dot(normal, normalize(uSunDirection)), 0.0);
            float skyVisibility = clamp(light.r, 0.0, 1.0);
            // A bad/missing skylight sample must not erase the scene's ambient daylight.
            // Skylight attenuates direct sun strongly, but only halves ambient light at zero.
            float faceLight = max(0.0,
                uAmbientIntensity * mix(0.50, 1.0, skyVisibility) +
                uDirectIntensity * sun * skyVisibility);
            float orientation = mix(0.62, 1.0, clamp(normal.y * 0.5 + 0.5, 0.0, 1.0));
            // The 1.6 steps (FaceShading); skylight with soft corners stays smooth on top.
            float faceStep = 0.04 + floor(clamp((faceLight * orientation - 0.04) / 0.96, 0.0, 1.0) * 7.0 + 0.5) / 7.0 * 0.96;
            float brightness = clamp(max(faceStep, light.g * 0.96), 0.04, 1.0);
            float warmSun = clamp(uDirectIntensity * sun * 0.40, 0.0, 0.40) * skyVisibility;
            vec3 lightTint = mix(vec3(1.0), vec3(1.0, 0.86, 0.68), clamp(light.g * 0.55, 0.0, 0.55));
            return albedo * brightness * mix(vec3(1.0), uSunColor, warmSun) * lightTint;
        }
        """;

    private const string BlockVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPackedPosition;
        layout(location=1) in float aNormalIndex;
        layout(location=2) in vec2 aPackedUv;
        layout(location=3) in float aLayer;
        uniform mat4 uModelViewProjection;
        uniform vec3 uRegionTranslation;
        flat out vec3 vNormal;
        flat out int vSimplifiedLight;
        out vec3 vWorldPosition;
        out vec3 vRegionPosition;
        out vec2 vUv;
        flat out float vLayer;
        vec3 DecodeNormal(int normalIndex)
        {
            if (normalIndex == 0) return vec3(0.0, 1.0, 0.0);
            if (normalIndex == 1) return vec3(0.0, -1.0, 0.0);
            if (normalIndex == 2) return vec3(1.0, 0.0, 0.0);
            if (normalIndex == 3) return vec3(-1.0, 0.0, 0.0);
            if (normalIndex == 4) return vec3(0.0, 0.0, 1.0);
            return vec3(0.0, 0.0, -1.0);
        }
        void main()
        {
            vec3 regionPosition = aPackedPosition * 32.0;
            vRegionPosition = regionPosition;
            vWorldPosition = regionPosition + uRegionTranslation;
            gl_Position = vec4(regionPosition, 1.0) * uModelViewProjection;
            int packedNormal = int(aNormalIndex + 0.5); // bit 3: interior, bit 4: simplified exterior lighting
            vSimplifiedLight = (packedNormal & (8 | 16)) == 0 ? 0 : 1;
            vNormal = DecodeNormal(packedNormal & 7);
            vUv = aPackedUv * 16.0;
            vLayer = aLayer;
        }
        """;

    private const string BlockFragmentShader = """
        #version 330 core
        flat in vec3 vNormal;
        flat in int vSimplifiedLight;
        in vec3 vWorldPosition;
        in vec3 vRegionPosition;
        in vec2 vUv;
        flat in float vLayer;
        uniform int uLightSlots[8];
        uniform int uFade;
        out vec4 FragColor;

        """ + HazeFunctions + ShadeFunctions + """
        void main()
        {
            vec4 texel = texture(uAtlas, vec3(vUv, vLayer));
        #ifdef VF_DOTS
            // Only this variant can discard, so the other keeps early depth testing.
            if (Dissolved(vWorldPosition, vNormal, vWorldPosition - uCameraPosition, uFade)) discard;
        #endif
            vec3 owner = clamp(floor((vRegionPosition - vNormal * 0.01) / 16.0), 0.0, 1.0);
            int slot = uLightSlots[int(owner.x + 2.0 * owner.y + 4.0 * owner.z)];
            vec2 light = ChunkLight(slot & 0xFFFF, vRegionPosition - owner * 16.0, vNormal);
            if ((slot & 0x40000000) != 0) light.r = 1.0;
            if (vSimplifiedLight != 0) light.r = 1.0;
            vec3 color = Shade(texel.rgb, vNormal, light);
            FragColor = vec4(ApplyHaze(color, vWorldPosition - uCameraPosition), texel.a);
        }
        """;

    private const string ParticleVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPosition;
        layout(location=1) in vec3 iPosition;
        layout(location=2) in float iSize;
        layout(location=3) in vec4 iColor;
        layout(location=4) in vec3 iRotation;
        uniform mat4 uView;
        uniform mat4 uProjection;
        out vec4 vColor;
        vec3 rotateParticle(vec3 p, vec3 r)
        {
            float cx=cos(r.x), sx=sin(r.x), cy=cos(r.y), sy=sin(r.y), cz=cos(r.z), sz=sin(r.z);
            vec3 q = vec3(p.x, p.y*cx-p.z*sx, p.y*sx+p.z*cx);
            q = vec3(q.x*cy+q.z*sy, q.y, -q.x*sy+q.z*cy);
            return vec3(q.x*cz-q.y*sz, q.x*sz+q.y*cz, q.z);
        }
        void main()
        {
            vec3 worldPosition = iPosition + rotateParticle(aPosition * iSize, iRotation);
            gl_Position = vec4(worldPosition, 1.0) * uView * uProjection;
            vColor = iColor;
        }
        """;

    private const string ParticleFragmentShader = """
        #version 330 core
        in vec4 vColor;
        out vec4 FragColor;
        void main() { FragColor = vColor; }
        """;

    private const string OverlayVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPosition;
        layout(location=1) in vec4 aColor;
        uniform mat4 uView;
        uniform mat4 uProjection;
        out vec4 vColor;
        out vec3 vWorldPosition;
        void main()
        {
            gl_Position = vec4(aPosition, 1.0) * uView * uProjection;
            vColor = aColor;
            vWorldPosition = aPosition;
        }
        """;

    private const string OverlayFragmentShader = """
        #version 330 core
        in vec4 vColor;
        in vec3 vWorldPosition;
        uniform int uDistanceFadeEnabled;
        uniform vec3 uFadeOrigin;
        uniform float uFadeStartSquared;
        uniform float uFadeEndSquared;
        out vec4 FragColor;
        void main()
        {
            float fade = 1.0;
            if (uDistanceFadeEnabled != 0)
            {
                vec3 delta = vWorldPosition - uFadeOrigin;
                float distanceSquared = dot(delta, delta);
                fade = 1.0 - smoothstep(uFadeStartSquared, uFadeEndSquared, distanceSquared);
            }
            FragColor = vec4(vColor.rgb, vColor.a * fade);
        }
        """;

    private const string LineVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPosition;
        uniform mat4 uModel;
        uniform mat4 uView;
        uniform mat4 uProjection;
        void main() { gl_Position = vec4(aPosition, 1.0) * uModel * uView * uProjection; }
        """;

    private const string LineFragmentShader = """
        #version 330 core
        uniform vec4 uColor;
        out vec4 FragColor;
        void main() { FragColor = uColor; }
        """;

}
