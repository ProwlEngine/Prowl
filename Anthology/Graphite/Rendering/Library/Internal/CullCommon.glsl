// The GPU cull of one view, shared by its early and late phases, Graphite/Internal/Cull.glsl and CullLate.glsl, and its
// meshlet cull, Graphite/Internal/MeshletCull.glsl.
#pragma once

struct CullList
{
    uint pass;
    uint commandBase;      // the list's first GPU command in the view's commands
    uint role;             // which phase fills the list: 0 both, else one of the roles below
    uint meshlets;         // whether chunks with meshlets the list draws go on to the meshlet cull
    uint mapBase;         // where the list's bucket to command map starts
    uint fades;            // whether the list draws cross fades
    uint fadeMap;          // where the map's half of fade commands starts, after the bucket's own commands
    uint pad2;
};

layout(set = 0, binding = 0, std430) readonly buffer Cull_Objects { uvec4 objects[]; };
layout(set = 0, binding = 1, std430) readonly buffer Cull_Shapes { uint shapes[]; };
layout(set = 0, binding = 2, std430) readonly buffer Cull_Bounds { vec4 bounds[]; };
layout(set = 0, binding = 4, std430) readonly buffer Cull_Transforms { vec4 transforms[]; };
layout(set = 0, binding = 5, std430) readonly buffer Cull_Chunks { uint chunks[]; };
layout(set = 0, binding = 6, std430) readonly buffer Cull_View
{
    vec4 planes[36];       // six a layer, relative to the camera
    uvec4 layerPlanes[2];  // planes each layer holds
    vec4 cameraHigh;
    vec4 cameraLow;
    vec4 lodHigh;          // where sizes are measured from
    vec4 lodLow;
    vec4 lod;              // scale, hysteresis, fade seconds, now
    ivec4 levels;          // offset, forced, finest, orthographic
    uvec4 masks;           // culling mask, hidden flags, caster filter, layers
    uvec4 counts;          // renderables, lists, stamp, whether the view keeps LOD state
    CullList lists[16];
    uvec4 occlusion;       // whether the view culls what is hidden, the pyramid's levels, unused, and 1 for a frozen cull, 2 for one
                           // that draws everything in its frustum as the words hold nothing yet
    vec4 screen;           // width, height and their reciprocals, in pixels
    mat4 viewProjection;   // camera relative and without jitter
    vec4 cull;             // the screen size below which nothing draws, 0 for none, the projection's height scale and 1 when
                           // orthographic, for the meshlet cull's sizes, then a cascade's texel scale whose size is taken
                           // when smaller, 0 for none
    vec4 receiverSphere;   // a cascade's sphere relative to the camera, radius 0 for a view without receivers
    vec4 receiverLight;    // the way the light travels, then how many receiver planes there are as uint bits
    vec4 receiverPlanes[6];
} view;
layout(set = 0, binding = 7, std430) readonly buffer Cull_Maps { uint maps[]; };
layout(set = 0, binding = 8, std430) buffer Cull_Commands { uint commands[]; };
#ifdef CULL_MESHLETS
layout(set = 0, binding = 9, std430) buffer Cull_Records { uint records[]; };
#else
layout(set = 0, binding = 9, std430) readonly buffer Cull_Records { uint records[]; };
#endif
layout(set = 0, binding = 10, std430) buffer Cull_Instances { uint instances[]; };

// Per renderable the view's LOD state: from the low byte up the level it kept, the one it drew, the one it fades out of
// and its generation, then the stamps of the culls that kept and drew it, and when its fade started
layout(set = 0, binding = 12, std430) buffer Cull_State { uvec4 states[]; };

// Per renderable: whether it was found in view last frame, whether this frame's early phase drew it or left it to the
// late one, and in the low 24 bits what Cull picked for it
layout(set = 0, binding = 13, std430) buffer Cull_Occlusion { uint occlusion[]; };

// The meshlet cull's input: each command's region plus one, 0 for none, the chunks handed on as their instance word and
// command, and its dispatch size, work capacity, work count, then each region's run and entry counts
layout(set = 0, binding = 14, std430) readonly buffer Cull_CommandRegions { uint commandRegions[]; };
layout(set = 0, binding = 15, std430) buffer Cull_MeshletWork { uvec2 meshletWork[]; };
layout(set = 0, binding = 16, std430) buffer Cull_MeshletState { uint meshletState[]; };

