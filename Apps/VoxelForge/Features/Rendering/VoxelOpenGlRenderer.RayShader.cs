using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;

internal sealed partial class VoxelOpenGlRenderer
{
    private int _rayVoxelProgram;
    private int _rayVoxelMvpLoc;
    private int _rayVoxelNearProxyLoc;
    private int _rayVoxelCameraLoc;
    private int _rayVoxelCameraForwardLoc;
    private int _rayVoxelOrthographicLoc;
    private int _rayVoxelBlockOriginLoc;
    private int _rayVoxelShapeTextureLoc;
    private int _rayVoxelShapeCoarseLoc;
    private int _rayVoxelShapeFineLoc;
    private int _rayVoxelShapeLightingLoc;
    private int _rayVoxelHasShapeLightingLoc;
    private int _rayVoxelVoxelSizeLoc;
    private int _rayVoxelMaterialBitsLoc;
    private int _rayVoxelVoxelsPerByteLoc;
    private int _rayVoxelCoarseStepLoc;
    private int _rayVoxelFineStepLoc;
    private int _rayVoxelHasHierarchyLoc;
    private int _rayVoxelAtlasTextureLoc;
    private int _rayVoxelEdgeHorizontalStartLoc;
    private int _rayVoxelEdgeHorizontalEndLoc;
    private int _rayVoxelEdgeVerticalStartLoc;
    private int _rayVoxelEdgeVerticalEndLoc;
    private int _rayVoxelLodStartSquaredLoc;
    private int _rayVoxelLodEndSquaredLoc;
    private int _rayVoxelLodEnabledLoc;
    private int _rayVoxelSunDirectionLoc;
    private int _rayVoxelAmbientLoc;
    private int _rayVoxelDirectLoc;
    private int _rayVoxelSunColorLoc;

    private const string RayVoxelVertexShader = """
        #version 330 core
        layout(location=0) in vec3 aProxyPosition;
        layout(location=1) in vec3 iBlockPosition;
        layout(location=2) in float iPalette;
        layout(location=3) in vec2 iLight;
        layout(location=4) in float iFlags;
        layout(location=5) in vec4 iFaceLight0;
        layout(location=6) in vec2 iFaceLight1;
        uniform mat4 uModelViewProjection;
        uniform vec3 uBlockOrigin;
        uniform int uNearProxy;
        out vec3 vLocalSurface;
        flat out vec3 vBlockOrigin;
        flat out float vPalette;
        flat out vec2 vLight;
        flat out vec4 vFaceLight0;
        flat out vec2 vFaceLight1;
        flat out float vVoxelScale;
        flat out float vMicroVoxel;
        flat out float vHierarchicalRegion;
        flat out float vBlockVolume;
        void main()
        {
            bool microVoxel = mod(floor(iFlags + 0.5), 2.0) > 0.5;
            bool hierarchicalRegion = mod(floor(iFlags / 2.0), 2.0) > 0.5;
            bool blockVolume = mod(floor(iFlags / 4.0), 2.0) > 0.5;
            // One chunk-level block volume spans 16 parent cells per axis.
            // Tiny pages span one parent cell and 64-cubed regions span four.
            float voxelScale = blockVolume ? 16.0 : (hierarchicalRegion ? 4.0 : 1.0);
            vec3 blockOrigin = uBlockOrigin + iBlockPosition * voxelScale;
            vec3 worldPosition = blockOrigin + aProxyPosition * voxelScale;
            vLocalSurface = aProxyPosition;
            vBlockOrigin = blockOrigin;
            vPalette = iPalette;
            vLight = iLight;
            vFaceLight0 = iFaceLight0;
            vFaceLight1 = iFaceLight1;
            vVoxelScale = voxelScale;
            vMicroVoxel = microVoxel ? 1.0 : 0.0;
            vHierarchicalRegion = hierarchicalRegion ? 1.0 : 0.0;
            vBlockVolume = blockVolume ? 1.0 : 0.0;
            gl_Position = vec4(worldPosition, 1.0) * uModelViewProjection;
            if (uNearProxy != 0)
                gl_Position.z = -0.9999 * gl_Position.w;
        }
        """;

