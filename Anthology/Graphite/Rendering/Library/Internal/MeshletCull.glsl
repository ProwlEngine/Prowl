// The meshlet cull of one view's prepass or shadow casters, after Graphite/Internal/Cull.glsl handed it the chunks with meshlets of the
// calls that may cull them. A group a chunk tests its meshlets' boxes against the view. A chunk keeping most of its
// triangles, or more meshlets than a group tests, draws whole through its bucket's command as the cull would have.
// Otherwise every run of consecutive meshlets in view becomes a command of its call's region, drawing that run of the
// chunk's indices, and the runs share one record and one instance.
Compute
{
    layout(local_size_x = 64) in;

    #define CULL_MESHLETS
    #include "Graphite/Internal/CullCommon.glsl"

    layout(set = 0, binding = 17, std430) readonly buffer Cull_Meshlets { uint meshlets[]; };
    layout(set = 0, binding = 18, std430) readonly buffer Cull_MeshletRegions { uint regions[]; };

    const uint MeshletWords = 8u, MaxMeshlets = 128u, RegionWords = 8u;

    // A chunk drawn with at least this share of its triangles kept draws whole, as its runs would save little
    const float KeepWhole = 0.7;

    shared uint sKept[MaxMeshlets / 32u];
    shared uint sTriangles;

    // Whether a meshlet's box under the renderable's transform, relative to the camera, is in view and its shadow can
    // reach where a cascade is read
    bool MeshletVisible(uint index, uint meshlet)
    {
        uint at = meshlet * MeshletWords;
        vec3 c = uintBitsToFloat(uvec3(meshlets[at], meshlets[at + 1u], meshlets[at + 2u]));
        vec3 e = uintBitsToFloat(uvec3(meshlets[at + 4u], meshlets[at + 5u], meshlets[at + 6u]));
        vec4 r0 = transforms[index * 4u], r1 = transforms[index * 4u + 1u], r2 = transforms[index * 4u + 2u], rest = transforms[index * 4u + 3u];
        vec3 center = vec3(dot(r0.xyz, c), dot(r1.xyz, c), dot(r2.xyz, c)) + (vec3(r0.w, r1.w, r2.w) - view.cameraHigh.xyz) + (rest.xyz - view.cameraLow.xyz);
        vec3 extents = vec3(dot(abs(r0.xyz), e), dot(abs(r1.xyz), e), dot(abs(r2.xyz), e));
        return Box(center, extents) && ReachesReceivers(center, length(extents));
    }

    bool Kept(uint m) { return (sKept[m >> 5u] & (1u << (m & 31u))) != 0u; }

    void DrawWhole(uint word, uint command)
    {
        uint slot = records[command * RecordWords + 4u] + atomicAdd(commands[command * CommandWords + 1u], 1u);
        instances[slot] = word;
    }

    void Draw(uint word, uint command)
    {
        uint chunk = records[command * RecordWords];
        uint first = chunks[chunk * ChunkWords + ChunkFirstMeshlet], count = chunks[chunk * ChunkWords + ChunkMeshletCount];
        uint index = word & 0xFFFFFFu, lane = gl_LocalInvocationIndex;
        if (lane < MaxMeshlets / 32u)
            sKept[lane] = 0u;
        if (lane == 0u)
            sTriangles = 0u;
        barrier();
        for (uint m = lane; m < min(count, MaxMeshlets); m += 64u)
        {
            if (MeshletVisible(index, first + m))
            {
                atomicOr(sKept[m >> 5u], 1u << (m & 31u));
                atomicAdd(sTriangles, meshlets[(first + m) * MeshletWords + 7u]);
            }
        }
        barrier();
        if (lane != 0u || sTriangles == 0u)
            return;

        uint total = chunks[chunk * ChunkWords + ChunkIndexCount] / 3u;
        if (count > MaxMeshlets || float(sTriangles) >= KeepWhole * float(total))
        {
            DrawWhole(word, command);
            return;
        }

        uint runs = 0u;
        for (uint m = 0u; m < count; m++)
        {
            if (Kept(m) && (m == 0u || !Kept(m - 1u)))
                runs++;
        }

        // The call's region: its first run command and room, its first record and room, and its first instance
        uint region = commandRegions[command] - 1u, at = region * RegionWords;
        uint runBase = regions[at], runRoom = regions[at + 1u], recordBase = regions[at + 2u], recordRoom = regions[at + 3u], instanceBase = regions[at + 4u];
        uint run = atomicAdd(meshletState[MeshletStateHeader + region * 2u], runs);
        uint entry = atomicAdd(meshletState[MeshletStateHeader + region * 2u + 1u], 1u);
        if (run + runs > runRoom || entry >= recordRoom)
        {
            // Run commands claimed in the region draw nothing, the chunk draws whole
            for (uint k = run; k < min(run + runs, runRoom); k++)
            {
                commands[(runBase + k) * CommandWords] = 0u;
                commands[(runBase + k) * CommandWords + 1u] = 0u;
            }
            DrawWhole(word, command);
            return;
        }

        uint record = recordBase + entry, slot = instanceBase + entry;
        for (uint i = 0u; i < 4u; i++)
            records[record * RecordWords + i] = records[command * RecordWords + i];
        records[record * RecordWords + 4u] = slot;
        instances[slot] = word;

        uint firstIndex = commands[command * CommandWords + 2u], vertexOffset = commands[command * CommandWords + 3u];
        for (uint m = 0u; m < count; m++)
        {
            if (!Kept(m) || (m > 0u && Kept(m - 1u)))
                continue;
            uint triangles = 0u, last = m;
            while (last < count && Kept(last))
            {
                triangles += meshlets[(first + last) * MeshletWords + 7u];
                last++;
            }
            uint c = (runBase + run) * CommandWords;
            commands[c] = triangles * 3u;
            commands[c + 1u] = 1u;
            commands[c + 2u] = firstIndex + meshlets[(first + m) * MeshletWords + 3u];
            commands[c + 3u] = vertexOffset;
            commands[c + 4u] = record;
            run++;
        }
    }

    void main()
    {
        uint work = min(meshletState[MeshletWorkCount], meshletState[3]);
        for (uint w = gl_WorkGroupID.x; w < work; w += gl_NumWorkGroups.x)
        {
            uvec2 entry = meshletWork[w];
            Draw(entry.x, entry.y);
            barrier();
        }
    }
}