const uint CommandWords = 5u, RecordWords = 5u, ChunkWords = 28u, Runs = 10u, LevelsPerPass = 8u;
const uint ChunkIndexCount = 21u, ChunkFirstMeshlet = 24u, ChunkMeshletCount = 25u, MeshletStateHeader = 8u;
const uint MeshletWorkCount = 4u, MeshletGroups = 4096u, MinMeshlets = 8u;

// The most meshlets a meshlet cull group tests, a chunk of more drawing whole
const uint MaxMeshlets = 128u;

// The share of the view's height below which a chunk's box draws whole, as culling its meshlets would save too little
const float MinMeshletScreen = 0.25;

// The share of a chunk's box in view above which it draws whole, as most of its meshlets would be kept
const float MaxMeshletShare = 0.5;
const uint MeshletBit = 1u << 24;

const uint StaticFlag = 1u, StaticOnly = 1u, None = 0xFFu;
// The lists a phase fills alone: the early one, the late one, and the early one with all in the frustum, hidden or not
const uint CullEarlyRole = 1u, CullLateRole = 2u, CullWholeRole = 3u;

// What a phase draws: renderables in view last frame, those the early phase leaves to the late one, and those the late one found
const uint DrawSeen = 0u, DrawUnseen = 1u, DrawFound = 2u;
const uint VisibleBit = 0x80000000u, CandidateBit = 0x40000000u, EarlyBit = 0x20000000u;

uint LayerPlanes(uint layer) { return view.layerPlanes[layer / 4u][layer % 4u]; }

// A span at a point relative to the camera, as a share of the view's height
float ScreenShare(vec3 center, float span)
{
    float size = span * view.cull.y;
    return view.cull.z != 0.0 ? size : size / max(length(center), 1e-6);
}

// Whether a sphere relative to the camera lies wholly inside one layer
bool SphereInside(vec3 center, float radius)
{
    for (uint l = 0u; l < view.masks.w; l++)
    {
        bool inside = true;
        for (uint i = 0u; i < LayerPlanes(l) && inside; i++)
        {
            vec4 p = view.planes[l * 6u + i];
            inside = dot(p.xyz, center) + p.w >= radius;
        }
        if (inside)
            return true;
    }
    return false;
}

bool Sphere(vec3 center, float radius)
{
    for (uint l = 0u; l < view.masks.w; l++)
    {
        bool inside = true;
        for (uint i = 0u; i < LayerPlanes(l) && inside; i++)
        {
            vec4 p = view.planes[l * 6u + i];
            inside = dot(p.xyz, center) + p.w >= -radius;
        }
        if (inside)
            return true;
    }
    return false;
}

// Whether a caster's sphere, swept the way the light travels, reaches where the cascade is read
bool ReachesReceivers(vec3 center, float radius)
{
    vec4 sphere = view.receiverSphere;
    if (sphere.w <= 0.0)
        return true;
    vec3 direction = view.receiverLight.xyz, toSphere = sphere.xyz - center;
    float along = dot(toSphere, direction);
    if (along + radius < -sphere.w)
        return false;
    vec3 across = toSphere - direction * along;
    float reach = sphere.w + radius;
    if (dot(across, across) > reach * reach)
        return false;
    uint planes = floatBitsToUint(view.receiverLight.w);
    for (uint i = 0u; i < planes; i++)
    {
        vec4 p = view.receiverPlanes[i];
        if (dot(p.xyz, direction) <= 0.0 && dot(p.xyz, center) + p.w < -radius)
            return false;
    }
    return true;
}

bool Box(vec3 center, vec3 extents)
{
    for (uint l = 0u; l < view.masks.w; l++)
    {
        bool inside = true;
        for (uint i = 0u; i < LayerPlanes(l) && inside; i++)
        {
            vec4 p = view.planes[l * 6u + i];
            inside = dot(p.xyz, center) + p.w >= -dot(abs(p.xyz), extents);
        }
        if (inside)
            return true;
    }
    return false;
}