    private const string RayVoxelFragmentShader = """
        #version 330 core
        #extension GL_ARB_conservative_depth : enable
        in vec3 vLocalSurface;
        flat in vec3 vBlockOrigin;
        flat in float vPalette;
        flat in vec2 vLight;
        flat in vec4 vFaceLight0;
        flat in vec2 vFaceLight1;
        flat in float vVoxelScale;
        flat in float vMicroVoxel;
        flat in float vHierarchicalRegion;
        flat in float vBlockVolume;
        uniform mat4 uModelViewProjection;
        uniform vec3 uCameraPosition;
        uniform vec3 uCameraForward;
        uniform int uOrthographic;
        uniform float uEdgeFadeHorizontalStart;
        uniform float uEdgeFadeHorizontalEnd;
        uniform float uEdgeFadeVerticalStart;
        uniform float uEdgeFadeVerticalEnd;
        uniform float uLodFadeStartSquared;
        uniform float uLodFadeEndSquared;
        uniform int uLodFadeEnabled;
        uniform vec3 uSunDirection;
        uniform float uAmbientIntensity;
        uniform float uDirectIntensity;
        uniform vec3 uSunColor;
        uniform usampler3D uShape;
        uniform usampler3D uShapeCoarse;
        uniform usampler3D uShapeFine;
        uniform usampler3D uShapeLighting;
        uniform int uHasShapeLighting;
        uniform int uVoxelSize;
        uniform int uMaterialBits;
        uniform int uVoxelsPerByte;
        uniform int uCoarseStep;
        uniform int uFineStep;
        uniform int uHasHierarchy;
        uniform sampler2DArray uAtlas;
        out vec4 FragColor;
        #ifdef GL_ARB_conservative_depth
        layout(depth_greater) out float gl_FragDepth;
        #endif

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

        bool intersectUnitBox(vec3 origin, vec3 direction, out float nearT, out float farT,
            out vec3 entryNormal)
        {
            vec3 safeDirection = direction;
            for (int axis = 0; axis < 3; axis++)
                if (abs(safeDirection[axis]) < 1e-7)
                    safeDirection[axis] = safeDirection[axis] < 0.0 ? -1e-7 : 1e-7;
            vec3 a = -origin / safeDirection;
            vec3 b = (vec3(1.0) - origin) / safeDirection;
            vec3 lo = min(a, b);
            vec3 hi = max(a, b);
            nearT = max(max(lo.x, lo.y), lo.z);
            farT = min(min(hi.x, hi.y), hi.z);

            // Preserve the actual box-entry face. Choosing the dominant ray
            // axis later is incorrect near cube edges and creates face/lighting
            // bands when the ray first hits an occupied voxel.
            entryNormal = vec3(0.0);
            if (nearT >= 0.0)
            {
                if (lo.x >= lo.y && lo.x >= lo.z)
                    entryNormal.x = direction.x > 0.0 ? -1.0 : 1.0;
                else if (lo.y >= lo.z)
                    entryNormal.y = direction.y > 0.0 ? -1.0 : 1.0;
                else
                    entryNormal.z = direction.z > 0.0 ? -1.0 : 1.0;
            }
            return farT >= max(nearT, 0.0);
        }

        void main()
        {
            float scale = max(vVoxelScale, 1e-6);
            vec3 rayOrigin;
            vec3 rayDirection;
            if (uOrthographic != 0)
            {
                rayDirection = normalize(uCameraForward);
                rayOrigin = vLocalSurface - rayDirection * 2.0;
            }
            else
            {
                rayOrigin = (uCameraPosition - vBlockOrigin) / scale;
                rayDirection = (vBlockOrigin + vLocalSurface * scale - uCameraPosition) / scale;
            }
            float nearT, farT;
            vec3 boxEntryNormal;
            if (!intersectUnitBox(rayOrigin, rayDirection, nearT, farT, boxEntryNormal))
                discard;

            float startT = max(nearT, 0.0) + 1e-5;
            vec3 start = rayOrigin + rayDirection * startT;
            float voxelSize = float(uVoxelSize);
            vec3 gridPosition = clamp(start * voxelSize, vec3(0.0), vec3(voxelSize - 0.0001));
            ivec3 cell = ivec3(floor(gridPosition));
            ivec3 stepDirection = ivec3(sign(rayDirection));
            vec3 scaledDirection = rayDirection * voxelSize;
            vec3 safeScaledDirection = scaledDirection;
            for (int axis = 0; axis < 3; axis++)
                if (abs(safeScaledDirection[axis]) < 1e-7)
                    safeScaledDirection[axis] = safeScaledDirection[axis] < 0.0 ? -1e-7 : 1e-7;

            uint material = 0u;
            vec3 hitLocal = vec3(0.0);
            vec3 hitNormal = boxEntryNormal;
            float hitT = startT;
            bool hit = false;
            // At most three cell-boundary crossings are possible per grid
            // axis. A size-dependent bound covers 16-cubed and 64-cubed shapes while
            // keeping the driver from statically unrolling 256 loop iterations
            // during renderer initialization.
            int maxTraversalSteps = uVoxelSize * 3;
            for (int i = 0; i < maxTraversalSteps; i++)
            {
                if (any(lessThan(cell, ivec3(0))) || any(greaterThanEqual(cell, ivec3(uVoxelSize))))
                    break;

                int stepCells = 1;
                if (uHasHierarchy != 0)
                {
                    uint coarseOccupied = texelFetch(
                        uShapeCoarse,
                        ivec3(cell.x / uCoarseStep, cell.z / uCoarseStep, cell.y / uCoarseStep), 0).r;
                    if (coarseOccupied == 0u)
                        stepCells = uCoarseStep;
                    else
                    {
                        uint fineOccupied = texelFetch(
                            uShapeFine,
                            ivec3(cell.x / uFineStep, cell.z / uFineStep, cell.y / uFineStep), 0).r;
                        if (fineOccupied == 0u)
                            stepCells = uFineStep;
                    }
                }

                // Fine material is sampled only when both occupancy ancestors
                // contain at least one voxel. The 16-cubed legacy path sets no hierarchy
                // flag and therefore retains single-cell traversal.
                if (stepCells == 1)
                {
                    uint packedMaterial = texelFetch(
                        uShape,
                        ivec3(cell.x / uVoxelsPerByte, cell.z, cell.y), 0).r;
                    uint materialMask = uint((1 << uMaterialBits) - 1);
                    uint materialShift = uint((cell.x % uVoxelsPerByte) * uMaterialBits);
                    material = (packedMaterial >> materialShift) & materialMask;
                    if (material != 0u)
                    {
                        hit = true;
                        hitLocal = clamp(rayOrigin + rayDirection * hitT, vec3(0.0), vec3(1.0));
                        break;
                    }
                }

                ivec3 groupOrigin = (cell / stepCells) * stepCells;
                // Zero-direction axes use the positive boundary with the
                // epsilon direction above, so they cannot spuriously cross at t=0.
                vec3 boundary = vec3(groupOrigin) + vec3(
                    stepDirection.x >= 0 ? stepCells : 0,
                    stepDirection.y >= 0 ? stepCells : 0,
                    stepDirection.z >= 0 ? stepCells : 0);
                vec3 maxT = max((boundary - gridPosition) / safeScaledDirection, vec3(0.0));
                float nextT = min(maxT.x, min(maxT.y, maxT.z));
                if (hitT + nextT > farT)
                    break;

                float tieEpsilon = max(1e-6, abs(nextT) * 1e-6);
                bool crossX = maxT.x <= nextT + tieEpsilon;
                bool crossY = maxT.y <= nextT + tieEpsilon;
                bool crossZ = maxT.z <= nextT + tieEpsilon;
                if (!crossX && !crossY && !crossZ)
                    break;

                // Jump out of the whole empty parent group on every axis crossed
                // at the same distance, including edges and corners.
                if (crossX) cell.x = groupOrigin.x + (stepDirection.x > 0 ? stepCells : -1);
                if (crossY) cell.y = groupOrigin.y + (stepDirection.y > 0 ? stepCells : -1);
                if (crossZ) cell.z = groupOrigin.z + (stepDirection.z > 0 ? stepCells : -1);

                if (crossX && (!crossY || abs(rayDirection.x) >= abs(rayDirection.y)) &&
                    (!crossZ || abs(rayDirection.x) >= abs(rayDirection.z)))
                    hitNormal = vec3(-stepDirection.x, 0.0, 0.0);
                else if (crossY && (!crossZ || abs(rayDirection.y) >= abs(rayDirection.z)))
                    hitNormal = vec3(0.0, -stepDirection.y, 0.0);
                else
                    hitNormal = vec3(0.0, 0.0, -stepDirection.z);
                // The next boundary distance is relative to the current
                // grid position; accumulate it for camera-ray depth, then move
                // the traversal origin to that boundary before the next step.
                gridPosition += scaledDirection * nextT;
                hitT += nextT;
            }
            if (!hit)
                discard;

            if (dot(hitNormal, hitNormal) < 0.5)
            {
                vec3 rayMagnitude = abs(rayDirection);
                if (rayMagnitude.x >= rayMagnitude.y && rayMagnitude.x >= rayMagnitude.z)
                    hitNormal.x = -sign(rayDirection.x);
                else if (rayMagnitude.y >= rayMagnitude.z)
                    hitNormal.y = -sign(rayDirection.y);
                else
                    hitNormal.z = -sign(rayDirection.z);
            }

            // Match the legacy atlas convention: top, bottom, and all side
            // faces occupy consecutive layers beginning at the block's base.
            float faceLayer = abs(hitNormal.y) > 0.5
                ? (hitNormal.y > 0.0 ? 0.0 : 1.0)
                : 2.0;
            // A chunk-level block volume stores one material cell per parent
            // block. Convert the chunk-space hit back to that block's local UV.
            vec3 textureHit = vBlockVolume > 0.5 ? fract(hitLocal * 16.0) : hitLocal;
            // Match CreateGreedyQuad's per-face UV orientation exactly.
            // Negative-facing planes reverse their first texture axis.
            vec2 atlasUv;
            if (abs(hitNormal.y) > 0.5)
                atlasUv = hitNormal.y > 0.0 ? textureHit.xz : vec2(textureHit.x, 1.0 - textureHit.z);
            else if (abs(hitNormal.x) > 0.5)
                atlasUv = hitNormal.x > 0.0 ? textureHit.zy : vec2(1.0 - textureHit.z, textureHit.y);
            else
                atlasUv = hitNormal.z > 0.0 ? textureHit.xy : vec2(1.0 - textureHit.x, textureHit.y);
            if (vMicroVoxel > 0.5)
            {
                // A 16-cubed tiny-voxel page fills its complete parent-block proxy.
                vec3 microOrigin = floor(vBlockOrigin * 16.0);
                vec2 tileOffset = abs(hitNormal.y) > 0.5
                    ? mod(microOrigin.xz, 16.0)
                    : (abs(hitNormal.x) > 0.5
                        ? vec2(hitNormal.x < 0.0 ? mod(15.0 - microOrigin.z, 16.0) : mod(microOrigin.z, 16.0),
                               mod(microOrigin.y, 16.0))
                        : vec2(hitNormal.z < 0.0 ? mod(15.0 - microOrigin.x, 16.0) : mod(microOrigin.x, 16.0),
                               mod(microOrigin.y, 16.0)));
                atlasUv = (tileOffset + atlasUv) / 16.0;
            }
            else if (vHierarchicalRegion > 0.5)
            {
                // One 64-cubed proxy covers four parent blocks on each axis. Repeat
                // the same tiny-voxel atlas tile inside each parent block.
                vec3 parentPosition = hitLocal * 4.0;
                vec3 parentIndex = floor(parentPosition);
                vec3 parentFraction = fract(parentPosition);
                vec3 microOrigin = floor(vBlockOrigin * 16.0) + parentIndex * 16.0;
                vec2 tileOffset = abs(hitNormal.y) > 0.5
                    ? mod(microOrigin.xz, 16.0)
                    : (abs(hitNormal.x) > 0.5
                        ? vec2(hitNormal.x < 0.0 ? mod(15.0 - microOrigin.z, 16.0) : mod(microOrigin.z, 16.0),
                               mod(microOrigin.y, 16.0))
                        : vec2(hitNormal.z < 0.0 ? mod(15.0 - microOrigin.x, 16.0) : mod(microOrigin.x, 16.0),
                               mod(microOrigin.y, 16.0)));
                vec2 parentUv;
                if (abs(hitNormal.y) > 0.5)
                    parentUv = hitNormal.y > 0.0 ? parentFraction.xz : vec2(parentFraction.x, 1.0 - parentFraction.z);
                else if (abs(hitNormal.x) > 0.5)
                    parentUv = hitNormal.x > 0.0 ? parentFraction.zy : vec2(1.0 - parentFraction.z, parentFraction.y);
                else
                    parentUv = hitNormal.z > 0.0 ? parentFraction.xy : vec2(1.0 - parentFraction.x, parentFraction.y);
                atlasUv = (tileOffset + parentUv) / 16.0;
            }
            // Clamp rather than fract: UV=1 belongs to the last texel edge,
            // not the opposite edge of the tile.
            vec4 texel = texture(uAtlas, vec3(clamp(atlasUv, vec2(0.0), vec2(1.0)), vPalette + float(material - 1u) * 3.0 + faceLayer));
            if (texel.a < 0.01)
                discard;
            // Keep ray-rendered cubes on the same lighting model as the legacy opaque mesh shader.
            float sun = max(dot(hitNormal, normalize(uSunDirection)), 0.0);
            float faceLight = max(0.0, uAmbientIntensity + uDirectIntensity * sun);
            float faceSunlight = hitNormal.y > 0.5 ? vFaceLight0.x
                : (hitNormal.y < -0.5 ? vFaceLight0.y
                : (hitNormal.x > 0.5 ? vFaceLight0.z
                : (hitNormal.x < -0.5 ? vFaceLight0.w
                : (hitNormal.z > 0.5 ? vFaceLight1.x : vFaceLight1.y))));
            float blockLightValue = max(vLight.y, 0.0);
            if (uHasShapeLighting != 0 && vBlockVolume > 0.5)
            {
                // RGBA8UI stores exact 4-bit face-sunlight pairs and one byte
                // of block light for each parent block in the chunk volume.
                uvec4 packedLighting = texelFetch(
                    uShapeLighting, ivec3(cell.x, cell.z, cell.y), 0);
                if (hitNormal.y > 0.5) faceSunlight = float(packedLighting.r & 15u) / 15.0;
                else if (hitNormal.y < -0.5) faceSunlight = float(packedLighting.r >> 4u) / 15.0;
                else if (hitNormal.x > 0.5) faceSunlight = float(packedLighting.g & 15u) / 15.0;
                else if (hitNormal.x < -0.5) faceSunlight = float(packedLighting.g >> 4u) / 15.0;
                else if (hitNormal.z > 0.5) faceSunlight = float(packedLighting.b & 15u) / 15.0;
                else faceSunlight = float(packedLighting.b >> 4u) / 15.0;
                blockLightValue = float(packedLighting.a) / 255.0;
            }
            float ambientExposure = mix(0.04, 1.0, clamp(faceSunlight, 0.0, 1.0));
            float faceOrientationLight = mix(0.62, 1.0, clamp(hitNormal.y * 0.5 + 0.5, 0.0, 1.0));
            float rawBlockLight = faceLight * ambientExposure * faceOrientationLight;
            rawBlockLight = max(rawBlockLight, blockLightValue * 0.96);
            float lightStep = floor(clamp((rawBlockLight - 0.04) / 0.96, 0.0, 1.0) * 7.0 + 0.5) / 7.0;
            float blockLight = 0.04 + lightStep * 0.96;
            float warmSun = clamp(uDirectIntensity * sun * 0.40, 0.0, 0.40);
            vec3 lightTint = mix(vec3(1.0), vec3(1.0, 0.86, 0.68), clamp(blockLightValue * 0.55, 0.0, 0.55));
            vec3 color = texel.rgb * blockLight * mix(vec3(1.0), uSunColor, warmSun) * lightTint;

            vec3 worldHit = vBlockOrigin + hitLocal * scale;
            vec3 cameraDelta = worldHit - uCameraPosition;
            float horizontalDistance = length(cameraDelta.xz);
            float verticalDistance = abs(cameraDelta.y);
            float horizontalFade = 1.0 - smoothstep(
                uEdgeFadeHorizontalStart, uEdgeFadeHorizontalEnd, horizontalDistance);
            float verticalFade = 1.0 - smoothstep(
                uEdgeFadeVerticalStart, uEdgeFadeVerticalEnd, verticalDistance);
            float lodFade = 1.0;
            // Distance LOD applies only to tiny-voxel detail. Normal blocks and
            // custom 3D block shapes are the complete world surface now that the
            // indexed-mesh fallback is disabled by default.
            bool tinyVoxelInstance = vMicroVoxel > 0.5 || vHierarchicalRegion > 0.5;
            if (uLodFadeEnabled != 0 && tinyVoxelInstance)
            {
                float distanceSquared = dot(cameraDelta, cameraDelta);
                lodFade = 1.0 - smoothstep(
                    uLodFadeStartSquared, uLodFadeEndSquared, distanceSquared);
            }
            float combinedFade = min(min(horizontalFade, verticalFade), lodFade);
            vec3 absNormal = abs(hitNormal);
            vec2 fadeCell = absNormal.y >= absNormal.x && absNormal.y >= absNormal.z
                ? worldHit.xz
                : (absNormal.x >= absNormal.z ? worldHit.zy : worldHit.xy);
            float dither = Bayer4Threshold(ivec2(floor(fadeCell * 4.0)));
            if (dither >= combinedFade)
                discard;

            vec4 clip = vec4(worldHit, 1.0) * uModelViewProjection;
            gl_FragDepth = clamp((clip.z / clip.w) * 0.5 + 0.5, 0.0, 1.0);
            FragColor = vec4(color, 1.0);
        }
        """;

