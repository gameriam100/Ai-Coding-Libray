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
        int IndexCount, int BaseIndexCount, int VertexCapacityBytes)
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

    private const string BlockVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aPackedPosition;
        layout(location=1) in float aNormalIndex;
        layout(location=2) in vec2 aPackedUv;
        layout(location=3) in float aLayer;
        layout(location=4) in float aAo;
        layout(location=5) in float aSunlight;
        layout(location=6) in float aBlockLight;
        layout(location=7) in vec3 iOffset;
        layout(location=8) in float iLayer;
        layout(location=9) in vec2 iLight;
        uniform mat4 uModelViewProjection;
        uniform vec3 uRegionTranslation;
        uniform vec3 uSunDirection;
        out vec3 vNormal;
        out vec3 vWorldPosition;
        out vec2 vUv;
        out float vLayer;
        out float vAo;
        out float vSun;
        out float vSunlight;
        out float vBlockLight;
        vec3 DecodeNormal(float packedNormal)
        {
            int normalIndex = int(packedNormal + 0.5);
            if (normalIndex == 0) return vec3(0.0, 1.0, 0.0);
            if (normalIndex == 1) return vec3(0.0, -1.0, 0.0);
            if (normalIndex == 2) return vec3(1.0, 0.0, 0.0);
            if (normalIndex == 3) return vec3(-1.0, 0.0, 0.0);
            if (normalIndex == 4) return vec3(0.0, 0.0, 1.0);
            return vec3(0.0, 0.0, -1.0);
        }
        void main()
        {
            vec3 regionPosition = aPackedPosition * 32.0 + iOffset;
            vWorldPosition = regionPosition + uRegionTranslation;
            gl_Position = vec4(regionPosition, 1.0) * uModelViewProjection;
            vNormal = DecodeNormal(aNormalIndex);
            vUv = aPackedUv * 16.0;
            vLayer = aLayer + iLayer;
            vAo = aAo;
            vSun = max(dot(vNormal, normalize(uSunDirection)), 0.0);
            vSunlight = aSunlight - iLight.x;
            vBlockLight = max(aBlockLight, iLight.y);
        }
        """;

    private const string BlockFragmentShader = """
        #version 330 core
        in vec3 vNormal;
        in vec3 vWorldPosition;
        in vec2 vUv;
        in float vLayer;
        in float vAo;
        in float vSun;
        in float vSunlight;
        in float vBlockLight;
        uniform sampler2DArray uAtlas;
        uniform vec3 uCameraPosition;
        uniform int uAtmosphereEnabled;
        uniform int uSimpleDetailLighting;
        uniform float uEdgeFadeHorizontalStart;
        uniform float uEdgeFadeHorizontalEnd;
        uniform float uEdgeFadeVerticalStart;
        uniform float uEdgeFadeVerticalEnd;
        uniform float uLodFadeStartSquared;
        uniform float uLodFadeEndSquared;
        uniform int uLodFadeEnabled;
        uniform float uAmbientIntensity;
        uniform float uDirectIntensity;
        uniform vec3 uSunColor;
        uniform float uAtmosphereStartSquared;
        uniform float uAtmosphereEndSquared;
        out vec4 FragColor;
        float Bayer4Threshold(ivec2 cell)
        {
            int x = (cell.x % 4 + 4) % 4;
            int y = (cell.y % 4 + 4) % 4;
            const float matrix[16] = float[16](
                0.0, 8.0, 2.0, 10.0,
                12.0, 4.0, 14.0, 6.0,
                3.0, 11.0, 1.0, 9.0,
                15.0, 7.0, 13.0, 5.0);
            return (matrix[y * 4 + x] + 0.5) / 16.0;
        }
        void main()
        {
            vec4 texel = texture(uAtlas, vec3(vUv, vLayer));
            vec3 litColor;
            if (uSimpleDetailLighting != 0)
            {
                // Microvoxel detail keeps only a fixed ambient floor and one
                // directional face term; it skips AO, skylight, and block-light work.
                litColor = texel.rgb * (0.72 + 0.28 * vSun);
            }
            else
            {
                float faceLight = max(0.0, uAmbientIntensity + uDirectIntensity * vSun);
                float ambientOcclusion = mix(0.82, 1.0, clamp(vAo, 0.0, 1.0));
                float ambientExposure = mix(0.04, 1.0, clamp(vSunlight, 0.0, 1.0));
                float faceOrientationLight = mix(0.62, 1.0, clamp(vNormal.y * 0.5 + 0.5, 0.0, 1.0));
                float rawBlockLight = faceLight * ambientOcclusion * ambientExposure * faceOrientationLight;
                rawBlockLight = max(rawBlockLight, vBlockLight * 0.96);
                float lightStep = floor(clamp((rawBlockLight - 0.04) / 0.96, 0.0, 1.0) * 7.0 + 0.5) / 7.0;
                float blockLight = 0.04 + lightStep * 0.96;
                float warmSun = clamp(uDirectIntensity * vSun * 0.40, 0.0, 0.40);
                vec3 lightTint = mix(vec3(1.0), vec3(1.0, 0.86, 0.68), clamp(vBlockLight * 0.55, 0.0, 0.55));
                litColor = texel.rgb * blockLight * mix(vec3(1.0), uSunColor, warmSun) * lightTint;
            }
            vec3 cameraDelta = vWorldPosition - uCameraPosition;
            float distanceSquared = dot(cameraDelta, cameraDelta);
            vec3 horizonHaze = vec3(0.70, 0.81, 0.89);
            if (uAtmosphereEnabled != 0)
            {
                float atmosphericFade = smoothstep(uAtmosphereStartSquared, uAtmosphereEndSquared, distanceSquared);
                litColor = mix(litColor, horizonHaze, atmosphericFade);
            }
            float horizontalDistance = length(cameraDelta.xz);
            float verticalDistance = abs(cameraDelta.y);
            float horizontalFade = 1.0 - smoothstep(
                uEdgeFadeHorizontalStart, uEdgeFadeHorizontalEnd, horizontalDistance);
            float verticalFade = 1.0 - smoothstep(
                uEdgeFadeVerticalStart, uEdgeFadeVerticalEnd, verticalDistance);
            float edgeFade = min(horizontalFade, verticalFade);
            float lodFade = uLodFadeEnabled != 0
                ? 1.0 - smoothstep(uLodFadeStartSquared, uLodFadeEndSquared, distanceSquared)
                : 1.0;
            // Restore the original chunk fade-in/fade-out: ordered screen-space
            // dithering removes fragments at the render-distance boundary. Do not
            // tint disappearing terrain toward the pale horizon color.
            float combinedFade = min(edgeFade, lodFade);
            // Anchor the dissolve pattern in world space. Screen-space dithering changes
            // as the camera moves, making distant block faces shimmer and flicker.
            vec3 absNormal = abs(normalize(vNormal));
            vec2 fadeCell = absNormal.y >= absNormal.x && absNormal.y >= absNormal.z
                ? vWorldPosition.xz
                : (absNormal.x >= absNormal.z ? vWorldPosition.zy : vWorldPosition.xy);
            float dither = Bayer4Threshold(ivec2(floor(fadeCell * 4.0)));
            if (dither >= combinedFade) discard;
            FragColor = vec4(litColor, texel.a);
        }
        """;

    private const string BlockOpaqueFragmentShader = """
        #version 330 core
        in vec3 vNormal;
        in vec3 vWorldPosition;
        in vec2 vUv;
        in float vLayer;
        in float vAo;
        in float vSun;
        in float vSunlight;
        in float vBlockLight;
        uniform sampler2DArray uAtlas;
        uniform vec3 uCameraPosition;
        uniform int uAtmosphereEnabled;
        uniform int uSimpleDetailLighting;
        uniform float uAmbientIntensity;
        uniform float uDirectIntensity;
        uniform vec3 uSunColor;
        uniform float uAtmosphereStartSquared;
        uniform float uAtmosphereEndSquared;
        out vec4 FragColor;
        void main()
        {
            vec4 texel = texture(uAtlas, vec3(vUv, vLayer));
            vec3 litColor;
            if (uSimpleDetailLighting != 0)
            {
                litColor = texel.rgb * (0.72 + 0.28 * vSun);
            }
            else
            {
                float faceLight = max(0.0, uAmbientIntensity + uDirectIntensity * vSun);
                float ambientOcclusion = mix(0.82, 1.0, clamp(vAo, 0.0, 1.0));
                float ambientExposure = mix(0.04, 1.0, clamp(vSunlight, 0.0, 1.0));
                float faceOrientationLight = mix(0.62, 1.0, clamp(vNormal.y * 0.5 + 0.5, 0.0, 1.0));
                float rawBlockLight = faceLight * ambientOcclusion * ambientExposure * faceOrientationLight;
                rawBlockLight = max(rawBlockLight, vBlockLight * 0.96);
                float lightStep = floor(clamp((rawBlockLight - 0.04) / 0.96, 0.0, 1.0) * 7.0 + 0.5) / 7.0;
                float blockLight = 0.04 + lightStep * 0.96;
                float warmSun = clamp(uDirectIntensity * vSun * 0.40, 0.0, 0.40);
                vec3 lightTint = mix(vec3(1.0), vec3(1.0, 0.86, 0.68), clamp(vBlockLight * 0.55, 0.0, 0.55));
                litColor = texel.rgb * blockLight * mix(vec3(1.0), uSunColor, warmSun) * lightTint;
            }
            vec3 cameraDelta = vWorldPosition - uCameraPosition;
            float distanceSquared = dot(cameraDelta, cameraDelta);
            if (uAtmosphereEnabled != 0)
            {
                float atmosphericFade = smoothstep(uAtmosphereStartSquared, uAtmosphereEndSquared, distanceSquared);
                vec3 horizonHaze = vec3(0.70, 0.81, 0.89);
                litColor = mix(litColor, horizonHaze, atmosphericFade);
            }
            FragColor = vec4(litColor, texel.a);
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