// A chunk's box under the renderable's transform, relative to the camera
void ChunkBox(uint index, uint chunk, out vec3 center, out vec3 extents)
{
    uint at = chunk * ChunkWords;
    vec3 low = uintBitsToFloat(uvec3(chunks[at + 12u], chunks[at + 13u], chunks[at + 14u]));
    vec3 high = uintBitsToFloat(uvec3(chunks[at + 16u], chunks[at + 17u], chunks[at + 18u]));
    vec3 c = (low + high) * 0.5, e = (high - low) * 0.5;
    vec4 r0 = transforms[index * 4u], r1 = transforms[index * 4u + 1u], r2 = transforms[index * 4u + 2u], rest = transforms[index * 4u + 3u];
    center = vec3(dot(r0.xyz, c), dot(r1.xyz, c), dot(r2.xyz, c)) + (vec3(r0.w, r1.w, r2.w) - view.cameraHigh.xyz) + (rest.xyz - view.cameraLow.xyz);
    extents = vec3(dot(abs(r0.xyz), e), dot(abs(r1.xyz), e), dot(abs(r2.xyz), e));
}

bool ChunkVisible(uint index, uint chunk)
{
    vec3 center, extents;
    ChunkBox(index, chunk, center, extents);
    return Box(center, extents);
}

// About how much of a box relative to the camera the most of any layer holds, from how far inside each plane it reaches
float BoxShare(vec3 center, vec3 extents)
{
    float best = 0.0;
    for (uint l = 0u; l < view.masks.w; l++)
    {
        float share = 1.0;
        for (uint i = 0u; i < LayerPlanes(l); i++)
        {
            vec4 p = view.planes[l * 6u + i];
            float reach = max(dot(abs(p.xyz), extents), 1e-6);
            share *= clamp((dot(p.xyz, center) + p.w + reach) / (2.0 * reach), 0.0, 1.0);
        }
        best = max(best, share);
    }
    return best;
}

#ifdef CULL_LATE
#include "Graphite/Internal/OcclusionLevels.glsl"

uniform sampler2D Cull_HiZ;

// Whether a box, relative to the camera, lies behind the depth drawn so far everywhere it covers on screen
bool Hidden(vec3 center, vec3 extents)
{
    vec2 low = vec2(1e30), high = vec2(-1e30);
    float nearest = 0.0;
    for (uint i = 0u; i < 8u; i++)
    {
        vec3 corner = center + extents * vec3((i & 1u) != 0u ? 1.0 : -1.0, (i & 2u) != 0u ? 1.0 : -1.0, (i & 4u) != 0u ? 1.0 : -1.0);
        vec4 clip = view.viewProjection * vec4(corner, 1.0);
        // A box reaching the near plane covers the camera, which no depth hides
        if (clip.w <= 1e-5 || clip.z >= clip.w)
            return false;
        vec3 ndc = clip.xyz / clip.w;
        low = min(low, ndc.xy);
        high = max(high, ndc.xy);
        nearest = max(nearest, ndc.z);
    }

    // Texture rows run from clip y +1 down, and a pixel of margin covers the jitter the depth was drawn with
    vec2 size = view.screen.xy;
    ivec2 first = ivec2(clamp(vec2(low.x * 0.5 + 0.5, 0.5 - high.y * 0.5) * size - 1.0, vec2(0.0), size - 1.0));
    ivec2 last = ivec2(clamp(vec2(high.x * 0.5 + 0.5, 0.5 - low.y * 0.5) * size + 1.0, vec2(0.0), size - 1.0));

    // The finest level where the box spans at most 4 x 4 texels, up to 8 x 8 at the coarsest
    int levels = int(view.occlusion.y), level = 1;
    while (level < levels && any(greaterThanEqual((last >> level) - (first >> level), ivec2(4))))
        level++;
    if (any(greaterThanEqual((last >> level) - (first >> level), ivec2(8))))
        return false;

    int offset = Occlusion_LevelOffset(int(size.x), level);
    ivec2 from = first >> level, to = last >> level;
    float farthest = 1.0;
    for (int y = from.y; y <= to.y; y++)
    {
        for (int x = from.x; x <= to.x; x++)
            farthest = min(farthest, texelFetch(Cull_HiZ, ivec2(x + offset, y), 0).r);
    }
    // Hidden only behind the depth by a margin, so a flat surface flush against what is in front stays drawn
    return nearest < farthest * (1.0 - 1e-3);
}
#endif