    private void InitializeRayVoxelShader()
    {
        _rayVoxelProgram = CreateProgram("unified ray-voxel world", RayVoxelVertexShader, RayVoxelFragmentShader);
        _rayVoxelMvpLoc = GL.GetUniformLocation(_rayVoxelProgram, "uModelViewProjection");
        _rayVoxelNearProxyLoc = GL.GetUniformLocation(_rayVoxelProgram, "uNearProxy");
        _rayVoxelCameraLoc = GL.GetUniformLocation(_rayVoxelProgram, "uCameraPosition");
        _rayVoxelCameraForwardLoc = GL.GetUniformLocation(_rayVoxelProgram, "uCameraForward");
        _rayVoxelOrthographicLoc = GL.GetUniformLocation(_rayVoxelProgram, "uOrthographic");
        _rayVoxelBlockOriginLoc = GL.GetUniformLocation(_rayVoxelProgram, "uBlockOrigin");
        _rayVoxelShapeTextureLoc = GL.GetUniformLocation(_rayVoxelProgram, "uShape");
        _rayVoxelShapeCoarseLoc = GL.GetUniformLocation(_rayVoxelProgram, "uShapeCoarse");
        _rayVoxelShapeFineLoc = GL.GetUniformLocation(_rayVoxelProgram, "uShapeFine");
        _rayVoxelShapeLightingLoc = GL.GetUniformLocation(_rayVoxelProgram, "uShapeLighting");
        _rayVoxelHasShapeLightingLoc = GL.GetUniformLocation(_rayVoxelProgram, "uHasShapeLighting");
        _rayVoxelVoxelSizeLoc = GL.GetUniformLocation(_rayVoxelProgram, "uVoxelSize");
        _rayVoxelMaterialBitsLoc = GL.GetUniformLocation(_rayVoxelProgram, "uMaterialBits");
        _rayVoxelVoxelsPerByteLoc = GL.GetUniformLocation(_rayVoxelProgram, "uVoxelsPerByte");
        _rayVoxelCoarseStepLoc = GL.GetUniformLocation(_rayVoxelProgram, "uCoarseStep");
        _rayVoxelFineStepLoc = GL.GetUniformLocation(_rayVoxelProgram, "uFineStep");
        _rayVoxelHasHierarchyLoc = GL.GetUniformLocation(_rayVoxelProgram, "uHasHierarchy");
        _rayVoxelAtlasTextureLoc = GL.GetUniformLocation(_rayVoxelProgram, "uAtlas");
        _rayVoxelEdgeHorizontalStartLoc = GL.GetUniformLocation(_rayVoxelProgram, "uEdgeFadeHorizontalStart");
        _rayVoxelEdgeHorizontalEndLoc = GL.GetUniformLocation(_rayVoxelProgram, "uEdgeFadeHorizontalEnd");
        _rayVoxelEdgeVerticalStartLoc = GL.GetUniformLocation(_rayVoxelProgram, "uEdgeFadeVerticalStart");
        _rayVoxelEdgeVerticalEndLoc = GL.GetUniformLocation(_rayVoxelProgram, "uEdgeFadeVerticalEnd");
        _rayVoxelLodStartSquaredLoc = GL.GetUniformLocation(_rayVoxelProgram, "uLodFadeStartSquared");
        _rayVoxelLodEndSquaredLoc = GL.GetUniformLocation(_rayVoxelProgram, "uLodFadeEndSquared");
        _rayVoxelLodEnabledLoc = GL.GetUniformLocation(_rayVoxelProgram, "uLodFadeEnabled");
        _rayVoxelSunDirectionLoc = GL.GetUniformLocation(_rayVoxelProgram, "uSunDirection");
        _rayVoxelAmbientLoc = GL.GetUniformLocation(_rayVoxelProgram, "uAmbientIntensity");
        _rayVoxelDirectLoc = GL.GetUniformLocation(_rayVoxelProgram, "uDirectIntensity");
        _rayVoxelSunColorLoc = GL.GetUniformLocation(_rayVoxelProgram, "uSunColor");
    }