// Claims the next of a command's instances by adding to its count, one atomic for the whole subgroup when every
// invocation of it adds to the same command, as runs of one mesh do
uint Add(uint command)
{
    uint at = command * CommandWords + 1u;
    if (subgroupAllEqual(command))
    {
        uvec4 ballot = subgroupBallot(true);
        uint first = 0u, count = subgroupBallotBitCount(ballot);
        if (subgroupElect())
            first = atomicAdd(commands[at], count);
        return subgroupBroadcastFirst(first) + subgroupBallotExclusiveBitCount(ballot);
    }
    return atomicAdd(commands[at], 1u);
}

uint Placed(uint shape, uint level) { return (shapes[shape + 9u] >> (level * 4u)) & 0xFu; }

// Hands a chunk of enough meshlets in a region, big on screen and mostly out of view, on to the meshlet cull, which
// draws it
bool HandOn(uint word, uint command)
{
    uint chunk = records[command * RecordWords];
    uint count = chunks[chunk * ChunkWords + ChunkMeshletCount];
    if (commandRegions[command] == 0u || count < MinMeshlets || count > MaxMeshlets)
        return false;
    vec3 center, extents;
    ChunkBox(word & 0xFFFFFFu, chunk, center, extents);
    if (ScreenShare(center, 2.0 * length(extents)) < MinMeshletScreen || BoxShare(center, extents) > MaxMeshletShare)
        return false;
    uint at = atomicAdd(meshletState[MeshletWorkCount], 1u);
    if (at >= meshletState[3])
        return false;
    if (at < MeshletGroups)
        atomicAdd(meshletState[0], 1u);
    meshletWork[at] = uvec2(word, command);
    return true;
}

// Every bucket a level draws in a list's pass, outgoing levels of a cross fade untested by chunk as on the CPU
void Emit(CullList list, uint shape, uint passes, uint level, uint index, bool fading, bool outgoing, uint fade, bool meshlets)
{
    if (list.pass >= passes)
        return;
    uint run = shapes[shape + Runs + list.pass * LevelsPerPass + level];
    uint first = run >> 16, count = run & 0xFFFFu;
    uint entries = shape + Runs + passes * LevelsPerPass + first * 2u;
    for (uint e = 0u; e < count; e++)
    {
        uint bucket = shapes[entries + e * 2u], chunk = shapes[entries + e * 2u + 1u];
        uint mapped = maps[list.mapBase + bucket];
        if (mapped == 0xFFFFFFFFu)
            continue;
        if ((chunk & 0x80000000u) != 0u && !outgoing && !ChunkVisible(index, chunk & 0x7FFFFFFFu))
            continue;
        bool faded = fading && (mapped & 0x80000000u) != 0u;
        if (outgoing && !faded)
            continue;
        uint command = list.commandBase + (faded ? maps[list.mapBase + list.fadeMap + bucket] : mapped & 0x7FFFFFFFu);
        if (meshlets && list.meshlets != 0u && !faded && HandOn(index, command))
            continue;
        uint slot = records[command * RecordWords + 4u] + Add(command);
        instances[slot] = index | (faded ? fade << 24 | (outgoing ? 0x80000000u : 0u) : 0u);
    }
}

bool Fills(uint draw, uint role)
{
    return draw == DrawSeen ? role != CullLateRole : draw == DrawUnseen ? role == CullWholeRole : role == 0u || role == CullLateRole;
}

void EmitLists(uint index, uint shape, uint level, int outgoing, uint fade, uint draw, bool meshlets)
{
    uint passes = (shapes[shape] >> 8) & 0xFFu;
    for (uint l = 0u; l < view.counts.y; l++)
    {
        CullList list = view.lists[l];
        if (!Fills(draw, list.role))
            continue;
        bool fading = outgoing >= 0 && list.fades != 0u;
        Emit(list, shape, passes, level, index, fading, false, fade, meshlets);
        if (fading)
            Emit(list, shape, passes, uint(outgoing), index, true, true, fade, false);
    }
}

// What a renderable draws as its level, its outgoing level plus one and its fade from bit 8 and 16, MeshletBit when its
// chunks may go on to the meshlet cull, the top bit set when it draws at all, keeping the view's LOD state
uint Cull(uint index)
{
    uvec4 object = objects[index];
    if (object.x == 0u)
        return 0u;
    uint shape = object.x - 1u;

    uint flags = object.z >> 16, layerMask = object.w;
    if ((flags & view.masks.y) != 0u || (layerMask & view.masks.x) == 0u)
        return 0u;
    if (view.masks.z != 0u && ((flags & StaticFlag) != 0u) != (view.masks.z == StaticOnly))
        return 0u;
    vec4 centerHigh = bounds[index * 3u], centerLow = bounds[index * 3u + 1u];
    vec3 relative = (centerHigh.xyz - view.cameraHigh.xyz) + (centerLow.xyz - view.cameraLow.xyz);
    if (!Sphere(relative, centerHigh.w) || !ReachesReceivers(relative, centerHigh.w))
        return 0u;

    // A renderable's projected diameter over the view height, its LOD bias applied
    float size = centerHigh.w * view.lod.x * uintBitsToFloat(object.y);
    if (view.levels.w == 0)
        size /= max(length((centerHigh.xyz - view.lodHigh.xyz) + (centerLow.xyz - view.lodLow.xyz)), 1e-6);
    if (view.cull.w > 0.0)
        size = min(size, centerHigh.w * view.cull.w * uintBitsToFloat(object.y));
    if (size < view.cull.x)
        return 0u;
    uint meshlets = ScreenShare(relative, centerHigh.w) >= MinMeshletScreen && !SphereInside(relative, centerHigh.w) ? MeshletBit : 0u;

    uint levels = shapes[shape] & 0xFFu;
    bool keeps = view.counts.w != 0u, kept = false;
    uint stamp = view.counts.z;
    uvec4 state = keeps ? states[index] : uvec4(0u);
    // What an earlier renderable of the index left, told by the generation in the top bits, is not this one's
    uint generation = bitfieldExtract(object.z, 8, 8);
    if (state.x >> 24 != generation)
        state = uvec4(generation << 24, 0u, 0u, 0u);
    uint level = 0u, keptLevel = 0u;
    if (levels > 1u)
    {
        int chosen = view.levels.y >= 0 ? view.levels.y : bitfieldExtract(int(object.z), 0, 8);
        if (chosen < 0)
        {
            // A level coarser than the one the view last kept waits until the size falls the hysteresis share under its own
            int previous = keeps && state.y == stamp - 1u ? int(state.x & 0xFFu) : -1;
            if (previous < 0 || previous > int(levels))
                previous = int(levels);
            int sized = 0;
            while (sized < int(levels))
            {
                float under = uintBitsToFloat(sized + 1 < int(levels) ? shapes[shape + 2u + uint(sized)] : shapes[shape + 1u]);
                if (sized + 1 > previous)
                    under *= 1.0 - view.lod.y;
                if (!(size < under))
                    break;
                sized++;
            }
            if (sized == int(levels))
                return 0u;
            kept = true;
            keptLevel = uint(sized);
            chosen = max(sized + view.levels.x, view.levels.z);
        }
        level = Placed(shape, uint(min(chosen, int(levels) - 1)));
    }

    // A cross fade starts when the level changes from the one the last cull drew
    bool fadeView = view.lod.z > 0.0 && keeps && levels > 1u;
    uint drawn = (state.x >> 8) & 0xFFu, from = (state.x >> 16) & 0xFFu, drawnStamp = state.z;
    float start = uintBitsToFloat(state.w);
    int outgoing = -1;
    uint fade = 0u;
    if (fadeView)
    {
        if (drawnStamp != stamp - 1u)
            from = None;
        else if (drawn != level)
        {
            from = drawn;
            start = view.lod.w;
        }
        drawn = level;
        drawnStamp = stamp;
        if (from != None)
        {
            float progress = (view.lod.w - start) / view.lod.z;
            if (progress < 1.0)
            {
                if (from < levels && Placed(shape, from) == from)
                {
                    outgoing = int(from);
                    fade = uint(clamp(int(progress * 127.0), 1, 126));
                }
            }
            else
                from = None;
        }
    }

    if (keeps)
    {
        if (kept)
            state = uvec4((state.x & ~0xFFu) | keptLevel, stamp, state.z, state.w);
        if (fadeView)
            state = uvec4((state.x & 0xFF0000FFu) | drawn << 8 | from << 16, state.y, drawnStamp, floatBitsToUint(start));
        states[index] = state;
    }
    return 0x80000000u | level | uint(outgoing + 1) << 8 | fade << 16 | meshlets;
}