    private (int DrawCalls, int Chunks) DrawRayVoxelInstances(Matrix4 viewProjection, RenderCameraState camera,
        RenderFrustum frustum, IReadOnlyList<RenderChunkEntry> residentChunks,
        bool microvoxelLodEnabled, float lodFadeStartSquared, float lodFadeEndSquared,
        float horizontalFadeStart, float horizontalFadeEnd,
        float verticalFadeStart, float verticalFadeEnd,
        Vector3 sunDirection, float ambientIntensity, float directIntensity, Vector3 sunColor)
    {
        if (_rayVoxelProgram == 0 || _rayVoxelInstanceChunks.Count == 0)
            return (0, 0);

        GL.Enable(EnableCap.CullFace);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.DepthMask(true);
        GL.UseProgram(_rayVoxelProgram);
        GL.UniformMatrix4(_rayVoxelMvpLoc, true, ref viewProjection);
        GL.Uniform3(_rayVoxelCameraLoc, camera.Position);
        GL.Uniform3(_rayVoxelCameraForwardLoc, camera.Forward);
        GL.Uniform1(_rayVoxelOrthographicLoc, camera.Orthographic ? 1 : 0);
        GL.Uniform1(_rayVoxelShapeTextureLoc, 1);
        GL.Uniform1(_rayVoxelShapeCoarseLoc, 2);
        GL.Uniform1(_rayVoxelShapeFineLoc, 3);
        GL.Uniform1(_rayVoxelShapeLightingLoc, 4);
        GL.Uniform1(_rayVoxelAtlasTextureLoc, 0);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2DArray, _atlasTexture);
        GL.ActiveTexture(TextureUnit.Texture1);
        GL.Uniform1(_rayVoxelEdgeHorizontalStartLoc, horizontalFadeStart);
        GL.Uniform1(_rayVoxelEdgeHorizontalEndLoc, horizontalFadeEnd);
        GL.Uniform1(_rayVoxelEdgeVerticalStartLoc, verticalFadeStart);
        GL.Uniform1(_rayVoxelEdgeVerticalEndLoc, verticalFadeEnd);
        GL.Uniform1(_rayVoxelLodStartSquaredLoc, lodFadeStartSquared);
        GL.Uniform1(_rayVoxelLodEndSquaredLoc, lodFadeEndSquared);
        GL.Uniform1(_rayVoxelLodEnabledLoc, microvoxelLodEnabled ? 1 : 0);
        GL.Uniform3(_rayVoxelSunDirectionLoc, sunDirection);
        GL.Uniform1(_rayVoxelAmbientLoc, ambientIntensity);
        GL.Uniform1(_rayVoxelDirectLoc, directIntensity);
        GL.Uniform3(_rayVoxelSunColorLoc, sunColor);

        bool bound = false;
        int drawCalls = 0;
        int drawnChunks = 0;
        // Regions are already sorted by distance; submitting nearby chunks first
        // lets the depth buffer reject farther proxy fragments earlier.
        foreach (RenderRegionEntry region in _frontToBackRegions)
        {
            if (!IsRegionInFrustum(region.Region, frustum) ||
                !ResidentRegionRangeRules.IsValid(
                    region.FirstChunkIndex,
                    region.ChunkCount,
                    residentChunks,
                    region.Region,
                    static chunk => chunk.Region))
                continue;

            for (int chunkIndex = 0; chunkIndex < region.ChunkCount; chunkIndex++)
            {
                RenderChunkEntry chunk = residentChunks[region.FirstChunkIndex + chunkIndex];
                var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
                if (!_rayVoxelInstanceChunks.TryGetValue(key, out RayVoxelGpuInstanceChunk? instances))
                    continue;

                Vector3 chunkCenter = new(
                    chunk.ChunkX * 16f + 8f,
                    chunk.ChunkY * 16f + 8f,
                    chunk.ChunkZ * 16f + 8f);
                if (!frustum.IntersectsSphere(chunkCenter, 13.8565f))
                    continue;

                Vector3 chunkOrigin = new(
                    chunk.ChunkX * 16f,
                    chunk.ChunkY * 16f,
                    chunk.ChunkZ * 16f);
                bool cameraInsideChunk =
                    camera.Position.X >= chunkOrigin.X && camera.Position.X < chunkOrigin.X + 16f &&
                    camera.Position.Y >= chunkOrigin.Y && camera.Position.Y < chunkOrigin.Y + 16f &&
                    camera.Position.Z >= chunkOrigin.Z && camera.Position.Z < chunkOrigin.Z + 16f;
                // Draw only the proxy shell facing the ray origin. When the camera
                // is inside this chunk, draw back faces at the near plane instead.
                GL.CullFace(cameraInsideChunk ? TriangleFace.Front : TriangleFace.Back);
                GL.Uniform1(_rayVoxelNearProxyLoc, cameraInsideChunk ? 1 : 0);
                GL.Uniform3(_rayVoxelBlockOriginLoc, chunkOrigin);
                bool chunkDrawn = false;
                foreach (RayVoxelInstanceDraw draw in instances.Draws)
                {
                    if (draw.Count <= 0) continue;

                    if (!bound)
                    {
                        BindRayVoxelProxyInstances(instances.Buffer, draw.Offset);
                        bound = true;
                    }
                    else
                    {
                        GL.BindVertexArray(_rayVoxelProxyVao);
                        GL.BindBuffer(BufferTarget.ArrayBuffer, instances.Buffer);
                        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.UnsignedByte, false,
                            RayVoxelGpuInstanceStride, draw.Offset);
                        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.UnsignedShort, false,
                            RayVoxelGpuInstanceStride, draw.Offset + 3);
                        GL.VertexAttribPointer(3, 2, VertexAttribPointerType.UnsignedByte, true,
                            RayVoxelGpuInstanceStride, draw.Offset + 5);
                        GL.VertexAttribPointer(4, 1, VertexAttribPointerType.UnsignedByte, false,
                            RayVoxelGpuInstanceStride, draw.Offset + 7);
                        GL.VertexAttribPointer(5, 4, VertexAttribPointerType.UnsignedByte, true,
                            RayVoxelGpuInstanceStride, draw.Offset + 9);
                        GL.VertexAttribPointer(6, 2, VertexAttribPointerType.UnsignedByte, true,
                            RayVoxelGpuInstanceStride, draw.Offset + 13);
                    }

                    GL.Uniform1(_rayVoxelVoxelSizeLoc, draw.Dimension);
                    GL.Uniform1(_rayVoxelMaterialBitsLoc, draw.MaterialBits);
                    GL.Uniform1(_rayVoxelVoxelsPerByteLoc, draw.VoxelsPerByte);
                    GL.Uniform1(_rayVoxelCoarseStepLoc, draw.CoarseStep);
                    GL.Uniform1(_rayVoxelFineStepLoc, draw.FineStep);
                    GL.Uniform1(_rayVoxelHasHierarchyLoc, draw.CoarseTexture != 0 ? 1 : 0);
                    GL.ActiveTexture(TextureUnit.Texture1);
                    GL.BindTexture(TextureTarget.Texture3D, draw.Texture);
                    GL.ActiveTexture(TextureUnit.Texture2);
                    GL.BindTexture(TextureTarget.Texture3D, draw.CoarseTexture);
                    GL.ActiveTexture(TextureUnit.Texture3);
                    GL.BindTexture(TextureTarget.Texture3D, draw.FineSummaryTexture);
                    GL.Uniform1(_rayVoxelHasShapeLightingLoc, draw.LightingTexture != 0 ? 1 : 0);
                    GL.ActiveTexture(TextureUnit.Texture4);
                    GL.BindTexture(TextureTarget.Texture3D, draw.LightingTexture);
                    GL.DrawArraysInstanced(PrimitiveType.Triangles, 0, RayVoxelProxyVertexCount, draw.Count);
                    chunkDrawn = true;
                    drawCalls++;
                    Interlocked.Add(ref _lastRayVoxelInstanceCount, draw.Count);
                    Interlocked.Add(ref _lastRayVoxelProxyVertexCount,
                        (long)RayVoxelProxyVertexCount * draw.Count);
                    Interlocked.Increment(ref _lastRayVoxelBatchCount);
                    _lastChunkDrawCalls++;
                    _lastTotalDrawCalls++;
                }
                if (chunkDrawn) drawnChunks++;
            }
        }

        GL.CullFace(TriangleFace.Back);
        GL.Disable(EnableCap.CullFace);
        GL.ActiveTexture(TextureUnit.Texture4);
        GL.BindTexture(TextureTarget.Texture3D, 0);
        GL.ActiveTexture(TextureUnit.Texture3);
        GL.BindTexture(TextureTarget.Texture3D, 0);
        GL.ActiveTexture(TextureUnit.Texture2);
        GL.BindTexture(TextureTarget.Texture3D, 0);
        GL.ActiveTexture(TextureUnit.Texture1);
        GL.BindTexture(TextureTarget.Texture3D, 0);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2DArray, 0);
        GL.BindVertexArray(0);
        return (drawCalls, drawnChunks);
    }
}
