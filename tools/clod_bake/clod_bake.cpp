// Offline .clod v1/v2 Cluster-DAG Builder (clod_bake)
//
// Builds deterministic, page-compressed .clod v1/v2 cluster-LOD assets from:
//   --rclf <path>         Sion Valere/Tourbillon hero cliff mesh (.rclf v1) -> .clod v1 (16B verts)
//   --glb  <path>         Standard glTF 2.0 binary landmark (.glb) -> .clod v1 (16B verts)
//   --rcga <path>         Sion procedural city tile (.rcga v1), optional --skip-bids <csv> -> .clod v1 (16B verts)
//   --rcga-export <path>  Pre-staged city-wide RCGA export (.rcgaexp "RCE1") -> .clod v2 (24B verts)
//   --foliage-pack <path> Multi-species foliage manifest JSON (.rfol meshes) -> .clod v1 (16B verts) + species meta JSON
//   --kit-pack <path>     Multi-archetype Brokkr kit manifest JSON (.rfol meshes) -> .clod v1 (16B verts) + kit meta JSON
//
// Output: Little-Endian .clod binary (64B header, 32B PageTable, 48B ClusterTable, 64KiB ZLib pages).

#include "meshoptimizer.h"
#define CLUSTERLOD_IMPLEMENTATION
#include "clusterlod.h"
#include "zlib.h"

#include <algorithm>
#include <array>
#include <cassert>
#include <cctype>
#include <cfloat>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iomanip>
#include <limits>
#include <map>
#include <set>
#include <sstream>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace
{

constexpr uint32_t kClodMagic = 0x444F4C43u; // "CLOD"
constexpr uint32_t kClodVersion = 1u;
constexpr uint32_t kClodVersion2 = 2u;
constexpr uint32_t kClodVersion3 = 3u;
constexpr uint32_t kClodFlagZlibPages = 1u << 0;
constexpr uint32_t kClodFlagSourceWindingCcw = 1u << 2;

constexpr uint16_t kPageFlagPinnedRoot = 0x0001u;
constexpr uint16_t kPageFlagCompressed = 0x0002u;

constexpr uint32_t kPageMaxBytes = 65536u;
constexpr uint16_t kMaxClusterVerts = 64u;
constexpr uint16_t kMaxClusterTris = 124u;

#pragma pack(push, 1)
struct ClodHeader
{
    uint32_t magic;
    uint32_t version;
    uint32_t flags;
    uint32_t clusterCount;
    uint32_t pageCount;
    uint32_t pinnedPageCount;
    uint32_t pageMaxBytes;
    uint16_t maxClusterVerts;
    uint16_t maxClusterTris;
    float boundsMin[3];
    float boundsMax[3];
    uint32_t rootClusterCount;
    uint8_t maxLodLevel;
    uint8_t vertexStride;
    uint16_t materialCount;
};
static_assert(sizeof(ClodHeader) == 64, "ClodHeader must be 64 bytes");

struct ClodPageEntry
{
    uint64_t fileOffset;
    uint32_t compressedBytes;
    uint32_t uncompressedBytes;
    uint32_t firstClusterIndex;
    uint16_t clusterCount;
    uint16_t flags;
    uint32_t uncompressedCrc32;
    uint32_t maxLodInPage;
};
static_assert(sizeof(ClodPageEntry) == 32, "ClodPageEntry must be 32 bytes");

struct ClodClusterEntry
{
    float sphereCenter[3];
    float sphereRadius;
    float error;
    float parentError;
    float parentSphereCenter[3];
    float parentSphereRadius;
    uint16_t pageId;
    uint16_t pageDataOffset;
    uint8_t vertexCount;
    uint8_t triangleCount;
    uint8_t lodLevel;
    uint8_t materialId;
};
static_assert(sizeof(ClodClusterEntry) == 48, "ClodClusterEntry must be 48 bytes");

struct ClodVertex16
{
    uint16_t posQ[3];
    int8_t octN[2];
    uint16_t uvH[2];
    uint8_t attr[4];
};
static_assert(sizeof(ClodVertex16) == 16, "ClodVertex16 must be 16 bytes");

struct ClodVertex24
{
    uint16_t posQ[3];
    int8_t octN[2];
    uint16_t uvH[2];
    uint8_t zoneIndex;
    uint8_t palRaw;
    uint8_t edgeWearAo;
    uint8_t localSlot;
    uint32_t buildingId;
    uint16_t packedRoofRgb555;
    uint16_t reserved;
};
static_assert(sizeof(ClodVertex24) == 24, "ClodVertex24 must be 24 bytes");

struct ClodTileBounds
{
    float boundsMin[3];
    float pad0;
    float boundsMax[3];
    float pad1;
};
static_assert(sizeof(ClodTileBounds) == 32, "ClodTileBounds must be 32 bytes");
#pragma pack(pop)

struct InputVertex
{
    float pos[3] = {};
    float normal[3] = {};
    float uv[2] = {};
    uint8_t attr[4] = {};
    uint32_t buildingId = 0;
    uint16_t packedRoofRgb555 = 0;
    uint16_t reserved = 0;
};
static_assert(sizeof(InputVertex) == 44, "InputVertex must be 44 bytes with no implicit padding");

struct InputVertexV2
{
    InputVertex base;
    uint8_t tileIdx = 0;
    uint8_t pad[3] = {};
};
static_assert(sizeof(InputVertexV2) == 48, "InputVertexV2 must be 48 bytes");

struct MaterialMesh
{
    uint8_t materialId = 0;
    std::vector<InputVertex> vertices;
    std::vector<uint32_t> indices;
};

struct BuiltCluster
{
    ClodClusterEntry entry;
    std::vector<ClodVertex16> verts16;
    std::vector<ClodVertex24> verts24;
    std::vector<uint8_t> tris;
    uint32_t buildOrder = 0;
    bool isHorizonProxy = false;
};

static uint16_t readU16LE(const uint8_t* p)
{
    uint16_t v;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

static int16_t readI16LE(const uint8_t* p)
{
    int16_t v;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

static uint32_t readU32LE(const uint8_t* p)
{
    uint32_t v;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

static int32_t readI32LE(const uint8_t* p)
{
    int32_t v;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

static float readF32LE(const uint8_t* p)
{
    float v;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

static std::vector<uint8_t> readFileBytes(const std::string& path)
{
    std::ifstream f(path, std::ios::binary | std::ios::ate);
    if (!f)
        throw std::runtime_error("Failed to open input file: " + path);
    std::streamsize sz = f.tellg();
    if (sz < 0)
        throw std::runtime_error("Failed to stat input file: " + path);
    f.seekg(0, std::ios::beg);
    std::vector<uint8_t> buf(static_cast<size_t>(sz));
    if (sz > 0 && !f.read(reinterpret_cast<char*>(buf.data()), sz))
        throw std::runtime_error("Failed to read input file: " + path);
    return buf;
}

static std::vector<uint8_t> zlibDecompressExact(const uint8_t* src, size_t srcLen, size_t expectedOutLen)
{
    std::vector<uint8_t> out(expectedOutLen);
    uLongf destLen = static_cast<uLongf>(expectedOutLen);
    int rc = uncompress(out.data(), &destLen, src, static_cast<uLong>(srcLen));
    if (rc != Z_OK || destLen != expectedOutLen)
    {
        throw std::runtime_error("ZLib decompression failed (rc=" + std::to_string(rc) +
                                 ", got=" + std::to_string(destLen) +
                                 ", expected=" + std::to_string(expectedOutLen) + ")");
    }
    return out;
}

static void decodeOctNormal(int8_t qx, int8_t qy, float out[3])
{
    float ox = std::clamp(static_cast<float>(qx) / 127.0f, -1.0f, 1.0f);
    float oy = std::clamp(static_cast<float>(qy) / 127.0f, -1.0f, 1.0f);
    float nz = 1.0f - std::fabs(ox) - std::fabs(oy);
    if (nz < 0.0f)
    {
        float oldOx = ox;
        ox = (1.0f - std::fabs(oy)) * (oldOx >= 0.0f ? 1.0f : -1.0f);
        oy = (1.0f - std::fabs(oldOx)) * (oy >= 0.0f ? 1.0f : -1.0f);
    }
    float len = std::sqrt(ox * ox + oy * oy + nz * nz);
    if (len > 1e-6f)
    {
        out[0] = ox / len;
        out[1] = oy / len;
        out[2] = nz / len;
    }
    else
    {
        out[0] = 0.0f;
        out[1] = 1.0f;
        out[2] = 0.0f;
    }
}

static void encodeOctNormal(const float n[3], int8_t out[2])
{
    float nx = n[0], ny = n[1], nz = n[2];
    float len = std::sqrt(nx * nx + ny * ny + nz * nz);
    if (!(len > 1e-8f) || !std::isfinite(len))
    {
        nx = 0.0f;
        ny = 1.0f;
        nz = 0.0f;
    }
    else
    {
        nx /= len;
        ny /= len;
        nz /= len;
    }
    float l1 = std::fabs(nx) + std::fabs(ny) + std::fabs(nz);
    float ox = nx / l1;
    float oy = ny / l1;
    if (nz < 0.0f)
    {
        float oldOx = ox;
        ox = (1.0f - std::fabs(oy)) * (oldOx >= 0.0f ? 1.0f : -1.0f);
        oy = (1.0f - std::fabs(oldOx)) * (oy >= 0.0f ? 1.0f : -1.0f);
    }
    int ix = static_cast<int>(std::lround(ox * 127.0f));
    int iy = static_cast<int>(std::lround(oy * 127.0f));
    out[0] = static_cast<int8_t>(std::clamp(ix, -127, 127));
    out[1] = static_cast<int8_t>(std::clamp(iy, -127, 127));
}

static uint16_t quantizeAxisU16(float v, float bmin, float bmax)
{
    float span = bmax - bmin;
    if (!(span > 1e-12f))
        return 0;
    float t = std::clamp((v - bmin) / span, 0.0f, 1.0f);
    long q = std::lround(t * 65535.0f);
    return static_cast<uint16_t>(std::clamp(q, 0L, 65535L));
}

// ============================================================================
// Loader 1: .rclf (Sion hero cliffs)
// ============================================================================
static void loadRclf(const std::string& path, std::vector<MaterialMesh>& outMaterials, uint32_t& outFlags)
{
    auto raw = readFileBytes(path);
    if (raw.size() < 64)
        throw std::runtime_error("RCLF file too small");
    if (std::memcmp(raw.data(), "RCLF", 4) != 0)
        throw std::runtime_error("Invalid RCLF magic");
    uint32_t version = readU32LE(raw.data() + 4);
    if (version != 1)
        throw std::runtime_error("Unsupported RCLF version: " + std::to_string(version));
    uint32_t vertexCount = readU32LE(raw.data() + 8);
    uint32_t indexCount = readU32LE(raw.data() + 12);
    uint32_t rawPayloadBytes = readU32LE(raw.data() + 48);
    uint32_t compressedBytes = readU32LE(raw.data() + 52);

    if (vertexCount == 0 || indexCount == 0 || (indexCount % 3) != 0)
        throw std::runtime_error("Invalid RCLF counts");
    uint64_t expectedRaw = static_cast<uint64_t>(vertexCount) * 36ULL + static_cast<uint64_t>(indexCount) * 4ULL;
    if (expectedRaw != rawPayloadBytes)
        throw std::runtime_error("RCLF rawPayloadBytes mismatch");
    if (64ULL + compressedBytes > raw.size())
        throw std::runtime_error("RCLF truncated compressed stream");

    auto payload = zlibDecompressExact(raw.data() + 64, compressedBytes, rawPayloadBytes);

    MaterialMesh mat;
    mat.materialId = 0;
    mat.vertices.resize(vertexCount);
    const uint8_t* vp = payload.data();
    for (uint32_t i = 0; i < vertexCount; ++i)
    {
        InputVertex& v = mat.vertices[i];
        v.pos[0] = readF32LE(vp + 0);
        v.pos[1] = readF32LE(vp + 4);
        v.pos[2] = readF32LE(vp + 8);
        if (!std::isfinite(v.pos[0]) || !std::isfinite(v.pos[1]) || !std::isfinite(v.pos[2]))
            throw std::runtime_error("RCGAEXP v2 vertex " + std::to_string(i) + " has non-finite position");
        v.normal[0] = readF32LE(vp + 12);
        v.normal[1] = readF32LE(vp + 16);
        v.normal[2] = readF32LE(vp + 20);
        if (!std::isfinite(v.normal[0]) || !std::isfinite(v.normal[1]) || !std::isfinite(v.normal[2]))
            throw std::runtime_error("RCGAEXP v2 vertex " + std::to_string(i) + " has non-finite normal");
        v.uv[0] = readF32LE(vp + 24);
        v.uv[1] = readF32LE(vp + 28);
        std::memcpy(v.attr, vp + 32, 4);
        vp += 36;
    }

    mat.indices.reserve(indexCount);
    const uint8_t* ip = payload.data() + static_cast<size_t>(vertexCount) * 36;
    for (uint32_t i = 0; i < indexCount; i += 3)
    {
        uint32_t a = readU32LE(ip + 0);
        uint32_t b = readU32LE(ip + 4);
        uint32_t c = readU32LE(ip + 8);
        ip += 12;
        if (a >= vertexCount || b >= vertexCount || c >= vertexCount)
            throw std::runtime_error("RCLF index out of range");
        if (a == b || b == c || c == a)
            continue;
        mat.indices.push_back(a);
        mat.indices.push_back(b);
        mat.indices.push_back(c);
    }

    outMaterials.push_back(std::move(mat));
    outFlags |= kClodFlagSourceWindingCcw;
}

// ============================================================================
// Loader 2: .rcga (Sion procedural city tile)
// ============================================================================
static void loadRcga(const std::string& path, const std::unordered_set<uint16_t>& skipBids,
                     std::vector<MaterialMesh>& outMaterials, uint32_t& outFlags)
{
    auto raw = readFileBytes(path);
    if (raw.size() < 24)
        throw std::runtime_error("RCGA file too small");
    if (std::memcmp(raw.data(), "RCGA", 4) != 0)
        throw std::runtime_error("Invalid RCGA magic");
    uint32_t version = readU32LE(raw.data() + 4);
    if (version != 1)
        throw std::runtime_error("Unsupported RCGA version: " + std::to_string(version));
    int32_t tx = readI32LE(raw.data() + 8);
    int32_t tz = readI32LE(raw.data() + 12);
    if (tx < 0 || tx >= 16 || tz < 0 || tz >= 16)
        throw std::runtime_error("RCGA tile coords out of bounds");
    uint32_t bldgCount = readU32LE(raw.data() + 16);
    uint32_t uncompBytes = readU32LE(raw.data() + 20);
    if (bldgCount > 65535u || uncompBytes > 256u * 1024u * 1024u)
        throw std::runtime_error("RCGA header counts invalid");

    auto payload = zlibDecompressExact(raw.data() + 24, raw.size() - 24, uncompBytes);
    const uint8_t* p = payload.data();
    size_t off = 0;

    struct BldgHdr
    {
        uint16_t bid;
        uint8_t zCnt;
        uint8_t localSlot;
        float origin[3];
        float scale[3];
        uint32_t firstSlice;
    };
    struct SliceHdr
    {
        uint32_t rvCnt, riCnt, cvCnt, ciCnt;
    };

    if (static_cast<size_t>(bldgCount) * 36 > payload.size())
        throw std::runtime_error("RCGA truncated before building headers");

    std::vector<BldgHdr> bldgs(bldgCount);
    uint32_t totalSlices = 0;
    for (uint32_t i = 0; i < bldgCount; ++i)
    {
        BldgHdr& bh = bldgs[i];
        bh.bid = readU16LE(p + off + 0);
        bh.zCnt = p[off + 2];
        bh.localSlot = p[off + 3];
        bh.origin[0] = readF32LE(p + off + 4);
        bh.origin[1] = readF32LE(p + off + 8);
        bh.origin[2] = readF32LE(p + off + 12);
        bh.scale[0] = readF32LE(p + off + 16);
        bh.scale[1] = readF32LE(p + off + 20);
        bh.scale[2] = readF32LE(p + off + 24);
        bh.firstSlice = readU32LE(p + off + 28);
        if (bh.zCnt > 64 || bh.firstSlice != totalSlices)
            throw std::runtime_error("RCGA invalid building slice header");
        totalSlices += bh.zCnt;
        off += 36;
    }

    if (off + static_cast<size_t>(totalSlices) * 16 > payload.size())
        throw std::runtime_error("RCGA truncated before slice headers");

    std::vector<SliceHdr> slices(totalSlices);
    for (uint32_t s = 0; s < totalSlices; ++s)
    {
        slices[s].rvCnt = readU32LE(p + off + 0);
        slices[s].riCnt = readU32LE(p + off + 4);
        slices[s].cvCnt = readU32LE(p + off + 8);
        slices[s].ciCnt = readU32LE(p + off + 12);
        if ((slices[s].riCnt % 3) != 0 || (slices[s].ciCnt % 3) != 0)
            throw std::runtime_error("RCGA slice index count not multiple of 3");
        off += 16;
    }

    MaterialMesh mat;
    mat.materialId = 0;
    constexpr float kUvScale = 1.0f / 1024.0f;

    for (uint32_t b = 0; b < bldgCount; ++b)
    {
        const BldgHdr& bh = bldgs[b];
        bool skip = skipBids.find(bh.bid) != skipBids.end();

        for (uint32_t z = 0; z < bh.zCnt; ++z)
        {
            const SliceHdr& sl = slices[bh.firstSlice + z];
            size_t rVertBytes = static_cast<size_t>(sl.rvCnt) * 16;
            size_t rIdxBytes = static_cast<size_t>(sl.riCnt) * 2;
            size_t cVertBytes = static_cast<size_t>(sl.cvCnt) * 16;
            size_t cIdxBytes = static_cast<size_t>(sl.ciCnt) * 2;
            if (off + rVertBytes + rIdxBytes + cVertBytes + cIdxBytes > payload.size())
                throw std::runtime_error("RCGA truncated geometry stream");

            if (!skip && sl.rvCnt > 0 && sl.riCnt > 0)
            {
                uint32_t baseVert = static_cast<uint32_t>(mat.vertices.size());
                mat.vertices.resize(baseVert + sl.rvCnt);
                const uint8_t* vp = p + off;
                for (uint32_t vi = 0; vi < sl.rvCnt; ++vi)
                {
                    int16_t qx = readI16LE(vp + 0);
                    int16_t qy = readI16LE(vp + 2);
                    int16_t qz = readI16LE(vp + 4);
                    int8_t nx = static_cast<int8_t>(vp[6]);
                    int8_t ny = static_cast<int8_t>(vp[7]);
                    uint16_t qu = readU16LE(vp + 8);
                    uint16_t qv = readU16LE(vp + 10);

                    InputVertex& v = mat.vertices[baseVert + vi];
                    v.pos[0] = bh.origin[0] + static_cast<float>(qx) * bh.scale[0];
                    v.pos[1] = bh.origin[1] + static_cast<float>(qy) * bh.scale[1];
                    v.pos[2] = bh.origin[2] + static_cast<float>(qz) * bh.scale[2];
                    decodeOctNormal(nx, ny, v.normal);
                    v.uv[0] = static_cast<float>(qu) * kUvScale;
                    v.uv[1] = static_cast<float>(qv) * kUvScale;
                    // Preserve [ZoneIndex, MaterialPaletteId, EdgeWearAo, BldgLocalSlot] verbatim
                    v.attr[0] = vp[12];
                    v.attr[1] = vp[13];
                    v.attr[2] = vp[14];
                    v.attr[3] = vp[15];
                    vp += 16;
                }

                const uint8_t* ip = p + off + rVertBytes;
                for (uint32_t ii = 0; ii < sl.riCnt; ii += 3)
                {
                    uint16_t a = readU16LE(ip + 0);
                    uint16_t bIdx = readU16LE(ip + 2);
                    uint16_t c = readU16LE(ip + 4);
                    ip += 6;
                    if (a >= sl.rvCnt || bIdx >= sl.rvCnt || c >= sl.rvCnt)
                        throw std::runtime_error("RCGA render index out of range");
                    if (a == bIdx || bIdx == c || c == a)
                        continue;
                    mat.indices.push_back(baseVert + a);
                    mat.indices.push_back(baseVert + bIdx);
                    mat.indices.push_back(baseVert + c);
                }
            }

            off += rVertBytes + rIdxBytes + cVertBytes + cIdxBytes;
        }
    }

    if (!mat.indices.empty())
        outMaterials.push_back(std::move(mat));
    outFlags |= kClodFlagSourceWindingCcw;
}

// ============================================================================
// Loader 2b: .rcgaexp (Pre-staged city-wide RCGA export "RCE1")
// ============================================================================
static void loadRcgaExport(const std::string& path, std::vector<MaterialMesh>& outMaterials, uint32_t& outFlags)
{
    auto raw = readFileBytes(path);
    if (raw.size() < 16)
        throw std::runtime_error("RCGAEXP file too small");
    if (std::memcmp(raw.data(), "RCE1", 4) != 0)
        throw std::runtime_error("Invalid RCGAEXP magic (expected RCE1)");

    uint32_t vertCount = readU32LE(raw.data() + 4);
    uint32_t idxCount = readU32LE(raw.data() + 8);
    (void)readU32LE(raw.data() + 12); // maxBuildingId

    if (vertCount == 0 || idxCount == 0 || (idxCount % 3) != 0)
        throw std::runtime_error("Invalid RCGAEXP counts");

    uint64_t vertBytes = static_cast<uint64_t>(vertCount) * 44ULL;
    uint64_t idxBytes = static_cast<uint64_t>(idxCount) * 4ULL;
    if (16ULL + vertBytes + idxBytes != static_cast<uint64_t>(raw.size()))
        throw std::runtime_error("RCGAEXP payload size mismatch");

    MaterialMesh mat;
    mat.materialId = 0;
    mat.vertices.resize(vertCount);
    const uint8_t* vp = raw.data() + 16;
    for (uint32_t i = 0; i < vertCount; ++i)
    {
        InputVertex& v = mat.vertices[i];
        v.pos[0] = readF32LE(vp + 0);
        v.pos[1] = readF32LE(vp + 4);
        v.pos[2] = readF32LE(vp + 8);
        if (!std::isfinite(v.pos[0]) || !std::isfinite(v.pos[1]) || !std::isfinite(v.pos[2]))
            throw std::runtime_error("RCGAEXP v2 vertex " + std::to_string(i) + " has non-finite position");
        v.normal[0] = readF32LE(vp + 12);
        v.normal[1] = readF32LE(vp + 16);
        v.normal[2] = readF32LE(vp + 20);
        if (!std::isfinite(v.normal[0]) || !std::isfinite(v.normal[1]) || !std::isfinite(v.normal[2]))
            throw std::runtime_error("RCGAEXP v2 vertex " + std::to_string(i) + " has non-finite normal");
        v.uv[0] = readF32LE(vp + 24);
        v.uv[1] = readF32LE(vp + 28);
        v.attr[0] = vp[32]; // zoneIndex
        v.attr[1] = vp[33]; // palRaw
        v.attr[2] = vp[34]; // edgeWearAo
        v.attr[3] = vp[35]; // localSlot
        v.buildingId = readU32LE(vp + 36);
        v.packedRoofRgb555 = readU16LE(vp + 40);
        v.reserved = 0;
        vp += 44;
    }

    mat.indices.reserve(idxCount);
    const uint8_t* ip = raw.data() + 16 + vertBytes;
    for (uint32_t i = 0; i < idxCount; i += 3)
    {
        uint32_t a = readU32LE(ip + 0);
        uint32_t b = readU32LE(ip + 4);
        uint32_t c = readU32LE(ip + 8);
        ip += 12;
        if (a >= vertCount || b >= vertCount || c >= vertCount)
            throw std::runtime_error("RCGAEXP index out of range");
        if (a == b || b == c || c == a)
            continue;
        mat.indices.push_back(a);
        mat.indices.push_back(b);
        mat.indices.push_back(c);
    }

    if (!mat.indices.empty())
        outMaterials.push_back(std::move(mat));
    // Preserve CW winding from BuildRcgaTile (kClodFlagSourceWindingCcw = 0)
    outFlags &= ~kClodFlagSourceWindingCcw;
}

// ============================================================================
// Loader 2c: .rcgaexp v2 (Pre-staged city-wide RCGA + 3D facade kit export "RCE2")
// ============================================================================
static void loadRcgaExportV2(const std::string& path, std::vector<MaterialMesh>& outMaterials, uint32_t& outFlags)
{
    auto raw = readFileBytes(path);
    if (raw.size() < 20)
        throw std::runtime_error("RCGAEXP v2 file too small");
    if (std::memcmp(raw.data(), "RCE2", 4) != 0)
        throw std::runtime_error("Invalid RCGAEXP v2 magic (expected RCE2)");

    uint32_t vertCount = readU32LE(raw.data() + 4);
    uint32_t idxCount = readU32LE(raw.data() + 8);
    (void)readU32LE(raw.data() + 12); // maxBuildingId
    uint32_t tileCount = readU32LE(raw.data() + 16);

    if (vertCount == 0 || idxCount == 0 || (idxCount % 3) != 0)
        throw std::runtime_error("Invalid RCGAEXP v2 counts");
    if (tileCount == 0 || tileCount > 256u)
        throw std::runtime_error("Invalid RCGAEXP v2 tileCount: " + std::to_string(tileCount));

    uint64_t vertBytes = static_cast<uint64_t>(vertCount) * sizeof(InputVertexV2);
    uint64_t idxBytes = static_cast<uint64_t>(idxCount) * 4ULL;
    if (20ULL + vertBytes + idxBytes != static_cast<uint64_t>(raw.size()))
        throw std::runtime_error("RCGAEXP v2 payload size mismatch");

    std::vector<InputVertex> allVerts(vertCount);
    std::vector<uint8_t> vertTile(vertCount, 0);
    const uint8_t* vp = raw.data() + 20;
    for (uint32_t i = 0; i < vertCount; ++i)
    {
        InputVertex& v = allVerts[i];
        v.pos[0] = readF32LE(vp + 0);
        v.pos[1] = readF32LE(vp + 4);
        v.pos[2] = readF32LE(vp + 8);
        if (!std::isfinite(v.pos[0]) || !std::isfinite(v.pos[1]) || !std::isfinite(v.pos[2]))
            throw std::runtime_error("RCGAEXP v2 vertex " + std::to_string(i) + " has non-finite position");
        v.normal[0] = readF32LE(vp + 12);
        v.normal[1] = readF32LE(vp + 16);
        v.normal[2] = readF32LE(vp + 20);
        if (!std::isfinite(v.normal[0]) || !std::isfinite(v.normal[1]) || !std::isfinite(v.normal[2]))
            throw std::runtime_error("RCGAEXP v2 vertex " + std::to_string(i) + " has non-finite normal");
        v.uv[0] = readF32LE(vp + 24);
        v.uv[1] = readF32LE(vp + 28);
        v.attr[0] = vp[32]; // zoneIndex
        v.attr[1] = vp[33]; // palRaw
        v.attr[2] = vp[34]; // edgeWearAo
        v.attr[3] = vp[35]; // localSlot
        v.buildingId = readU32LE(vp + 36);
        v.packedRoofRgb555 = readU16LE(vp + 40);
        v.reserved = readU16LE(vp + 42);
        uint8_t tid = vp[44];
        if (tid >= tileCount)
            throw std::runtime_error("RCGAEXP v2 vertex tileIdx out of range: " + std::to_string(tid));
        vertTile[i] = tid;
        vp += sizeof(InputVertexV2);
    }

    std::vector<MaterialMesh> buckets(tileCount);
    for (uint32_t t = 0; t < tileCount; ++t)
        buckets[t].materialId = static_cast<uint8_t>(t);

    std::vector<uint32_t> localRemap(vertCount, UINT32_MAX);
    const uint8_t* ip = raw.data() + 20 + vertBytes;
    for (uint32_t i = 0; i < idxCount; i += 3)
    {
        uint32_t a = readU32LE(ip + 0);
        uint32_t b = readU32LE(ip + 4);
        uint32_t c = readU32LE(ip + 8);
        ip += 12;
        if (a >= vertCount || b >= vertCount || c >= vertCount)
            throw std::runtime_error("RCGAEXP v2 index out of range");
        if (a == b || b == c || c == a)
            continue;
        uint8_t tid = vertTile[a];
        if (vertTile[b] != tid || vertTile[c] != tid)
            throw std::runtime_error("RCGAEXP v2 triangle spans multiple tiles");

        MaterialMesh& bucket = buckets[tid];
        auto mapV = [&](uint32_t gi) -> uint32_t {
            uint32_t li = localRemap[gi];
            if (li == UINT32_MAX)
            {
                li = static_cast<uint32_t>(bucket.vertices.size());
                localRemap[gi] = li;
                bucket.vertices.push_back(allVerts[gi]);
            }
            return li;
        };
        bucket.indices.push_back(mapV(a));
        bucket.indices.push_back(mapV(b));
        bucket.indices.push_back(mapV(c));
    }

    for (uint32_t t = 0; t < tileCount; ++t)
    {
        if (!buckets[t].indices.empty())
            outMaterials.push_back(std::move(buckets[t]));
    }
    // Preserve CW winding from BuildRcgaTile and SionKitGlbDecoder (kClodFlagSourceWindingCcw = 0)
    outFlags &= ~kClodFlagSourceWindingCcw;
}

// ============================================================================
// Minimal JSON Parser + Loader 3: .glb (glTF 2.0 binary)
// ============================================================================
struct JsonVal
{
    enum class Kind { Null, Bool, Num, Str, Arr, Obj };
    Kind kind = Kind::Null;
    bool b = false;
    double num = 0.0;
    std::string str;
    std::vector<JsonVal> arr;
    std::map<std::string, JsonVal> obj;

    const JsonVal* get(const std::string& k) const
    {
        if (kind != Kind::Obj) return nullptr;
        auto it = obj.find(k);
        return it == obj.end() ? nullptr : &it->second;
    }
    int asInt(int def = 0) const { return kind == Kind::Num ? static_cast<int>(num) : def; }
    float asFloat(float def = 0.0f) const { return kind == Kind::Num ? static_cast<float>(num) : def; }
};

class JsonParser
{
public:
    JsonParser(const char* data, size_t len) : s_(data), len_(len), pos_(0) {}

    JsonVal parse()
    {
        skipWs();
        return parseVal();
    }

private:
    const char* s_;
    size_t len_;
    size_t pos_;

    void skipWs()
    {
        while (pos_ < len_ && (s_[pos_] == ' ' || s_[pos_] == '\t' || s_[pos_] == '\r' || s_[pos_] == '\n'))
            ++pos_;
    }

    char peek() const { return pos_ < len_ ? s_[pos_] : '\0'; }
    char take() { return pos_ < len_ ? s_[pos_++] : '\0'; }

    JsonVal parseVal()
    {
        skipWs();
        char c = peek();
        if (c == '{') return parseObj();
        if (c == '[') return parseArr();
        if (c == '"') { JsonVal v; v.kind = JsonVal::Kind::Str; v.str = parseStr(); return v; }
        if (c == 't') { pos_ += 4; JsonVal v; v.kind = JsonVal::Kind::Bool; v.b = true; return v; }
        if (c == 'f') { pos_ += 5; JsonVal v; v.kind = JsonVal::Kind::Bool; v.b = false; return v; }
        if (c == 'n') { pos_ += 4; return JsonVal{}; }
        if (c == '-' || std::isdigit(static_cast<unsigned char>(c))) return parseNum();
        throw std::runtime_error("Invalid JSON token in GLB");
    }

    std::string parseStr()
    {
        if (take() != '"') throw std::runtime_error("Expected '\"' in GLB JSON");
        std::string out;
        while (pos_ < len_)
        {
            char c = take();
            if (c == '"') return out;
            if (c == '\\' && pos_ < len_)
            {
                char e = take();
                switch (e)
                {
                case '"': case '\\': case '/': out.push_back(e); break;
                case 'b': out.push_back('\b'); break;
                case 'f': out.push_back('\f'); break;
                case 'n': out.push_back('\n'); break;
                case 'r': out.push_back('\r'); break;
                case 't': out.push_back('\t'); break;
                case 'u':
                    if (pos_ + 4 <= len_) pos_ += 4;
                    out.push_back('?');
                    break;
                default: out.push_back(e); break;
                }
            }
            else
            {
                out.push_back(c);
            }
        }
        throw std::runtime_error("Unterminated string in GLB JSON");
    }

    JsonVal parseNum()
    {
        size_t start = pos_;
        if (peek() == '-') ++pos_;
        while (pos_ < len_ && std::isdigit(static_cast<unsigned char>(s_[pos_]))) ++pos_;
        if (pos_ < len_ && s_[pos_] == '.')
        {
            ++pos_;
            while (pos_ < len_ && std::isdigit(static_cast<unsigned char>(s_[pos_]))) ++pos_;
        }
        if (pos_ < len_ && (s_[pos_] == 'e' || s_[pos_] == 'E'))
        {
            ++pos_;
            if (pos_ < len_ && (s_[pos_] == '+' || s_[pos_] == '-')) ++pos_;
            while (pos_ < len_ && std::isdigit(static_cast<unsigned char>(s_[pos_]))) ++pos_;
        }
        JsonVal v;
        v.kind = JsonVal::Kind::Num;
        v.num = std::strtod(std::string(s_ + start, pos_ - start).c_str(), nullptr);
        return v;
    }

    JsonVal parseArr()
    {
        take(); // '['
        JsonVal v;
        v.kind = JsonVal::Kind::Arr;
        skipWs();
        if (peek() == ']') { take(); return v; }
        while (pos_ < len_)
        {
            v.arr.push_back(parseVal());
            skipWs();
            char c = take();
            if (c == ']') return v;
            if (c != ',') throw std::runtime_error("Expected ',' or ']' in GLB JSON array");
        }
        throw std::runtime_error("Unterminated array in GLB JSON");
    }

    JsonVal parseObj()
    {
        take(); // '{'
        JsonVal v;
        v.kind = JsonVal::Kind::Obj;
        skipWs();
        if (peek() == '}') { take(); return v; }
        while (pos_ < len_)
        {
            skipWs();
            std::string key = parseStr();
            skipWs();
            if (take() != ':') throw std::runtime_error("Expected ':' in GLB JSON object");
            v.obj[std::move(key)] = parseVal();
            skipWs();
            char c = take();
            if (c == '}') return v;
            if (c != ',') throw std::runtime_error("Expected ',' or '}' in GLB JSON object");
        }
        throw std::runtime_error("Unterminated object in GLB JSON");
    }
};

// Column-major 4x4 matrix (matches glTF 2.0 spec)
struct Mat4
{
    float m[16];
    static Mat4 identity()
    {
        Mat4 r{};
        r.m[0] = r.m[5] = r.m[10] = r.m[15] = 1.0f;
        return r;
    }
};

static Mat4 mulMat4(const Mat4& a, const Mat4& b)
{
    Mat4 r{};
    for (int col = 0; col < 4; ++col)
    {
        for (int row = 0; row < 4; ++row)
        {
            float sum = 0.0f;
            for (int k = 0; k < 4; ++k)
                sum += a.m[k * 4 + row] * b.m[col * 4 + k];
            r.m[col * 4 + row] = sum;
        }
    }
    return r;
}

static Mat4 composeTRS(const float t[3], const float q[4], const float s[3])
{
    float qx = q[0], qy = q[1], qz = q[2], qw = q[3];
    float qlen = std::sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
    if (qlen > 1e-8f) { qx /= qlen; qy /= qlen; qz /= qlen; qw /= qlen; }
    else { qx = qy = qz = 0.0f; qw = 1.0f; }

    float xx = qx * qx, yy = qy * qy, zz = qz * qz;
    float xy = qx * qy, xz = qx * qz, yz = qy * qz;
    float wx = qw * qx, wy = qw * qy, wz = qw * qz;

    Mat4 r = Mat4::identity();
    r.m[0] = (1.0f - 2.0f * (yy + zz)) * s[0];
    r.m[1] = (2.0f * (xy + wz)) * s[0];
    r.m[2] = (2.0f * (xz - wy)) * s[0];
    r.m[4] = (2.0f * (xy - wz)) * s[1];
    r.m[5] = (1.0f - 2.0f * (xx + zz)) * s[1];
    r.m[6] = (2.0f * (yz + wx)) * s[1];
    r.m[8] = (2.0f * (xz + wy)) * s[2];
    r.m[9] = (2.0f * (yz - wx)) * s[2];
    r.m[10] = (1.0f - 2.0f * (xx + yy)) * s[2];
    r.m[12] = t[0];
    r.m[13] = t[1];
    r.m[14] = t[2];
    return r;
}

static void transformPoint(const Mat4& m, const float in[3], float out[3])
{
    out[0] = m.m[0] * in[0] + m.m[4] * in[1] + m.m[8] * in[2] + m.m[12];
    out[1] = m.m[1] * in[0] + m.m[5] * in[1] + m.m[9] * in[2] + m.m[13];
    out[2] = m.m[2] * in[0] + m.m[6] * in[1] + m.m[10] * in[2] + m.m[14];
}

static float det3x3(const Mat4& m)
{
    float a = m.m[0], b = m.m[4], c = m.m[8];
    float d = m.m[1], e = m.m[5], f = m.m[9];
    float g = m.m[2], h = m.m[6], i = m.m[10];
    return a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
}

static void transformNormal(const Mat4& m, const float in[3], float out[3])
{
    // Cofactor matrix of upper 3x3 (equals det * inverse-transpose)
    float a = m.m[0], b = m.m[4], c = m.m[8];
    float d = m.m[1], e = m.m[5], f = m.m[9];
    float g = m.m[2], h = m.m[6], i = m.m[10];
    float c00 = e * i - f * h, c01 = -(d * i - f * g), c02 = d * h - e * g;
    float c10 = -(b * i - c * h), c11 = a * i - c * g, c12 = -(a * h - b * g);
    float c20 = b * f - c * e, c21 = -(a * f - c * d), c22 = a * e - b * d;
    float det = a * c00 + b * c01 + c * c02;
    float sign = det < 0.0f ? -1.0f : 1.0f;
    float nx = (c00 * in[0] + c01 * in[1] + c02 * in[2]) * sign;
    float ny = (c10 * in[0] + c11 * in[1] + c12 * in[2]) * sign;
    float nz = (c20 * in[0] + c21 * in[1] + c22 * in[2]) * sign;
    float len = std::sqrt(nx * nx + ny * ny + nz * nz);
    if (len > 1e-8f)
    {
        out[0] = nx / len;
        out[1] = ny / len;
        out[2] = nz / len;
    }
    else
    {
        out[0] = 0.0f;
        out[1] = 1.0f;
        out[2] = 0.0f;
    }
}

static int gltfComponentBytes(int compType)
{
    switch (compType)
    {
    case 5120: case 5121: return 1;
    case 5122: case 5123: return 2;
    case 5125: case 5126: return 4;
    default: throw std::runtime_error("Unsupported glTF componentType: " + std::to_string(compType));
    }
}

static int gltfTypeComponents(const std::string& t)
{
    if (t == "SCALAR") return 1;
    if (t == "VEC2") return 2;
    if (t == "VEC3") return 3;
    if (t == "VEC4") return 4;
    throw std::runtime_error("Unsupported glTF accessor type: " + t);
}

static float readNormalizedComponent(const uint8_t* p, int compType)
{
    switch (compType)
    {
    case 5126: return readF32LE(p);
    case 5121: return static_cast<float>(*p) / 255.0f;
    case 5123: return static_cast<float>(readU16LE(p)) / 65535.0f;
    default: throw std::runtime_error("Unsupported glTF normalized componentType: " + std::to_string(compType));
    }
}

static void loadGlb(const std::string& path, std::vector<MaterialMesh>& outMaterials, uint32_t& outFlags)
{
    auto raw = readFileBytes(path);
    if (raw.size() < 12)
        throw std::runtime_error("GLB file too small");
    if (readU32LE(raw.data()) != 0x46546C67u) // "glTF"
        throw std::runtime_error("Invalid GLB magic");
    if (readU32LE(raw.data() + 4) != 2u)
        throw std::runtime_error("Unsupported GLB version");
    uint32_t totalLen = readU32LE(raw.data() + 8);
    if (totalLen < 12 || totalLen > raw.size())
        throw std::runtime_error("Invalid GLB length");

    const uint8_t* jsonPtr = nullptr;
    size_t jsonLen = 0;
    const uint8_t* binPtr = nullptr;
    size_t binLen = 0;

    size_t cursor = 12;
    while (cursor + 8 <= totalLen)
    {
        uint32_t chunkLen = readU32LE(raw.data() + cursor);
        uint32_t chunkType = readU32LE(raw.data() + cursor + 4);
        cursor += 8;
        if (cursor + chunkLen > totalLen)
            throw std::runtime_error("GLB chunk exceeds total length");
        if (chunkType == 0x4E4F534Au && !jsonPtr)
        {
            jsonPtr = raw.data() + cursor;
            jsonLen = chunkLen;
        }
        else if (chunkType == 0x004E4942u && !binPtr)
        {
            binPtr = raw.data() + cursor;
            binLen = chunkLen;
        }
        cursor += chunkLen;
    }
    if (!jsonPtr || jsonLen == 0)
        throw std::runtime_error("GLB missing JSON chunk");

    JsonParser parser(reinterpret_cast<const char*>(jsonPtr), jsonLen);
    JsonVal root = parser.parse();

    struct BufferView { size_t byteOffset = 0, byteLength = 0, byteStride = 0; };
    struct Accessor { int bufferView = -1; size_t byteOffset = 0; int componentType = 0; size_t count = 0; std::string type; };
    struct Prim { int pos = -1, nrm = -1, uv = -1, col0 = -1, idx = -1, mat = -1, mode = 4; };
    struct Mesh { std::vector<Prim> prims; };
    struct Node { int mesh = -1; std::vector<int> children; Mat4 local = Mat4::identity(); };

    std::vector<BufferView> bvs;
    if (auto* arr = root.get("bufferViews"); arr && arr->kind == JsonVal::Kind::Arr)
    {
        for (const auto& e : arr->arr)
        {
            BufferView bv;
            if (auto* p = e.get("byteOffset")) bv.byteOffset = static_cast<size_t>(p->asInt(0));
            if (auto* p = e.get("byteLength")) bv.byteLength = static_cast<size_t>(p->asInt(0));
            if (auto* p = e.get("byteStride")) bv.byteStride = static_cast<size_t>(p->asInt(0));
            bvs.push_back(bv);
        }
    }

    std::vector<Accessor> accs;
    if (auto* arr = root.get("accessors"); arr && arr->kind == JsonVal::Kind::Arr)
    {
        for (const auto& e : arr->arr)
        {
            Accessor a;
            if (auto* p = e.get("bufferView")) a.bufferView = p->asInt(-1);
            if (auto* p = e.get("byteOffset")) a.byteOffset = static_cast<size_t>(p->asInt(0));
            if (auto* p = e.get("componentType")) a.componentType = p->asInt(0);
            if (auto* p = e.get("count")) a.count = static_cast<size_t>(p->asInt(0));
            if (auto* p = e.get("type"); p && p->kind == JsonVal::Kind::Str) a.type = p->str;
            accs.push_back(a);
        }
    }

    std::vector<Mesh> meshes;
    if (auto* arr = root.get("meshes"); arr && arr->kind == JsonVal::Kind::Arr)
    {
        for (const auto& me : arr->arr)
        {
            Mesh m;
            if (auto* parr = me.get("primitives"); parr && parr->kind == JsonVal::Kind::Arr)
            {
                for (const auto& pe : parr->arr)
                {
                    Prim pr;
                    if (auto* p = pe.get("mode")) pr.mode = p->asInt(4);
                    if (auto* p = pe.get("indices")) pr.idx = p->asInt(-1);
                    if (auto* p = pe.get("material")) pr.mat = p->asInt(-1);
                    if (auto* attr = pe.get("attributes"))
                    {
                        if (auto* p = attr->get("POSITION")) pr.pos = p->asInt(-1);
                        if (auto* p = attr->get("NORMAL")) pr.nrm = p->asInt(-1);
                        if (auto* p = attr->get("TEXCOORD_0")) pr.uv = p->asInt(-1);
                        if (auto* p = attr->get("COLOR_0")) pr.col0 = p->asInt(-1);
                    }
                    m.prims.push_back(pr);
                }
            }
            meshes.push_back(std::move(m));
        }
    }

    std::vector<Node> nodes;
    if (auto* arr = root.get("nodes"); arr && arr->kind == JsonVal::Kind::Arr)
    {
        for (const auto& ne : arr->arr)
        {
            Node nd;
            if (auto* p = ne.get("mesh")) nd.mesh = p->asInt(-1);
            if (auto* ch = ne.get("children"); ch && ch->kind == JsonVal::Kind::Arr)
                for (const auto& c : ch->arr) nd.children.push_back(c.asInt(-1));
            if (auto* mat = ne.get("matrix"); mat && mat->kind == JsonVal::Kind::Arr && mat->arr.size() == 16)
            {
                for (int k = 0; k < 16; ++k) nd.local.m[k] = mat->arr[k].asFloat(0.0f);
            }
            else
            {
                float t[3] = {0, 0, 0};
                float q[4] = {0, 0, 0, 1};
                float s[3] = {1, 1, 1};
                if (auto* p = ne.get("translation"); p && p->kind == JsonVal::Kind::Arr && p->arr.size() == 3)
                    for (int k = 0; k < 3; ++k) t[k] = p->arr[k].asFloat(0.0f);
                if (auto* p = ne.get("rotation"); p && p->kind == JsonVal::Kind::Arr && p->arr.size() == 4)
                    for (int k = 0; k < 4; ++k) q[k] = p->arr[k].asFloat(k == 3 ? 1.0f : 0.0f);
                if (auto* p = ne.get("scale"); p && p->kind == JsonVal::Kind::Arr && p->arr.size() == 3)
                    for (int k = 0; k < 3; ++k) s[k] = p->arr[k].asFloat(1.0f);
                nd.local = composeTRS(t, q, s);
            }
            nodes.push_back(std::move(nd));
        }
    }

    std::vector<int> rootNodes;
    if (auto* scenes = root.get("scenes"); scenes && scenes->kind == JsonVal::Kind::Arr && !scenes->arr.empty())
    {
        int sIdx = 0;
        if (auto* sc = root.get("scene")) sIdx = sc->asInt(0);
        if (sIdx >= 0 && static_cast<size_t>(sIdx) < scenes->arr.size())
        {
            if (auto* narr = scenes->arr[sIdx].get("nodes"); narr && narr->kind == JsonVal::Kind::Arr)
                for (const auto& n : narr->arr) rootNodes.push_back(n.asInt(-1));
        }
    }
    else
    {
        for (int i = 0; i < static_cast<int>(nodes.size()); ++i) rootNodes.push_back(i);
    }

    auto getAccPtr = [&](int accIdx, size_t& outStride, size_t& outCount, int& outCompType, int& outNumComp) -> const uint8_t* {
        if (accIdx < 0 || static_cast<size_t>(accIdx) >= accs.size())
            throw std::runtime_error("GLB accessor index out of range");
        const Accessor& a = accs[accIdx];
        if (a.bufferView < 0 || static_cast<size_t>(a.bufferView) >= bvs.size())
            throw std::runtime_error("GLB bufferView index out of range");
        const BufferView& bv = bvs[a.bufferView];
        int cb = gltfComponentBytes(a.componentType);
        int nc = gltfTypeComponents(a.type);
        size_t elemSize = static_cast<size_t>(cb * nc);
        size_t stride = bv.byteStride > 0 ? bv.byteStride : elemSize;
        size_t start = bv.byteOffset + a.byteOffset;
        if (!binPtr || (a.count > 0 && start + (a.count - 1) * stride + elemSize > binLen))
            throw std::runtime_error("GLB accessor out of BIN bounds");
        outStride = stride;
        outCount = a.count;
        outCompType = a.componentType;
        outNumComp = nc;
        return binPtr + start;
    };

    std::map<uint8_t, MaterialMesh> byMat;

    auto emitMesh = [&](const Mesh& mesh, const Mat4& world) {
        bool flipWinding = det3x3(world) < 0.0f;
        for (const Prim& pr : mesh.prims)
        {
            if (pr.mode != 4 || pr.pos < 0)
                continue;
            uint8_t matId = pr.mat >= 0 ? static_cast<uint8_t>(std::min(pr.mat, 255)) : 0;
            MaterialMesh& dst = byMat[matId];
            dst.materialId = matId;

            size_t pStride, pCount;
            int pComp, pNc;
            const uint8_t* pBase = getAccPtr(pr.pos, pStride, pCount, pComp, pNc);
            if (pComp != 5126 || pNc != 3)
                throw std::runtime_error("GLB POSITION must be VEC3 float");

            size_t nStride = 0, nCount = 0; int nComp = 0, nNc = 0;
            const uint8_t* nBase = pr.nrm >= 0 ? getAccPtr(pr.nrm, nStride, nCount, nComp, nNc) : nullptr;

            size_t uStride = 0, uCount = 0; int uComp = 0, uNc = 0;
            const uint8_t* uBase = pr.uv >= 0 ? getAccPtr(pr.uv, uStride, uCount, uComp, uNc) : nullptr;

            size_t cStride = 0, cCount = 0; int cComp = 0, cNc = 0;
            const uint8_t* cBase = pr.col0 >= 0 ? getAccPtr(pr.col0, cStride, cCount, cComp, cNc) : nullptr;

            uint32_t baseVert = static_cast<uint32_t>(dst.vertices.size());
            dst.vertices.resize(baseVert + pCount);

            for (size_t i = 0; i < pCount; ++i)
            {
                InputVertex& v = dst.vertices[baseVert + i];
                const uint8_t* pp = pBase + i * pStride;
                float lp[3] = {readF32LE(pp + 0), readF32LE(pp + 4), readF32LE(pp + 8)};
                transformPoint(world, lp, v.pos);

                if (nBase && i < nCount && nComp == 5126 && nNc == 3)
                {
                    const uint8_t* np = nBase + i * nStride;
                    float ln[3] = {readF32LE(np + 0), readF32LE(np + 4), readF32LE(np + 8)};
                    transformNormal(world, ln, v.normal);
                }
                else
                {
                    v.normal[0] = 0.0f; v.normal[1] = 1.0f; v.normal[2] = 0.0f;
                }

                if (uBase && i < uCount && uNc >= 2)
                {
                    const uint8_t* up = uBase + i * uStride;
                    int cb = gltfComponentBytes(uComp);
                    v.uv[0] = readNormalizedComponent(up, uComp);
                    v.uv[1] = readNormalizedComponent(up + cb, uComp);
                }
                else
                {
                    v.uv[0] = 0.0f; v.uv[1] = 0.0f;
                }

                if (cBase && i < cCount && (cNc == 3 || cNc == 4))
                {
                    const uint8_t* cp = cBase + i * cStride;
                    int cb = gltfComponentBytes(cComp);
                    for (int k = 0; k < 4; ++k)
                    {
                        float cf = (k < cNc) ? readNormalizedComponent(cp + k * cb, cComp) : 1.0f;
                        v.attr[k] = static_cast<uint8_t>(std::clamp(std::lround(cf * 255.0f), 0L, 255L));
                    }
                }
                else
                {
                    v.attr[0] = 255; v.attr[1] = 255; v.attr[2] = 255; v.attr[3] = 255;
                }
            }

            std::vector<uint32_t> primIdx;
            if (pr.idx >= 0)
            {
                size_t iStride, iCount;
                int iComp, iNc;
                const uint8_t* iBase = getAccPtr(pr.idx, iStride, iCount, iComp, iNc);
                primIdx.resize(iCount);
                for (size_t i = 0; i < iCount; ++i)
                {
                    const uint8_t* ip = iBase + i * iStride;
                    uint32_t idxVal = 0;
                    if (iComp == 5121) idxVal = *ip;
                    else if (iComp == 5123) idxVal = readU16LE(ip);
                    else if (iComp == 5125) idxVal = readU32LE(ip);
                    else throw std::runtime_error("Unsupported GLB index componentType");
                    if (idxVal >= pCount)
                        throw std::runtime_error("GLB index out of range");
                    primIdx[i] = idxVal;
                }
            }
            else
            {
                primIdx.resize(pCount);
                for (size_t i = 0; i < pCount; ++i) primIdx[i] = static_cast<uint32_t>(i);
            }

            bool computeFlatNormals = !nBase;
            for (size_t i = 0; i + 2 < primIdx.size(); i += 3)
            {
                uint32_t a = primIdx[i + 0];
                uint32_t b = flipWinding ? primIdx[i + 2] : primIdx[i + 1];
                uint32_t c = flipWinding ? primIdx[i + 1] : primIdx[i + 2];
                if (a == b || b == c || c == a) continue;
                if (computeFlatNormals)
                {
                    const float* va = dst.vertices[baseVert + a].pos;
                    const float* vb = dst.vertices[baseVert + b].pos;
                    const float* vc = dst.vertices[baseVert + c].pos;
                    float e1[3] = {vb[0] - va[0], vb[1] - va[1], vb[2] - va[2]};
                    float e2[3] = {vc[0] - va[0], vc[1] - va[1], vc[2] - va[2]};
                    float fn[3] = {
                        e1[1] * e2[2] - e1[2] * e2[1],
                        e1[2] * e2[0] - e1[0] * e2[2],
                        e1[0] * e2[1] - e1[1] * e2[0]
                    };
                    float l = std::sqrt(fn[0] * fn[0] + fn[1] * fn[1] + fn[2] * fn[2]);
                    if (l > 1e-8f)
                    {
                        fn[0] /= l; fn[1] /= l; fn[2] /= l;
                        std::memcpy(dst.vertices[baseVert + a].normal, fn, 12);
                        std::memcpy(dst.vertices[baseVert + b].normal, fn, 12);
                        std::memcpy(dst.vertices[baseVert + c].normal, fn, 12);
                    }
                }
                dst.indices.push_back(baseVert + a);
                dst.indices.push_back(baseVert + b);
                dst.indices.push_back(baseVert + c);
            }
        }
    };

    std::set<int> visited;
    auto walk = [&](auto&& self, int nodeIdx, const Mat4& parentWorld, int depth) -> void {
        if (nodeIdx < 0 || static_cast<size_t>(nodeIdx) >= nodes.size() || depth > 64)
            return;
        if (!visited.insert(nodeIdx).second)
            return;
        const Node& nd = nodes[nodeIdx];
        Mat4 world = mulMat4(parentWorld, nd.local);
        if (nd.mesh >= 0 && static_cast<size_t>(nd.mesh) < meshes.size())
            emitMesh(meshes[nd.mesh], world);
        for (int ch : nd.children)
            self(self, ch, world, depth + 1);
    };

    for (int rn : rootNodes)
        walk(walk, rn, Mat4::identity(), 0);

    for (auto& kv : byMat)
    {
        if (!kv.second.indices.empty())
            outMaterials.push_back(std::move(kv.second));
    }
    outFlags |= kClodFlagSourceWindingCcw;
}

// ============================================================================
// Loader 4: --foliage-pack (Multi-species .rfol manifest JSON -> .clod v1)
// ============================================================================
struct FoliageSpeciesStats
{
    uint32_t archetypeIdx = 0;
    std::string name;
    uint32_t lod0Tris = 0;
    float minY = FLT_MAX;
    float maxY = -FLT_MAX;
    float canonCenterY = 0.0f;
    float canonRadius = 1.0f;
    uint32_t rootOffset = 0;
    uint32_t rootCount = 0;
    uint32_t clusterOffset = 0;
    uint32_t clusterCount = 0;
    uint32_t horizonClusterIdx = 0;
    uint32_t horizonTriCount = 0;
    float maxRootError = 0.0f;
};

static void loadFoliagePack(
    const std::string& manifestPath,
    std::vector<MaterialMesh>& outMaterials,
    uint32_t& outFlags,
    std::vector<FoliageSpeciesStats>& outSpeciesStats)
{
    auto rawJson = readFileBytes(manifestPath);
    JsonParser parser(reinterpret_cast<const char*>(rawJson.data()), rawJson.size());
    JsonVal root = parser.parse();

    const JsonVal* entries = root.get("entries");
    if (!entries || entries->kind != JsonVal::Kind::Arr || entries->arr.empty())
        throw std::runtime_error("Foliage pack manifest missing non-empty 'entries' array");

    std::map<uint8_t, MaterialMesh> byMat;
    std::map<uint32_t, FoliageSpeciesStats> byArch;
    std::map<uint32_t, std::vector<std::array<float, 3>>> archPositions;

    for (const JsonVal& item : entries->arr)
    {
        const JsonVal* archVal = item.get("archetypeIdx");
        const JsonVal* pathVal = item.get("path");
        if (!archVal || !pathVal || pathVal->kind != JsonVal::Kind::Str)
            throw std::runtime_error("Foliage pack entry missing 'archetypeIdx' or 'path'");

        uint32_t archIdx = static_cast<uint32_t>(archVal->asInt(0));
        if (archIdx > 127u)
            throw std::runtime_error("Foliage pack archetypeIdx out of range: " + std::to_string(archIdx));

        auto& st = byArch[archIdx];
        st.archetypeIdx = archIdx;
        if (const JsonVal* nameVal = item.get("name"); nameVal && nameVal->kind == JsonVal::Kind::Str && !nameVal->str.empty())
            st.name = nameVal->str;

        auto raw = readFileBytes(pathVal->str);
        if (raw.size() < 9)
            throw std::runtime_error("RFOL file too small: " + pathVal->str);

        uint32_t vertCount = readU32LE(raw.data() + 0);
        uint32_t idxCount = readU32LE(raw.data() + 4);
        uint8_t isLeaf = raw[8] ? 1u : 0u;
        if (vertCount == 0 || idxCount == 0 || (idxCount % 3) != 0)
            throw std::runtime_error("Invalid RFOL counts in: " + pathVal->str);

        uint64_t vertBytes = static_cast<uint64_t>(vertCount) * sizeof(InputVertex);
        uint64_t idxBytes = static_cast<uint64_t>(idxCount) * sizeof(uint32_t);
        if (9ULL + vertBytes + idxBytes != static_cast<uint64_t>(raw.size()))
            throw std::runtime_error("RFOL payload size mismatch in: " + pathVal->str);

        uint8_t matId = static_cast<uint8_t>(archIdx * 2u + isLeaf);
        MaterialMesh& dst = byMat[matId];
        dst.materialId = matId;

        uint32_t baseVert = static_cast<uint32_t>(dst.vertices.size());
        dst.vertices.resize(baseVert + vertCount);
        std::memcpy(dst.vertices.data() + baseVert, raw.data() + 9, static_cast<size_t>(vertBytes));

        auto& posList = archPositions[archIdx];
        posList.reserve(posList.size() + vertCount);
        for (uint32_t vi = 0; vi < vertCount; ++vi)
        {
            const InputVertex& v = dst.vertices[baseVert + vi];
            st.minY = std::min(st.minY, v.pos[1]);
            st.maxY = std::max(st.maxY, v.pos[1]);
            posList.push_back({v.pos[0], v.pos[1], v.pos[2]});
        }

        const uint8_t* ip = raw.data() + 9 + vertBytes;
        dst.indices.reserve(dst.indices.size() + idxCount);
        uint32_t validTris = 0;
        for (uint32_t ii = 0; ii < idxCount; ii += 3)
        {
            uint32_t a = readU32LE(ip + 0);
            uint32_t b = readU32LE(ip + 4);
            uint32_t c = readU32LE(ip + 8);
            ip += 12;
            if (a >= vertCount || b >= vertCount || c >= vertCount)
                throw std::runtime_error("RFOL index out of range in: " + pathVal->str);
            if (a == b || b == c || c == a)
                continue;
            dst.indices.push_back(baseVert + a);
            dst.indices.push_back(baseVert + b);
            dst.indices.push_back(baseVert + c);
            validTris++;
        }
        st.lod0Tris += validTris;
    }

    for (auto& kv : byMat)
    {
        if (!kv.second.indices.empty())
            outMaterials.push_back(std::move(kv.second));
    }

    outSpeciesStats.clear();
    for (auto& kv : byArch)
    {
        FoliageSpeciesStats st = kv.second;
        if (st.minY <= st.maxY)
        {
            st.canonCenterY = 0.5f * (st.minY + st.maxY);
            float maxR2 = 0.0f;
            for (const auto& p : archPositions[st.archetypeIdx])
            {
                float dy = p[1] - st.canonCenterY;
                float r2 = p[0] * p[0] + dy * dy + p[2] * p[2];
                if (r2 > maxR2) maxR2 = r2;
            }
            st.canonRadius = std::max(0.5f, std::sqrt(maxR2));
        }
        outSpeciesStats.push_back(std::move(st));
    }

    outFlags |= kClodFlagSourceWindingCcw;
}

// ============================================================================
// Loader 5: --kit-pack (Multi-archetype Brokkr kit .rfol manifest JSON -> .clod v1)
// ============================================================================
struct KitArchetypeStats
{
    uint32_t archetypeIdx = 0;
    std::string name;
    std::string relativeGlbPath;
    uint32_t lod0Tris = 0;
    float boundsMin[3] = {FLT_MAX, FLT_MAX, FLT_MAX};
    float boundsMax[3] = {-FLT_MAX, -FLT_MAX, -FLT_MAX};
    float canonCenter[3] = {0.0f, 0.0f, 0.0f};
    float canonRadius = 0.25f;
    uint32_t rootOffset = 0;
    uint32_t rootCount = 0;
    uint32_t clusterOffset = 0;
    uint32_t clusterCount = 0;
    uint32_t horizonClusterIdx = 0;
    uint32_t horizonTriCount = 0;
    float maxRootError = 0.0f;
};

static std::string jsonEscape(const std::string& s)
{
    std::string out;
    out.reserve(s.size() + 8);
    for (char ch : s)
    {
        if (ch == '\\') out += "\\\\";
        else if (ch == '"') out += "\\\"";
        else if (ch == '\n') out += "\\n";
        else if (ch == '\r') out += "\\r";
        else if (ch == '\t') out += "\\t";
        else out.push_back(ch);
    }
    return out;
}

static void loadKitPack(
    const std::string& manifestPath,
    std::vector<MaterialMesh>& outMaterials,
    uint32_t& outFlags,
    std::vector<KitArchetypeStats>& outKitStats)
{
    auto rawJson = readFileBytes(manifestPath);
    JsonParser parser(reinterpret_cast<const char*>(rawJson.data()), rawJson.size());
    JsonVal root = parser.parse();

    const JsonVal* entries = root.get("entries");
    if (!entries || entries->kind != JsonVal::Kind::Arr || entries->arr.empty())
        throw std::runtime_error("Kit pack manifest missing non-empty 'entries' array");

    std::map<std::pair<uint32_t, uint8_t>, MaterialMesh> byMat;
    std::map<uint32_t, KitArchetypeStats> byArch;
    std::map<uint32_t, std::vector<std::array<float, 3>>> archPositions;

    for (const JsonVal& item : entries->arr)
    {
        const JsonVal* archVal = item.get("archetypeIdx");
        const JsonVal* kitSlotVal = item.get("kitSlot");
        const JsonVal* pathVal = item.get("path");
        if (!archVal || !kitSlotVal || !pathVal || pathVal->kind != JsonVal::Kind::Str)
            throw std::runtime_error("Kit pack entry missing 'archetypeIdx', 'kitSlot', or 'path'");

        int64_t archSigned = archVal->asInt(-1);
        if (archSigned < 0 || archSigned > 255)
            throw std::runtime_error("Kit pack archetypeIdx out of range: " + std::to_string(archSigned));
        uint32_t archIdx = static_cast<uint32_t>(archSigned);

        int64_t slotSigned = kitSlotVal->asInt(-1);
        if (slotSigned < 0 || slotSigned > 31)
            throw std::runtime_error("Kit pack kitSlot out of range: " + std::to_string(slotSigned));
        uint8_t kitSlot = static_cast<uint8_t>(slotSigned);

        auto& st = byArch[archIdx];
        st.archetypeIdx = archIdx;
        if (const JsonVal* nameVal = item.get("name"); nameVal && nameVal->kind == JsonVal::Kind::Str && !nameVal->str.empty())
            st.name = nameVal->str;
        if (const JsonVal* relVal = item.get("relativeGlbPath"); relVal && relVal->kind == JsonVal::Kind::Str && !relVal->str.empty())
            st.relativeGlbPath = relVal->str;

        auto raw = readFileBytes(pathVal->str);
        if (raw.size() < 9)
            throw std::runtime_error("Kit RFOL file too small: " + pathVal->str);

        uint32_t vertCount = readU32LE(raw.data() + 0);
        uint32_t idxCount = readU32LE(raw.data() + 4);
        if (vertCount == 0 || idxCount == 0 || (idxCount % 3) != 0)
            throw std::runtime_error("Invalid Kit RFOL counts in: " + pathVal->str);

        uint64_t vertBytes = static_cast<uint64_t>(vertCount) * sizeof(InputVertex);
        uint64_t idxBytes = static_cast<uint64_t>(idxCount) * sizeof(uint32_t);
        if (9ULL + vertBytes + idxBytes != static_cast<uint64_t>(raw.size()))
            throw std::runtime_error("Kit RFOL payload size mismatch in: " + pathVal->str);

        MaterialMesh& dst = byMat[std::make_pair(archIdx, kitSlot)];
        dst.materialId = static_cast<uint8_t>(archIdx);

        uint32_t baseVert = static_cast<uint32_t>(dst.vertices.size());
        dst.vertices.resize(baseVert + vertCount);
        std::memcpy(dst.vertices.data() + baseVert, raw.data() + 9, static_cast<size_t>(vertBytes));

        auto& posList = archPositions[archIdx];
        posList.reserve(posList.size() + vertCount);
        for (uint32_t vi = 0; vi < vertCount; ++vi)
        {
            InputVertex& v = dst.vertices[baseVert + vi];
            v.attr[0] = kitSlot;
            for (int k = 0; k < 3; ++k)
            {
                st.boundsMin[k] = std::min(st.boundsMin[k], v.pos[k]);
                st.boundsMax[k] = std::max(st.boundsMax[k], v.pos[k]);
            }
            posList.push_back({v.pos[0], v.pos[1], v.pos[2]});
        }

        const uint8_t* ip = raw.data() + 9 + vertBytes;
        dst.indices.reserve(dst.indices.size() + idxCount);
        uint32_t validTris = 0;
        for (uint32_t ii = 0; ii < idxCount; ii += 3)
        {
            uint32_t a = readU32LE(ip + 0);
            uint32_t b = readU32LE(ip + 4);
            uint32_t c = readU32LE(ip + 8);
            ip += 12;
            if (a >= vertCount || b >= vertCount || c >= vertCount)
                throw std::runtime_error("Kit RFOL index out of range in: " + pathVal->str);
            if (a == b || b == c || c == a)
                continue;
            dst.indices.push_back(baseVert + a);
            dst.indices.push_back(baseVert + b);
            dst.indices.push_back(baseVert + c);
            validTris++;
        }
        st.lod0Tris += validTris;
    }

    for (auto& kv : byMat)
    {
        if (!kv.second.indices.empty())
            outMaterials.push_back(std::move(kv.second));
    }

    outKitStats.clear();
    for (auto& kv : byArch)
    {
        KitArchetypeStats st = kv.second;
        if (st.boundsMin[0] <= st.boundsMax[0])
        {
            for (int k = 0; k < 3; ++k)
                st.canonCenter[k] = 0.5f * (st.boundsMin[k] + st.boundsMax[k]);
            float maxR2 = 0.0f;
            for (const auto& p : archPositions[st.archetypeIdx])
            {
                float dx = p[0] - st.canonCenter[0];
                float dy = p[1] - st.canonCenter[1];
                float dz = p[2] - st.canonCenter[2];
                float r2 = dx * dx + dy * dy + dz * dz;
                if (r2 > maxR2) maxR2 = r2;
            }
            st.canonRadius = std::max(0.25f, std::sqrt(maxR2));
        }
        outKitStats.push_back(std::move(st));
    }

    outFlags |= kClodFlagSourceWindingCcw;
}
// ============================================================================
static void dedupMaterialMesh(MaterialMesh& mat)
{
    if (mat.indices.empty() || mat.vertices.empty())
        return;
    std::vector<unsigned int> remap(mat.vertices.size());
    size_t uniqueVerts = meshopt_generateVertexRemap(
        remap.data(), mat.indices.data(), mat.indices.size(),
        mat.vertices.data(), mat.vertices.size(), sizeof(InputVertex));

    std::vector<InputVertex> newVerts(uniqueVerts);
    std::vector<uint32_t> newIndices(mat.indices.size());
    meshopt_remapVertexBuffer(newVerts.data(), mat.vertices.data(), mat.vertices.size(), sizeof(InputVertex), remap.data());
    meshopt_remapIndexBuffer(newIndices.data(), mat.indices.data(), mat.indices.size(), remap.data());

    mat.vertices = std::move(newVerts);
    mat.indices = std::move(newIndices);
}

static bool floatLessDet(float a, float b)
{
    if (a != b) return a < b;
    return false;
}

static void writeClod(
    const std::string& outPath,
    std::vector<MaterialMesh>& materials,
    uint32_t baseFlags,
    uint32_t formatVersion,
    uint8_t vertexStride,
    size_t partitionSize,
    bool quiet,
    bool foliagePackMode = false,
    std::vector<FoliageSpeciesStats>* speciesStats = nullptr,
    const std::string& metaOutPath = "",
    bool kitPackMode = false,
    std::vector<KitArchetypeStats>* kitStats = nullptr)
{
    if (materials.empty())
        throw std::runtime_error("Input mesh contains zero triangles");
    if (vertexStride != 16u && vertexStride != 24u)
        throw std::runtime_error("Unsupported vertexStride: " + std::to_string(vertexStride));

    // 1. Deduplicate vertices per material and compute global AABB (and per-tile union AABBs for v3)
    float boundsMin[3] = {FLT_MAX, FLT_MAX, FLT_MAX};
    float boundsMax[3] = {-FLT_MAX, -FLT_MAX, -FLT_MAX};
    std::array<ClodTileBounds, 256> tileBounds{};
    std::array<bool, 256> tileHasBounds{};
    size_t totalInputVerts = 0;
    size_t totalInputTris = 0;

    for (auto& mat : materials)
    {
        dedupMaterialMesh(mat);
        totalInputVerts += mat.vertices.size();
        totalInputTris += mat.indices.size() / 3;
        float tMin[3] = {FLT_MAX, FLT_MAX, FLT_MAX};
        float tMax[3] = {-FLT_MAX, -FLT_MAX, -FLT_MAX};
        for (const auto& v : mat.vertices)
        {
            for (int k = 0; k < 3; ++k)
            {
                boundsMin[k] = std::min(boundsMin[k], v.pos[k]);
                boundsMax[k] = std::max(boundsMax[k], v.pos[k]);
                tMin[k] = std::min(tMin[k], v.pos[k]);
                tMax[k] = std::max(tMax[k], v.pos[k]);
            }
        }
        if (formatVersion == kClodVersion3 && !mat.vertices.empty())
        {
            ClodTileBounds& tb = tileBounds[mat.materialId];
            if (!tileHasBounds[mat.materialId])
            {
                for (int k = 0; k < 3; ++k)
                {
                    tb.boundsMin[k] = tMin[k];
                    tb.boundsMax[k] = tMax[k];
                }
                tb.pad0 = 0.0f;
                tb.pad1 = 0.0f;
                tileHasBounds[mat.materialId] = true;
            }
            else
            {
                for (int k = 0; k < 3; ++k)
                {
                    tb.boundsMin[k] = std::min(tb.boundsMin[k], tMin[k]);
                    tb.boundsMax[k] = std::max(tb.boundsMax[k], tMax[k]);
                }
            }
        }
    }

    if (totalInputTris == 0)
        throw std::runtime_error("Input mesh contains zero non-degenerate triangles");

    // Soul Fix 5B: apply 10% bounds padding BEFORE clodBuild so dilateBorders never clamps u16 positions.
    if (foliagePackMode)
    {
        for (int k = 0; k < 3; ++k)
        {
            float span = std::max(boundsMax[k] - boundsMin[k], 1e-3f);
            float pad = span * 0.10f;
            boundsMin[k] -= pad;
            boundsMax[k] += pad;
        }
    }

    // 2. Run clodBuild per material group
    clodConfig cfg = clodDefaultConfig(kMaxClusterTris);
    cfg.max_vertices = kMaxClusterVerts;
    cfg.max_triangles = kMaxClusterTris;
    cfg.min_triangles = kMaxClusterTris / 3;
    cfg.partition_size = partitionSize;
    cfg.partition_spatial = true;
    cfg.partition_sort = true;
    cfg.optimize_bounds = false; // preserve exact group-merged bounds for bitwise parent/child parity
    cfg.optimize_clusters = true;
    cfg.optimize_clusters_level = 1;
    if (foliagePackMode)
    {
        cfg.cluster_spatial = true;
        cfg.simplify_permissive = true;
        cfg.simplify_fallback_sloppy = true;
        cfg.simplify_dilate_borders = true;
        cfg.simplify_error_edge_limit = 1.0f;
        cfg.simplify_preserve_folds = true;
    }
    else if (kitPackMode)
    {
        cfg.cluster_spatial = true;
        cfg.simplify_permissive = true;
        cfg.simplify_fallback_sloppy = false;
        cfg.simplify_preserve_folds = true;
    }
    else if (vertexStride == 24u)
    {
        if (formatVersion == kClodVersion3)
        {
            cfg.cluster_spatial = true;
            cfg.simplify_preserve_folds = true;
        }
        cfg.simplify_fallback_sloppy = false;
        cfg.simplify_fallback_permissive = false;
    }
    else
    {
        cfg.simplify_fallback_sloppy = true;
    }

    std::vector<BuiltCluster> allClusters;
    uint32_t buildOrderCounter = 0;
    uint8_t maxLodLevel = 0;

    // Soul Fix 5B: non-const mat loop because simplify_dilate_borders mutates vertex positions in place.
    for (auto& mat : materials)
    {
        if (mat.indices.empty()) continue;

        clodConfig matCfg = cfg;
        float attrWeights[3] = {0.5f, 0.5f, 0.5f};
        if (formatVersion == kClodVersion3)
        {
            attrWeights[0] = 2.0f;
            attrWeights[1] = 2.0f;
            attrWeights[2] = 2.0f;
        }
        else if (kitPackMode && !mat.vertices.empty())
        {
            uint8_t kitSlot = mat.vertices[0].attr[0];
            // Hard-surface kit meshes need strong normal weighting so LOD1+ simplification
            // does not weld perpendicular side-edge normals onto front panes.
            attrWeights[0] = 2.0f;
            attrWeights[1] = 2.0f;
            attrWeights[2] = 2.0f;
            if (kitSlot == 11u) // window_glass: never collapse thin glass slabs across hard creases
            {
                matCfg.simplify_permissive = false;
                matCfg.simplify_fallback_permissive = false;
                matCfg.simplify_fallback_sloppy = false;
                attrWeights[0] = 4.0f;
                attrWeights[1] = 4.0f;
                attrWeights[2] = 4.0f;
            }
        }

        // BuildSimplifiedKitProxy emits unshared quad vertices, which turns 2-slot T-junctions
        // across adjacent bays into 4-wedge Kind_Locked corners under meshopt_SimplifyVertex_Protect.
        // Welding identical kit vertices restores 2-wedge Kind_Seam topology so high LODs converge.
        if (formatVersion == kClodVersion3 && !mat.vertices.empty())
        {
            auto fbits = [](float f) -> uint32_t {
                uint32_t u = 0;
                std::memcpy(&u, &f, 4);
                return u == 0x80000000u ? 0u : u;
            };
            std::vector<uint32_t> weldRemap(mat.vertices.size());
            std::vector<InputVertex> uniqueVerts;
            uniqueVerts.reserve(mat.vertices.size());
            std::unordered_map<uint64_t, std::vector<uint32_t>> buckets;
            buckets.reserve(mat.vertices.size());
            for (size_t i = 0; i < mat.vertices.size(); ++i)
            {
                const InputVertex& v = mat.vertices[i];
                if ((v.reserved & 0x8000u) == 0u)
                {
                    weldRemap[i] = static_cast<uint32_t>(uniqueVerts.size());
                    uniqueVerts.push_back(v);
                    continue;
                }
                uint64_t h = (static_cast<uint64_t>(fbits(v.pos[0])) * 73856093ULL) ^
                             (static_cast<uint64_t>(fbits(v.pos[1])) * 19349663ULL) ^
                             (static_cast<uint64_t>(fbits(v.pos[2])) * 83492791ULL) ^
                             (static_cast<uint64_t>(v.buildingId) * 2654435761ULL);
                auto& bucket = buckets[h];
                uint32_t found = UINT32_MAX;
                for (uint32_t cand : bucket)
                {
                    const InputVertex& c = uniqueVerts[cand];
                    if (fbits(c.pos[0]) == fbits(v.pos[0]) &&
                        fbits(c.pos[1]) == fbits(v.pos[1]) &&
                        fbits(c.pos[2]) == fbits(v.pos[2]) &&
                        fbits(c.normal[0]) == fbits(v.normal[0]) &&
                        fbits(c.normal[1]) == fbits(v.normal[1]) &&
                        fbits(c.normal[2]) == fbits(v.normal[2]) &&
                        c.buildingId == v.buildingId &&
                        c.packedRoofRgb555 == v.packedRoofRgb555 &&
                        c.reserved == v.reserved &&
                        c.attr[0] == v.attr[0] &&
                        c.attr[1] == v.attr[1] &&
                        c.attr[3] == v.attr[3])
                    {
                        found = cand;
                        break;
                    }
                }
                if (found == UINT32_MAX)
                {
                    found = static_cast<uint32_t>(uniqueVerts.size());
                    uniqueVerts.push_back(v);
                    bucket.push_back(found);
                }
                weldRemap[i] = found;
            }
            mat.vertices.swap(uniqueVerts);
            for (uint32_t& idx : mat.indices)
                idx = weldRemap[idx];
        }

        // In 24B mode, lock any vertex whose 3D position is shared across different (buildingId, zoneIndex)
        // (and in v3, across isKit, kitSlot, or awningChoice) so simplification never collapses across seams.
        std::vector<unsigned char> vertexLocks;
        if (vertexStride == 24u)
        {
            std::vector<unsigned int> posRemap(mat.vertices.size());
            meshopt_generatePositionRemap(
                posRemap.data(), &mat.vertices[0].pos[0], mat.vertices.size(), sizeof(InputVertex));

            std::vector<uint8_t> posCrossZone(mat.vertices.size(), 0);
            for (size_t i = 0; i < mat.vertices.size(); ++i)
            {
                unsigned int r = posRemap[i];
                if (r != i)
                {
                    bool cross =
                        (mat.vertices[i].buildingId != mat.vertices[r].buildingId) ||
                        (mat.vertices[i].attr[0] != mat.vertices[r].attr[0]);
                    if (!cross && formatVersion == kClodVersion3)
                    {
                        uint16_t isKitI = static_cast<uint16_t>(mat.vertices[i].reserved & 0x8000u);
                        uint16_t isKitR = static_cast<uint16_t>(mat.vertices[r].reserved & 0x8000u);
                        uint8_t kitSlotI = (isKitI != 0u) ? static_cast<uint8_t>(mat.vertices[i].attr[1] & 31u) : 0u;
                        uint8_t kitSlotR = (isKitR != 0u) ? static_cast<uint8_t>(mat.vertices[r].attr[1] & 31u) : 0u;
                        uint8_t awningI = (isKitI != 0u) ? static_cast<uint8_t>((mat.vertices[i].reserved >> 10) & 7u) : 0u;
                        uint8_t awningR = (isKitR != 0u) ? static_cast<uint8_t>((mat.vertices[r].reserved >> 10) & 7u) : 0u;
                        cross = (isKitI != isKitR) || (kitSlotI != kitSlotR) || (awningI != awningR);
                    }
                    if (cross)
                    {
                        posCrossZone[r] = 1;
                    }
                }
            }

            vertexLocks.assign(mat.vertices.size(), 0);
            const unsigned char seamFlag = (formatVersion == kClodVersion3)
                ? static_cast<unsigned char>(meshopt_SimplifyVertex_Protect)
                : static_cast<unsigned char>(meshopt_SimplifyVertex_Lock);
            for (size_t i = 0; i < mat.vertices.size(); ++i)
            {
                if (posCrossZone[posRemap[i]])
                    vertexLocks[i] = seamFlag;
            }
        }

        clodMesh mesh = {};
        mesh.indices = mat.indices.data();
        mesh.index_count = mat.indices.size();
        mesh.vertex_count = mat.vertices.size();
        mesh.vertex_positions = &mat.vertices[0].pos[0];
        mesh.vertex_positions_stride = sizeof(InputVertex);
        mesh.vertex_attributes = &mat.vertices[0].normal[0];
        mesh.vertex_attributes_stride = sizeof(InputVertex);
        mesh.vertex_lock = vertexLocks.empty() ? nullptr : vertexLocks.data();
        mesh.attribute_weights = attrWeights;
        mesh.attribute_count = 3;
        mesh.attribute_protect_mask = 0;

        std::vector<clodGroup> groups;
        unsigned int localVerts[kMaxClusterVerts];
        unsigned char localTris[kMaxClusterTris * 3];

        clodBuild(matCfg, mesh, [&](clodGroup group, const clodCluster* clusters, size_t clusterCount) -> int {
            int groupId = static_cast<int>(groups.size());

            // Normalize terminal group error (FLT_MAX -> +inf)
            bool isRootGroup = (group.simplified.error >= FLT_MAX * 0.5f) || !std::isfinite(group.simplified.error);
            if (isRootGroup)
                group.simplified.error = std::numeric_limits<float>::infinity();

            groups.push_back(group);

            uint8_t lod = static_cast<uint8_t>(std::min(group.depth, 255));
            if (lod > maxLodLevel) maxLodLevel = lod;

            for (size_t i = 0; i < clusterCount; ++i)
            {
                const clodCluster& cc = clusters[i];
                size_t triCount = cc.index_count / 3;
                if (triCount == 0 || triCount > kMaxClusterTris)
                    throw std::runtime_error("Cluster triangle count out of bounds: " + std::to_string(triCount));

                size_t uniqueVerts = clodLocalIndices(localVerts, localTris, cc.indices, cc.index_count);
                if (uniqueVerts == 0 || uniqueVerts > kMaxClusterVerts)
                    throw std::runtime_error("Cluster vertex count out of bounds: " + std::to_string(uniqueVerts));

                BuiltCluster bc;
                bc.buildOrder = buildOrderCounter++;
                std::memset(&bc.entry, 0, sizeof(bc.entry));

                if (cc.refined < 0)
                {
                    // LOD 0 leaf cluster: exact bounds, error = 0.0f
                    bc.entry.sphereCenter[0] = cc.bounds.center[0];
                    bc.entry.sphereCenter[1] = cc.bounds.center[1];
                    bc.entry.sphereCenter[2] = cc.bounds.center[2];
                    bc.entry.sphereRadius = cc.bounds.radius;
                    bc.entry.error = 0.0f;
                }
                else
                {
                    // LOD > 0 cluster: bitwise identical to refined group's (Sphere, Error)
                    const clodBounds& refB = groups[static_cast<size_t>(cc.refined)].simplified;
                    bc.entry.sphereCenter[0] = refB.center[0];
                    bc.entry.sphereCenter[1] = refB.center[1];
                    bc.entry.sphereCenter[2] = refB.center[2];
                    bc.entry.sphereRadius = refB.radius;
                    bc.entry.error = refB.error;
                }

                bc.entry.parentSphereCenter[0] = group.simplified.center[0];
                bc.entry.parentSphereCenter[1] = group.simplified.center[1];
                bc.entry.parentSphereCenter[2] = group.simplified.center[2];
                bc.entry.parentSphereRadius = group.simplified.radius;
                bc.entry.parentError = group.simplified.error;

                if (!std::isinf(bc.entry.parentError) && bc.entry.parentError < bc.entry.error)
                    bc.entry.parentError = bc.entry.error;

                bc.entry.vertexCount = static_cast<uint8_t>(uniqueVerts);
                bc.entry.triangleCount = static_cast<uint8_t>(triCount);
                bc.entry.lodLevel = lod;
                bc.entry.materialId = mat.materialId;

                if (vertexStride == 24u)
                {
                    const float* qMin = (formatVersion == kClodVersion3) ? tileBounds[mat.materialId].boundsMin : boundsMin;
                    const float* qMax = (formatVersion == kClodVersion3) ? tileBounds[mat.materialId].boundsMax : boundsMax;
                    bc.verts24.resize(uniqueVerts);
                    for (size_t vi = 0; vi < uniqueVerts; ++vi)
                    {
                        const InputVertex& iv = mat.vertices[localVerts[vi]];
                        ClodVertex24& ov = bc.verts24[vi];
                        ov.posQ[0] = quantizeAxisU16(iv.pos[0], qMin[0], qMax[0]);
                        ov.posQ[1] = quantizeAxisU16(iv.pos[1], qMin[1], qMax[1]);
                        ov.posQ[2] = quantizeAxisU16(iv.pos[2], qMin[2], qMax[2]);
                        encodeOctNormal(iv.normal, ov.octN);
                        ov.uvH[0] = meshopt_quantizeHalf(iv.uv[0]);
                        ov.uvH[1] = meshopt_quantizeHalf(iv.uv[1]);
                        ov.zoneIndex = iv.attr[0];
                        ov.palRaw = iv.attr[1];
                        ov.edgeWearAo = iv.attr[2];
                        ov.localSlot = iv.attr[3];
                        ov.buildingId = iv.buildingId;
                        ov.packedRoofRgb555 = iv.packedRoofRgb555;
                        ov.reserved = (formatVersion == kClodVersion3) ? iv.reserved : static_cast<uint16_t>(0u);
                    }
                }
                else
                {
                    bc.verts16.resize(uniqueVerts);
                    for (size_t vi = 0; vi < uniqueVerts; ++vi)
                    {
                        const InputVertex& iv = mat.vertices[localVerts[vi]];
                        ClodVertex16& ov = bc.verts16[vi];
                        ov.posQ[0] = quantizeAxisU16(iv.pos[0], boundsMin[0], boundsMax[0]);
                        ov.posQ[1] = quantizeAxisU16(iv.pos[1], boundsMin[1], boundsMax[1]);
                        ov.posQ[2] = quantizeAxisU16(iv.pos[2], boundsMin[2], boundsMax[2]);
                        encodeOctNormal(iv.normal, ov.octN);
                        ov.uvH[0] = meshopt_quantizeHalf(iv.uv[0]);
                        ov.uvH[1] = meshopt_quantizeHalf(iv.uv[1]);
                        std::memcpy(ov.attr, iv.attr, 4);
                    }
                }

                bc.tris.assign(localTris, localTris + triCount * 3);
                allClusters.push_back(std::move(bc));
            }

            return groupId;
        });
    }

    if (allClusters.empty())
        throw std::runtime_error("clodBuild produced zero clusters");

    // In --kit-pack mode, build 1 semantic <=32-tri/<=64-vert horizon proxy cluster per archetype
    // preserving exact per-slot kit_slot attributes and clean outward normals (zero sloppy scrambling).
    if (kitPackMode && kitStats)
    {
        struct ProxyQuadCand
        {
            uint8_t kitSlot;
            uint8_t axis; // 0:+Z, 1:-Z, 2:+X, 3:-X, 4:+Y, 5:-Y
            float uMin, uMax;
            float vMin, vMax;
            float wMin, wMax;
            double area;
            double aoWeighted;
            float score;
        };

        auto slotMergeEps = [](uint8_t slot) -> float {
            if (slot == 11u) return 0.16f; // merge multi-pane glass inside one window opening
            if (slot == 30u) return 0.04f; // keep left/right shutters distinct
            if (slot == 31u || slot == 8u || slot == 0u) return 0.25f; // unify wall/plinth
            return 0.08f;
        };

        auto slotImportance = [](uint8_t slot) -> float {
            switch (slot)
            {
                case 11u: return 2.8f; // window_glass (Fresnel sky reflection)
                case 30u: return 2.6f; // shutter_primary
                case 29u: return 2.2f; // awning_primary
                case 31u: return 1.5f; // wall_primary
                case 8u:  return 1.5f; // concrete_slab
                case 0u:  return 1.5f; // plinth_stone
                case 10u: return 1.4f; // stone_trim
                default:  return 0.85f;
            }
        };

        auto axisImportance = [](uint8_t axis) -> float {
            switch (axis)
            {
                case 0u: return 2.5f; // +Z front facade
                case 4u: return 1.2f; // +Y top / roof / cornice
                case 2u:
                case 3u: return 1.0f; // +X / -X sides
                case 5u: return 0.8f; // -Y soffit
                default: return 0.5f; // -Z back (shadow volume)
            }
        };

        const uint8_t horizonLod = std::max<uint8_t>(1u, maxLodLevel);
        for (const auto& st : *kitStats)
        {
            double slotArea[32] = {};
            double wallFrontZSum = 0.0;
            double wallFrontArea = 0.0;
            float wallFrontZMax = -FLT_MAX;

            // Pass 1: find dominant slot and front-wall reference Z plane
            for (const auto& mat : materials)
            {
                if (mat.materialId != static_cast<uint8_t>(st.archetypeIdx) || mat.indices.empty())
                    continue;
                uint8_t slot = mat.vertices[0].attr[0] < 32u ? mat.vertices[0].attr[0] : 31u;
                for (size_t ii = 0; ii + 2 < mat.indices.size(); ii += 3)
                {
                    const InputVertex& va = mat.vertices[mat.indices[ii + 0]];
                    const InputVertex& vb = mat.vertices[mat.indices[ii + 1]];
                    const InputVertex& vc = mat.vertices[mat.indices[ii + 2]];
                    float e1x = vb.pos[0] - va.pos[0], e1y = vb.pos[1] - va.pos[1], e1z = vb.pos[2] - va.pos[2];
                    float e2x = vc.pos[0] - va.pos[0], e2y = vc.pos[1] - va.pos[1], e2z = vc.pos[2] - va.pos[2];
                    float cx = e1y * e2z - e1z * e2y;
                    float cy = e1z * e2x - e1x * e2z;
                    float cz = e1x * e2y - e1y * e2x;
                    float clen = std::sqrt(cx * cx + cy * cy + cz * cz);
                    double area = 0.5 * static_cast<double>(clen);
                    slotArea[slot] += area;
                    if (clen > 1e-7f && (slot == 31u || slot == 8u || slot == 0u))
                    {
                        float nz = cz / clen;
                        if (nz >= 0.45f)
                        {
                            float triZ = (va.pos[2] + vb.pos[2] + vc.pos[2]) / 3.0f;
                            wallFrontZSum += static_cast<double>(triZ) * area;
                            wallFrontArea += area;
                            wallFrontZMax = std::max(wallFrontZMax, std::max(va.pos[2], std::max(vb.pos[2], vc.pos[2])));
                        }
                    }
                }
            }

            uint8_t dominantSlot = 31u;
            double bestArea = -1.0;
            for (uint8_t s = 0; s < 32u; ++s)
            {
                if (slotArea[s] > bestArea)
                {
                    bestArea = slotArea[s];
                    dominantSlot = s;
                }
            }
            bool hasWallFront = (wallFrontArea > 0.05);
            float wallFrontZ = hasWallFront ? static_cast<float>(wallFrontZSum / wallFrontArea) : 0.0f;
            float baseWallZ = std::max(wallFrontZ, 0.025f);

            // Pass 2: bucket triangles per (kitSlot, cardinalAxis) and merge spatially adjacent 2D boxes
            std::vector<ProxyQuadCand> allCands;
            std::vector<ProxyQuadCand> frontGlassRects;
            for (const auto& mat : materials)
            {
                if (mat.materialId != static_cast<uint8_t>(st.archetypeIdx) || mat.indices.empty())
                    continue;
                uint8_t slot = mat.vertices[0].attr[0] < 32u ? mat.vertices[0].attr[0] : 31u;
                std::vector<ProxyQuadCand> axisBuckets[6];

                for (size_t ii = 0; ii + 2 < mat.indices.size(); ii += 3)
                {
                    const InputVertex& va = mat.vertices[mat.indices[ii + 0]];
                    const InputVertex& vb = mat.vertices[mat.indices[ii + 1]];
                    const InputVertex& vc = mat.vertices[mat.indices[ii + 2]];
                    float e1x = vb.pos[0] - va.pos[0], e1y = vb.pos[1] - va.pos[1], e1z = vb.pos[2] - va.pos[2];
                    float e2x = vc.pos[0] - va.pos[0], e2y = vc.pos[1] - va.pos[1], e2z = vc.pos[2] - va.pos[2];
                    float cx = e1y * e2z - e1z * e2y;
                    float cy = e1z * e2x - e1x * e2z;
                    float cz = e1x * e2y - e1y * e2x;
                    float clen = std::sqrt(cx * cx + cy * cy + cz * cz);
                    if (clen <= 1e-7f) continue;
                    double area = 0.5 * static_cast<double>(clen);
                    float nx = cx / clen, ny = cy / clen, nz = cz / clen;
                    float ax = std::fabs(nx), ay = std::fabs(ny), az = std::fabs(nz);

                    uint8_t axis = 0u;
                    if (az >= ax && az >= ay) axis = (nz >= 0.0f) ? 0u : 1u;
                    else if (ax >= ay)        axis = (nx >= 0.0f) ? 2u : 3u;
                    else                      axis = (ny >= 0.0f) ? 4u : 5u;

                    auto projectUV = [&](const InputVertex& v, float& u, float& vv, float& w) {
                        if (axis <= 1u)      { u = v.pos[0]; vv = v.pos[1]; w = v.pos[2]; }
                        else if (axis <= 3u) { u = v.pos[2]; vv = v.pos[1]; w = v.pos[0]; }
                        else                 { u = v.pos[0]; vv = v.pos[2]; w = v.pos[1]; }
                    };

                    float ua, va2, wa, ub, vb2, wb, uc, vc2, wc;
                    projectUV(va, ua, va2, wa);
                    projectUV(vb, ub, vb2, wb);
                    projectUV(vc, uc, vc2, wc);

                    ProxyQuadCand q{};
                    q.kitSlot = slot;
                    q.axis = axis;
                    q.uMin = std::min(ua, std::min(ub, uc));
                    q.uMax = std::max(ua, std::max(ub, uc));
                    q.vMin = std::min(va2, std::min(vb2, vc2));
                    q.vMax = std::max(va2, std::max(vb2, vc2));
                    q.wMin = std::min(wa, std::min(wb, wc));
                    q.wMax = std::max(wa, std::max(wb, wc));
                    q.area = area;
                    double avgTriAo = (static_cast<double>(va.attr[1]) + vb.attr[1] + vc.attr[1]) / 3.0;
                    q.aoWeighted = avgTriAo * area;
                    axisBuckets[axis].push_back(q);
                }

                float eps = slotMergeEps(slot);
                for (uint8_t axis = 0u; axis < 6u; ++axis)
                {
                    auto& list = axisBuckets[axis];
                    if (list.empty()) continue;

                    // Iterative spatial AABB merge within (eps, depthEps=0.35m)
                    bool mergedAny = true;
                    while (mergedAny && list.size() > 1u)
                    {
                        mergedAny = false;
                        for (size_t i = 0; i < list.size(); ++i)
                        {
                            for (size_t j = i + 1; j < list.size(); )
                            {
                                bool overlapU = (list[i].uMin - eps <= list[j].uMax) && (list[j].uMin - eps <= list[i].uMax);
                                bool overlapV = (list[i].vMin - eps <= list[j].vMax) && (list[j].vMin - eps <= list[i].vMax);
                                bool overlapW = (list[i].wMin - 0.35f <= list[j].wMax) && (list[j].wMin - 0.35f <= list[i].wMax);
                                if (overlapU && overlapV && overlapW)
                                {
                                    list[i].uMin = std::min(list[i].uMin, list[j].uMin);
                                    list[i].uMax = std::max(list[i].uMax, list[j].uMax);
                                    list[i].vMin = std::min(list[i].vMin, list[j].vMin);
                                    list[i].vMax = std::max(list[i].vMax, list[j].vMax);
                                    list[i].wMin = std::min(list[i].wMin, list[j].wMin);
                                    list[i].wMax = std::max(list[i].wMax, list[j].wMax);
                                    list[i].area += list[j].area;
                                    list[i].aoWeighted += list[j].aoWeighted;
                                    list.erase(list.begin() + static_cast<ptrdiff_t>(j));
                                    mergedAny = true;
                                }
                                else
                                {
                                    ++j;
                                }
                            }
                        }
                    }

                    for (auto& q : list)
                    {
                        if ((q.uMax - q.uMin) < 0.03f || (q.vMax - q.vMin) < 0.03f || q.area < 0.015)
                            continue;
                        q.score = static_cast<float>(q.area) * slotImportance(q.kitSlot) * axisImportance(q.axis);
                        if (q.axis == 0u && q.kitSlot == 11u)
                            frontGlassRects.push_back(q);
                        allCands.push_back(q);
                    }
                }
            }

            // Never emit a solid merged AABB for hollow frame/trim slots (10, 18, 24, 20) if it overlaps a +Z slot 11 glass opening
            if (!frontGlassRects.empty())
            {
                allCands.erase(std::remove_if(allCands.begin(), allCands.end(), [&](const ProxyQuadCand& q) {
                    if (q.axis != 0u) return false;
                    if (q.kitSlot != 10u && q.kitSlot != 18u && q.kitSlot != 24u && q.kitSlot != 20u) return false;
                    for (const auto& g : frontGlassRects)
                    {
                        float iu = std::min(q.uMax, g.uMax) - std::max(q.uMin, g.uMin);
                        float iv = std::min(q.vMax, g.vMax) - std::max(q.vMin, g.vMin);
                        if (iu > 0.01f && iv > 0.01f)
                            return true;
                    }
                    return false;
                }), allCands.end());
            }

            auto candTier = [](const ProxyQuadCand& q) -> int {
                if (q.axis == 0u && q.kitSlot == 11u) return 0; // +Z window glass
                if (q.axis == 0u && q.kitSlot == 30u) return 1; // +Z shutters (never drop)
                if (q.axis == 0u && q.kitSlot == 29u) return 2; // +Z awnings (never drop)
                if (q.axis == 0u && (q.kitSlot == 31u || q.kitSlot == 8u || q.kitSlot == 0u)) return 3; // +Z base wall
                if (q.kitSlot == 30u || q.kitSlot == 29u) return 4; // non-+Z shutter/awning faces (e.g. +Y awning top)
                return 5;
            };

            std::sort(allCands.begin(), allCands.end(), [&](const ProxyQuadCand& a, const ProxyQuadCand& b) {
                int ta = candTier(a), tb = candTier(b);
                if (ta != tb) return ta < tb;
                if (a.score != b.score) return a.score > b.score;
                if (a.kitSlot != b.kitSlot) return a.kitSlot < b.kitSlot;
                if (a.axis != b.axis) return a.axis < b.axis;
                if (a.uMin != b.uMin) return a.uMin < b.uMin;
                return a.vMin < b.vMin;
            });

            std::vector<InputVertex> proxyVerts;
            std::vector<uint8_t> proxyTris;

            struct PlacedFrontQuad
            {
                float uMin, uMax, vMin, vMax, w;
                uint8_t slot;
            };
            std::vector<PlacedFrontQuad> placedFrontQuads;

            auto emitAxisQuad = [&](const ProxyQuadCand& q) {
                if (proxyVerts.size() + 4u > 64u || proxyTris.size() + 6u > 96u)
                    return;

                bool isPosAxis = (q.axis == 0u || q.axis == 2u || q.axis == 4u);
                float w = isPosAxis ? q.wMax : q.wMin;

                // Layer +Z facade features strictly proud of CityRcga (baseWallZ >= +0.025m) with
                // distinct monotonic per-slot Z layers and zero coplanar XY overlaps, keeping slot 11
                // glass strictly in front of walls, trims, and any glass-overlapping shutters.
                if (q.axis == 0u)
                {
                    bool mustStayBehindGlass = false;
                    if (hasWallFront || !frontGlassRects.empty())
                    {
                        switch (q.kitSlot)
                        {
                            case 0u:  w = baseWallZ + 0.000f; mustStayBehindGlass = true; break;
                            case 31u: w = baseWallZ + 0.004f; mustStayBehindGlass = true; break;
                            case 8u:  w = baseWallZ + 0.008f; mustStayBehindGlass = true; break;
                            case 18u: w = baseWallZ + 0.012f; mustStayBehindGlass = true; break;
                            case 24u: w = baseWallZ + 0.016f; mustStayBehindGlass = true; break;
                            case 20u: w = baseWallZ + 0.020f; mustStayBehindGlass = true; break;
                            case 10u: w = baseWallZ + 0.024f; mustStayBehindGlass = true; break;
                            case 11u: w = baseWallZ + 0.030f; break;
                            case 30u:
                            {
                                bool overlapsGlass = false;
                                for (const auto& g : frontGlassRects)
                                {
                                    float iu = std::min(q.uMax, g.uMax) - std::max(q.uMin, g.uMin);
                                    float iv = std::min(q.vMax, g.vMax) - std::max(q.vMin, g.vMin);
                                    if (iu > 0.01f && iv > 0.01f)
                                    {
                                        overlapsGlass = true;
                                        break;
                                    }
                                }
                                w = overlapsGlass ? (baseWallZ + 0.026f) : (baseWallZ + 0.035f);
                                mustStayBehindGlass = overlapsGlass;
                                break;
                            }
                            case 29u: w = std::max(q.wMax, baseWallZ + 0.041f); break;
                            default:  w = baseWallZ + 0.022f; mustStayBehindGlass = true; break;
                        }
                    }

                    float glassCeiling = FLT_MAX;
                    if (mustStayBehindGlass)
                    {
                        for (const auto& p : placedFrontQuads)
                        {
                            if (p.slot != 11u) continue;
                            float iu = std::min(q.uMax, p.uMax) - std::max(q.uMin, p.uMin);
                            float iv = std::min(q.vMax, p.vMax) - std::max(q.vMin, p.vMin);
                            if (iu > 0.005f && iv > 0.005f)
                                glassCeiling = std::min(glassCeiling, p.w - 0.0025f);
                        }
                    }

                    auto collidesInZ = [&](float candW) -> bool {
                        if (mustStayBehindGlass && candW > glassCeiling)
                            return true;
                        for (const auto& p : placedFrontQuads)
                        {
                            float iu = std::min(q.uMax, p.uMax) - std::max(q.uMin, p.uMin);
                            float iv = std::min(q.vMax, p.vMax) - std::max(q.vMin, p.vMin);
                            if (iu > 0.005f && iv > 0.005f && std::fabs(candW - p.w) < 0.0020f)
                                return true;
                        }
                        return false;
                    };

                    if (collidesInZ(w))
                    {
                        bool placed = false;
                        float baseW = w;
                        for (int step = 1; step <= 32; ++step)
                        {
                            float up = baseW + 0.0020f * static_cast<float>(step);
                            if (!collidesInZ(up))
                            {
                                w = up;
                                placed = true;
                                break;
                            }
                        }
                        if (!placed)
                        {
                            for (int step = 1; step <= 32; ++step)
                            {
                                float dn = baseW - 0.0020f * static_cast<float>(step);
                                if (dn >= baseWallZ && !collidesInZ(dn))
                                {
                                    w = dn;
                                    placed = true;
                                    break;
                                }
                            }
                        }
                    }
                    placedFrontQuads.push_back({q.uMin, q.uMax, q.vMin, q.vMax, w, q.kitSlot});
                }

                uint8_t aoByte = static_cast<uint8_t>(std::clamp(
                    static_cast<int>(std::lround(q.aoWeighted / std::max(q.area, 1e-6))), 64, 255));

                float nx = 0.0f, ny = 0.0f, nz = 0.0f;
                float p[4][3];
                float u0 = q.uMin, u1 = q.uMax, v0 = q.vMin, v1 = q.vMax;
                switch (q.axis)
                {
                    case 0u: // +Z
                        nz = 1.0f;
                        p[0][0]=u0; p[0][1]=v0; p[0][2]=w;
                        p[1][0]=u1; p[1][1]=v0; p[1][2]=w;
                        p[2][0]=u1; p[2][1]=v1; p[2][2]=w;
                        p[3][0]=u0; p[3][1]=v1; p[3][2]=w;
                        break;
                    case 1u: // -Z
                        nz = -1.0f;
                        p[0][0]=u1; p[0][1]=v0; p[0][2]=w;
                        p[1][0]=u0; p[1][1]=v0; p[1][2]=w;
                        p[2][0]=u0; p[2][1]=v1; p[2][2]=w;
                        p[3][0]=u1; p[3][1]=v1; p[3][2]=w;
                        break;
                    case 2u: // +X (u=z, v=y)
                        nx = 1.0f;
                        p[0][0]=w; p[0][1]=v0; p[0][2]=u1;
                        p[1][0]=w; p[1][1]=v0; p[1][2]=u0;
                        p[2][0]=w; p[2][1]=v1; p[2][2]=u0;
                        p[3][0]=w; p[3][1]=v1; p[3][2]=u1;
                        break;
                    case 3u: // -X (u=z, v=y)
                        nx = -1.0f;
                        p[0][0]=w; p[0][1]=v0; p[0][2]=u0;
                        p[1][0]=w; p[1][1]=v0; p[1][2]=u1;
                        p[2][0]=w; p[2][1]=v1; p[2][2]=u1;
                        p[3][0]=w; p[3][1]=v1; p[3][2]=u0;
                        break;
                    case 4u: // +Y (u=x, v=z)
                        ny = 1.0f;
                        p[0][0]=u0; p[0][1]=w; p[0][2]=v1;
                        p[1][0]=u1; p[1][1]=w; p[1][2]=v1;
                        p[2][0]=u1; p[2][1]=w; p[2][2]=v0;
                        p[3][0]=u0; p[3][1]=w; p[3][2]=v0;
                        break;
                    default: // 5u: -Y (u=x, v=z)
                        ny = -1.0f;
                        p[0][0]=u0; p[0][1]=w; p[0][2]=v0;
                        p[1][0]=u1; p[1][1]=w; p[1][2]=v0;
                        p[2][0]=u1; p[2][1]=w; p[2][2]=v1;
                        p[3][0]=u0; p[3][1]=w; p[3][2]=v1;
                        break;
                }

                float uv[4][2] = {{u0, v0}, {u1, v0}, {u1, v1}, {u0, v1}};
                uint8_t base = static_cast<uint8_t>(proxyVerts.size());
                for (int k = 0; k < 4; ++k)
                {
                    InputVertex iv{};
                    iv.pos[0] = p[k][0]; iv.pos[1] = p[k][1]; iv.pos[2] = p[k][2];
                    iv.normal[0] = nx; iv.normal[1] = ny; iv.normal[2] = nz;
                    iv.uv[0] = uv[k][0]; iv.uv[1] = uv[k][1];
                    iv.attr[0] = q.kitSlot;
                    iv.attr[1] = aoByte;
                    iv.attr[2] = 0u;
                    iv.attr[3] = 0u;
                    proxyVerts.push_back(iv);
                }
                proxyTris.push_back(base + 0); proxyTris.push_back(base + 1); proxyTris.push_back(base + 2);
                proxyTris.push_back(base + 0); proxyTris.push_back(base + 2); proxyTris.push_back(base + 3);
            };

            const size_t maxQuads = 16u;
            for (size_t qi = 0; qi < allCands.size() && qi < maxQuads; ++qi)
            {
                emitAxisQuad(allCands[qi]);
            }

            if (proxyVerts.empty() || proxyTris.empty())
            {
                // Fallback: 12-triangle, 24-vertex AABB box with dominant kit_slot and outward CCW normals
                proxyVerts.clear();
                proxyTris.clear();
                float x0 = st.boundsMin[0], y0 = st.boundsMin[1], z0 = st.boundsMin[2];
                float x1 = std::max(st.boundsMax[0], x0 + 0.02f);
                float y1 = std::max(st.boundsMax[1], y0 + 0.02f);
                float z1 = std::max(st.boundsMax[2], z0 + 0.02f);

                auto addQuad = [&](float ax, float ay, float az,
                                   float bx, float by, float bz,
                                   float cx, float cy, float cz,
                                   float dx, float dy, float dz,
                                   float nx, float ny, float nz) {
                    uint8_t base = static_cast<uint8_t>(proxyVerts.size());
                    auto pushV = [&](float px, float py, float pz, float u, float v) {
                        InputVertex iv{};
                        iv.pos[0] = px; iv.pos[1] = py; iv.pos[2] = pz;
                        iv.normal[0] = nx; iv.normal[1] = ny; iv.normal[2] = nz;
                        iv.uv[0] = u; iv.uv[1] = v;
                        iv.attr[0] = dominantSlot;
                        iv.attr[1] = 220u;
                        iv.attr[2] = 0u;
                        iv.attr[3] = 0u;
                        proxyVerts.push_back(iv);
                    };
                    pushV(ax, ay, az, 0.0f, 0.0f);
                    pushV(bx, by, bz, 1.0f, 0.0f);
                    pushV(cx, cy, cz, 1.0f, 1.0f);
                    pushV(dx, dy, dz, 0.0f, 1.0f);
                    proxyTris.push_back(base + 0); proxyTris.push_back(base + 1); proxyTris.push_back(base + 2);
                    proxyTris.push_back(base + 0); proxyTris.push_back(base + 2); proxyTris.push_back(base + 3);
                };
                // +Z, -Z, +X, -X, +Y, -Y (CCW outward)
                addQuad(x0,y0,z1, x1,y0,z1, x1,y1,z1, x0,y1,z1,  0, 0, 1);
                addQuad(x1,y0,z0, x0,y0,z0, x0,y1,z0, x1,y1,z0,  0, 0,-1);
                addQuad(x1,y0,z1, x1,y0,z0, x1,y1,z0, x1,y1,z1,  1, 0, 0);
                addQuad(x0,y0,z0, x0,y0,z1, x0,y1,z1, x0,y1,z0, -1, 0, 0);
                addQuad(x0,y1,z1, x1,y1,z1, x1,y1,z0, x0,y1,z0,  0, 1, 0);
                addQuad(x0,y0,z0, x1,y0,z0, x1,y0,z1, x0,y0,z1,  0,-1, 0);
            }

            BuiltCluster hc;
            hc.buildOrder = buildOrderCounter++;
            hc.isHorizonProxy = true;
            std::memset(&hc.entry, 0, sizeof(hc.entry));
            hc.entry.sphereCenter[0] = st.canonCenter[0];
            hc.entry.sphereCenter[1] = st.canonCenter[1];
            hc.entry.sphereCenter[2] = st.canonCenter[2];
            hc.entry.sphereRadius = st.canonRadius;
            hc.entry.parentSphereCenter[0] = st.canonCenter[0];
            hc.entry.parentSphereCenter[1] = st.canonCenter[1];
            hc.entry.parentSphereCenter[2] = st.canonCenter[2];
            hc.entry.parentSphereRadius = st.canonRadius;
            hc.entry.error = 0.0f;
            hc.entry.parentError = std::numeric_limits<float>::infinity();
            hc.entry.vertexCount = static_cast<uint8_t>(proxyVerts.size());
            hc.entry.triangleCount = static_cast<uint8_t>(proxyTris.size() / 3u);
            hc.entry.lodLevel = horizonLod;
            hc.entry.materialId = static_cast<uint8_t>(st.archetypeIdx);

            hc.verts16.resize(proxyVerts.size());
            for (size_t vi = 0; vi < proxyVerts.size(); ++vi)
            {
                const InputVertex& iv = proxyVerts[vi];
                ClodVertex16& ov = hc.verts16[vi];
                ov.posQ[0] = quantizeAxisU16(iv.pos[0], boundsMin[0], boundsMax[0]);
                ov.posQ[1] = quantizeAxisU16(iv.pos[1], boundsMin[1], boundsMax[1]);
                ov.posQ[2] = quantizeAxisU16(iv.pos[2], boundsMin[2], boundsMax[2]);
                encodeOctNormal(iv.normal, ov.octN);
                ov.uvH[0] = meshopt_quantizeHalf(iv.uv[0]);
                ov.uvH[1] = meshopt_quantizeHalf(iv.uv[1]);
                std::memcpy(ov.attr, iv.attr, 4);
            }
            hc.tris = std::move(proxyTris);
            allClusters.push_back(std::move(hc));
        }
    }

    // Hard post-bake assertion for 24B mode: zero attribute bleed across any triangle in any cluster/LOD
    if (vertexStride == 24u)
    {
        auto checkOctNormalFiniteUnit = [](const int8_t octN[2]) -> bool {
            float ox = std::clamp(static_cast<float>(octN[0]) / 127.0f, -1.0f, 1.0f);
            float oy = std::clamp(static_cast<float>(octN[1]) / 127.0f, -1.0f, 1.0f);
            float nz = 1.0f - std::fabs(ox) - std::fabs(oy);
            if (nz < 0.0f)
            {
                float oldOx = ox;
                ox = (1.0f - std::fabs(oy)) * (oldOx >= 0.0f ? 1.0f : -1.0f);
                oy = (1.0f - std::fabs(oldOx)) * (oy >= 0.0f ? 1.0f : -1.0f);
            }
            float len = std::sqrt(ox * ox + oy * oy + nz * nz);
            return std::isfinite(len) && len > 1e-4f;
        };

        for (size_t ci = 0; ci < allClusters.size(); ++ci)
        {
            const BuiltCluster& bc = allClusters[ci];
            for (size_t ti = 0; ti + 2 < bc.tris.size(); ti += 3)
            {
                uint8_t ia = bc.tris[ti + 0];
                uint8_t ib = bc.tris[ti + 1];
                uint8_t ic = bc.tris[ti + 2];
                if (ia >= bc.verts24.size() || ib >= bc.verts24.size() || ic >= bc.verts24.size())
                    throw std::runtime_error("Post-bake assertion failed: local triangle index out of bounds");
                const ClodVertex24& va = bc.verts24[ia];
                const ClodVertex24& vb = bc.verts24[ib];
                const ClodVertex24& vc = bc.verts24[ic];
                if (va.buildingId != vb.buildingId || va.buildingId != vc.buildingId ||
                    va.zoneIndex != vb.zoneIndex || va.zoneIndex != vc.zoneIndex)
                {
                    throw std::runtime_error(
                        "Post-bake attribute bleed assertion failed at cluster " + std::to_string(ci) +
                        " LOD " + std::to_string(bc.entry.lodLevel) +
                        ": bids=(" + std::to_string(va.buildingId) + "," + std::to_string(vb.buildingId) + "," + std::to_string(vc.buildingId) +
                        ") zones=(" + std::to_string(va.zoneIndex) + "," + std::to_string(vb.zoneIndex) + "," + std::to_string(vc.zoneIndex) + ")");
                }
                if (formatVersion == kClodVersion3)
                {
                    uint16_t kitA = static_cast<uint16_t>(va.reserved & 0x8000u);
                    uint16_t kitB = static_cast<uint16_t>(vb.reserved & 0x8000u);
                    uint16_t kitC = static_cast<uint16_t>(vc.reserved & 0x8000u);
                    if (kitA != kitB || kitA != kitC)
                    {
                        throw std::runtime_error(
                            "Post-bake v3 isKit bleed assertion failed at cluster " + std::to_string(ci) +
                            " LOD " + std::to_string(bc.entry.lodLevel));
                    }
                    bool glassA = (kitA != 0u) && ((va.palRaw & 31u) == 11u);
                    bool glassB = (kitB != 0u) && ((vb.palRaw & 31u) == 11u);
                    bool glassC = (kitC != 0u) && ((vc.palRaw & 31u) == 11u);
                    if (glassA != glassB || glassA != glassC)
                    {
                        throw std::runtime_error(
                            "Post-bake v3 glass slot bleed assertion failed at cluster " + std::to_string(ci) +
                            " LOD " + std::to_string(bc.entry.lodLevel));
                    }
                    if (glassA)
                    {
                        if (!checkOctNormalFiniteUnit(va.octN) ||
                            !checkOctNormalFiniteUnit(vb.octN) ||
                            !checkOctNormalFiniteUnit(vc.octN))
                        {
                            throw std::runtime_error(
                                "Post-bake v3 non-finite glass normal at cluster " + std::to_string(ci));
                        }
                    }
                }
            }
        }
    }

    // 3. Partition into root clusters (ParentError == +inf) and non-root clusters, sort deterministically
    std::vector<size_t> rootIdx;
    std::vector<size_t> nonRootIdx;
    for (size_t i = 0; i < allClusters.size(); ++i)
    {
        if (std::isinf(allClusters[i].entry.parentError) && allClusters[i].entry.parentError > 0.0f)
            rootIdx.push_back(i);
        else
            nonRootIdx.push_back(i);
    }

    if (rootIdx.empty())
        throw std::runtime_error("clodBuild produced zero root clusters");

    auto detCmp = [&](size_t ia, size_t ib) -> bool {
        const BuiltCluster& a = allClusters[ia];
        const BuiltCluster& b = allClusters[ib];
        // Soul Fix 5A: in --foliage-pack mode, archetypeIdx (= materialId / 2) is primary sort key
        // so each species occupies a contiguous root slice [rootOffset, rootCount) and non-root slice [clusterOffset, clusterCount).
        if (foliagePackMode)
        {
            uint8_t archA = static_cast<uint8_t>(a.entry.materialId / 2u);
            uint8_t archB = static_cast<uint8_t>(b.entry.materialId / 2u);
            if (archA != archB) return archA < archB;
        }
        else if (kitPackMode)
        {
            if (a.entry.materialId != b.entry.materialId) return a.entry.materialId < b.entry.materialId;
            if (a.isHorizonProxy != b.isHorizonProxy) return !a.isHorizonProxy;
        }
        if (a.entry.lodLevel != b.entry.lodLevel) return a.entry.lodLevel > b.entry.lodLevel;
        if (a.entry.materialId != b.entry.materialId) return a.entry.materialId < b.entry.materialId;
        bool aInf = std::isinf(a.entry.parentError);
        bool bInf = std::isinf(b.entry.parentError);
        if (aInf != bInf) return aInf;
        if (!aInf && a.entry.parentError != b.entry.parentError) return a.entry.parentError > b.entry.parentError;
        if (a.entry.sphereCenter[0] != b.entry.sphereCenter[0]) return floatLessDet(a.entry.sphereCenter[0], b.entry.sphereCenter[0]);
        if (a.entry.sphereCenter[1] != b.entry.sphereCenter[1]) return floatLessDet(a.entry.sphereCenter[1], b.entry.sphereCenter[1]);
        if (a.entry.sphereCenter[2] != b.entry.sphereCenter[2]) return floatLessDet(a.entry.sphereCenter[2], b.entry.sphereCenter[2]);
        if (a.entry.vertexCount != b.entry.vertexCount) return a.entry.vertexCount < b.entry.vertexCount;
        if (a.entry.triangleCount != b.entry.triangleCount) return a.entry.triangleCount < b.entry.triangleCount;
        return a.buildOrder < b.buildOrder;
    };

    std::sort(rootIdx.begin(), rootIdx.end(), detCmp);
    std::sort(nonRootIdx.begin(), nonRootIdx.end(), detCmp);

    // 4. Pack clusters into <= 65,536B pages (roots first in pinned pages [0..pinnedPageCount-1])
    struct BuiltPage
    {
        ClodPageEntry entry;
        std::vector<uint8_t> rawBytes;
        std::vector<uint8_t> diskBytes;
    };

    std::vector<BuiltPage> pages;
    std::vector<ClodClusterEntry> orderedClusters;
    orderedClusters.reserve(allClusters.size());

    auto packBucket = [&](const std::vector<size_t>& bucket, bool isPinned) {
        if (bucket.empty()) return;

        BuiltPage cur{};
        cur.entry.firstClusterIndex = static_cast<uint32_t>(orderedClusters.size());
        cur.entry.flags = isPinned ? kPageFlagPinnedRoot : 0u;
        cur.rawBytes.reserve(kPageMaxBytes);

        auto flushPage = [&]() {
            if (cur.entry.clusterCount == 0) return;
            cur.entry.uncompressedBytes = static_cast<uint32_t>(cur.rawBytes.size());
            cur.entry.uncompressedCrc32 = static_cast<uint32_t>(
                crc32(crc32(0L, Z_NULL, 0), cur.rawBytes.data(), static_cast<uInt>(cur.rawBytes.size())));

            uLongf bound = compressBound(static_cast<uLong>(cur.rawBytes.size()));
            std::vector<uint8_t> comp(bound);
            int rc = compress2(comp.data(), &bound, cur.rawBytes.data(),
                               static_cast<uLong>(cur.rawBytes.size()), Z_BEST_COMPRESSION);
            if (rc == Z_OK && bound < cur.rawBytes.size())
            {
                comp.resize(bound);
                cur.diskBytes = std::move(comp);
                cur.entry.compressedBytes = static_cast<uint32_t>(cur.diskBytes.size());
                cur.entry.flags |= kPageFlagCompressed;
            }
            else
            {
                cur.diskBytes = cur.rawBytes;
                cur.entry.compressedBytes = cur.entry.uncompressedBytes;
            }
            pages.push_back(std::move(cur));
            cur = BuiltPage{};
            cur.entry.firstClusterIndex = static_cast<uint32_t>(orderedClusters.size());
            cur.entry.flags = isPinned ? kPageFlagPinnedRoot : 0u;
            cur.rawBytes.reserve(kPageMaxBytes);
        };

        for (size_t idx : bucket)
        {
            const BuiltCluster& bc = allClusters[idx];
            size_t vertBytes = (vertexStride == 24u)
                ? (bc.verts24.size() * sizeof(ClodVertex24))
                : (bc.verts16.size() * sizeof(ClodVertex16));
            const void* vertPtr = (vertexStride == 24u)
                ? static_cast<const void*>(bc.verts24.data())
                : static_cast<const void*>(bc.verts16.data());
            size_t triBytes = bc.tris.size();
            size_t paddedBytes = (vertBytes + triBytes + 15u) & ~size_t(15u);

            if (cur.rawBytes.size() + paddedBytes > kPageMaxBytes || cur.entry.clusterCount == 65535u)
            {
                flushPage();
            }

            if (pages.size() >= 65535u)
                throw std::runtime_error("Exceeded maximum u16 PageId (65535 pages)");

            ClodClusterEntry ce = bc.entry;
            ce.pageId = static_cast<uint16_t>(pages.size());
            ce.pageDataOffset = static_cast<uint16_t>(cur.rawBytes.size());

            size_t oldSz = cur.rawBytes.size();
            cur.rawBytes.resize(oldSz + paddedBytes, 0);
            std::memcpy(cur.rawBytes.data() + oldSz, vertPtr, vertBytes);
            std::memcpy(cur.rawBytes.data() + oldSz + vertBytes, bc.tris.data(), triBytes);

            if (ce.lodLevel > cur.entry.maxLodInPage)
                cur.entry.maxLodInPage = ce.lodLevel;
            cur.entry.clusterCount++;
            orderedClusters.push_back(ce);
        }

        flushPage();
    };

    packBucket(rootIdx, true);
    uint32_t pinnedPageCount = static_cast<uint32_t>(pages.size());
    packBucket(nonRootIdx, false);

    // 5. Assign sequential file offsets
    uint64_t tileBoundsBytes = (formatVersion == kClodVersion3)
        ? (static_cast<uint64_t>(tileBounds.size()) * sizeof(ClodTileBounds))
        : 0ULL;
    uint64_t dataOffset = sizeof(ClodHeader)
        + static_cast<uint64_t>(pages.size()) * sizeof(ClodPageEntry)
        + static_cast<uint64_t>(orderedClusters.size()) * sizeof(ClodClusterEntry)
        + tileBoundsBytes;

    uint32_t headerFlags = baseFlags;
    uint64_t totalPinnedBytes = 0;
    uint64_t totalDiskPageBytes = 0;
    for (size_t pi = 0; pi < pages.size(); ++pi)
    {
        pages[pi].entry.fileOffset = dataOffset;
        dataOffset += pages[pi].diskBytes.size();
        totalDiskPageBytes += pages[pi].diskBytes.size();
        if (pi < pinnedPageCount)
            totalPinnedBytes += pages[pi].entry.uncompressedBytes;
        if (pages[pi].entry.flags & kPageFlagCompressed)
            headerFlags |= kClodFlagZlibPages;
    }

    ClodHeader hdr{};
    hdr.magic = kClodMagic;
    hdr.version = formatVersion;
    hdr.flags = headerFlags;
    hdr.clusterCount = static_cast<uint32_t>(orderedClusters.size());
    hdr.pageCount = static_cast<uint32_t>(pages.size());
    hdr.pinnedPageCount = pinnedPageCount;
    hdr.pageMaxBytes = kPageMaxBytes;
    hdr.maxClusterVerts = kMaxClusterVerts;
    hdr.maxClusterTris = kMaxClusterTris;
    std::memcpy(hdr.boundsMin, boundsMin, sizeof(boundsMin));
    std::memcpy(hdr.boundsMax, boundsMax, sizeof(boundsMax));
    hdr.rootClusterCount = static_cast<uint32_t>(rootIdx.size());
    hdr.maxLodLevel = maxLodLevel;
    hdr.vertexStride = (formatVersion == kClodVersion) ? 0u : vertexStride;
    hdr.materialCount = (formatVersion == kClodVersion3)
        ? static_cast<uint16_t>(tileBounds.size())
        : static_cast<uint16_t>(materials.size());

    // 6. Write binary file
    std::ofstream out(outPath, std::ios::binary | std::ios::trunc);
    if (!out)
        throw std::runtime_error("Failed to open output file for writing: " + outPath);

    out.write(reinterpret_cast<const char*>(&hdr), sizeof(hdr));
    for (const auto& pg : pages)
        out.write(reinterpret_cast<const char*>(&pg.entry), sizeof(pg.entry));
    out.write(reinterpret_cast<const char*>(orderedClusters.data()),
              static_cast<std::streamsize>(orderedClusters.size() * sizeof(ClodClusterEntry)));
    if (formatVersion == kClodVersion3)
    {
        out.write(reinterpret_cast<const char*>(tileBounds.data()),
                  static_cast<std::streamsize>(tileBounds.size() * sizeof(ClodTileBounds)));
    }
    for (const auto& pg : pages)
        out.write(reinterpret_cast<const char*>(pg.diskBytes.data()),
                  static_cast<std::streamsize>(pg.diskBytes.size()));

    if (!out)
        throw std::runtime_error("Write error while writing: " + outPath);

    if (foliagePackMode && speciesStats && !metaOutPath.empty())
    {
        std::map<uint32_t, size_t> archToStatIdx;
        for (size_t i = 0; i < speciesStats->size(); ++i)
        {
            auto& st = (*speciesStats)[i];
            st.rootOffset = 0;
            st.rootCount = 0;
            st.clusterOffset = 0;
            st.clusterCount = 0;
            st.maxRootError = 0.0f;
            archToStatIdx[st.archetypeIdx] = i;
        }

        uint32_t rootEnd = hdr.rootClusterCount;
        for (uint32_t ci = 0; ci < rootEnd; ++ci)
        {
            const ClodClusterEntry& ce = orderedClusters[ci];
            uint32_t arch = static_cast<uint32_t>(ce.materialId / 2u);
            auto it = archToStatIdx.find(arch);
            if (it == archToStatIdx.end()) continue;
            auto& st = (*speciesStats)[it->second];
            if (st.rootCount == 0) st.rootOffset = ci;
            else if (ci != st.rootOffset + st.rootCount)
                throw std::runtime_error("Foliage root slice is not contiguous for archetype " + std::to_string(arch));
            st.rootCount++;
            if (std::isfinite(ce.error) && ce.error > st.maxRootError)
                st.maxRootError = ce.error;
        }
        for (uint32_t ci = rootEnd; ci < hdr.clusterCount; ++ci)
        {
            const ClodClusterEntry& ce = orderedClusters[ci];
            uint32_t arch = static_cast<uint32_t>(ce.materialId / 2u);
            auto it = archToStatIdx.find(arch);
            if (it == archToStatIdx.end()) continue;
            auto& st = (*speciesStats)[it->second];
            if (st.clusterCount == 0) st.clusterOffset = ci;
            else if (ci != st.clusterOffset + st.clusterCount)
                throw std::runtime_error("Foliage non-root slice is not contiguous for archetype " + std::to_string(arch));
            st.clusterCount++;
        }

        std::ofstream mout(metaOutPath, std::ios::trunc);
        if (!mout)
            throw std::runtime_error("Failed to open meta-out file for writing: " + metaOutPath);
        mout << "{\n  \"species\": [\n";
        for (size_t i = 0; i < speciesStats->size(); ++i)
        {
            const auto& st = (*speciesStats)[i];
            mout << "    {\n"
                 << "      \"archetypeIdx\": " << st.archetypeIdx << ",\n"
                 << "      \"name\": \"" << st.name << "\",\n"
                 << "      \"lod0Tris\": " << st.lod0Tris << ",\n"
                 << "      \"rootOffset\": " << st.rootOffset << ",\n"
                 << "      \"rootCount\": " << st.rootCount << ",\n"
                 << "      \"clusterOffset\": " << st.clusterOffset << ",\n"
                 << "      \"clusterCount\": " << st.clusterCount << ",\n"
                 << "      \"canonCenterY\": " << st.canonCenterY << ",\n"
                 << "      \"canonRadius\": " << st.canonRadius << ",\n"
                 << "      \"maxRootError\": " << st.maxRootError << "\n"
                 << "    }" << (i + 1 < speciesStats->size() ? "," : "") << "\n";
        }
        mout << "  ]\n}\n";
        if (!mout)
            throw std::runtime_error("Write error while writing: " + metaOutPath);
    }

    if (kitPackMode && kitStats && !metaOutPath.empty())
    {
        std::map<uint32_t, size_t> archToStatIdx;
        for (size_t i = 0; i < kitStats->size(); ++i)
        {
            auto& st = (*kitStats)[i];
            st.rootOffset = 0;
            st.rootCount = 0;
            st.clusterOffset = 0;
            st.clusterCount = 0;
            st.horizonClusterIdx = 0;
            st.horizonTriCount = 0;
            st.maxRootError = 0.0f;
            archToStatIdx[st.archetypeIdx] = i;
        }

        uint32_t rootEnd = hdr.rootClusterCount;
        for (uint32_t ci = 0; ci < rootEnd; ++ci)
        {
            const ClodClusterEntry& ce = orderedClusters[ci];
            uint32_t arch = static_cast<uint32_t>(ce.materialId);
            auto it = archToStatIdx.find(arch);
            if (it == archToStatIdx.end())
                throw std::runtime_error("Kit root cluster references unknown archetype " + std::to_string(arch));
            auto& st = (*kitStats)[it->second];
            if (st.rootCount == 0) st.rootOffset = ci;
            else if (ci != st.rootOffset + st.rootCount)
                throw std::runtime_error("Kit root slice is not contiguous for archetype " + std::to_string(arch));
            st.rootCount++;
            if (allClusters[rootIdx[ci]].isHorizonProxy)
            {
                st.horizonClusterIdx = ci;
                st.horizonTriCount = ce.triangleCount;
            }
            else if (std::isfinite(ce.error) && ce.error > st.maxRootError)
            {
                st.maxRootError = ce.error;
            }
        }
        for (uint32_t ci = rootEnd; ci < hdr.clusterCount; ++ci)
        {
            const ClodClusterEntry& ce = orderedClusters[ci];
            uint32_t arch = static_cast<uint32_t>(ce.materialId);
            auto it = archToStatIdx.find(arch);
            if (it == archToStatIdx.end())
                throw std::runtime_error("Kit non-root cluster references unknown archetype " + std::to_string(arch));
            auto& st = (*kitStats)[it->second];
            if (st.clusterCount == 0) st.clusterOffset = ci;
            else if (ci != st.clusterOffset + st.clusterCount)
                throw std::runtime_error("Kit non-root slice is not contiguous for archetype " + std::to_string(arch));
            st.clusterCount++;
        }

        for (const auto& st : *kitStats)
        {
            if (st.rootCount == 0)
                throw std::runtime_error("Kit archetype has zero root clusters: " + std::to_string(st.archetypeIdx));
        }

        std::ofstream mout(metaOutPath, std::ios::trunc);
        if (!mout)
            throw std::runtime_error("Failed to open meta-out file for writing: " + metaOutPath);
        mout << std::setprecision(7);
        mout << "{\n  \"archetypes\": [\n";
        for (size_t i = 0; i < kitStats->size(); ++i)
        {
            const auto& st = (*kitStats)[i];
            mout << "    {\n"
                 << "      \"archetypeIdx\": " << st.archetypeIdx << ",\n"
                 << "      \"name\": \"" << jsonEscape(st.name) << "\",\n"
                 << "      \"relativeGlbPath\": \"" << jsonEscape(st.relativeGlbPath) << "\",\n"
                 << "      \"lod0Tris\": " << st.lod0Tris << ",\n"
                 << "      \"rootOffset\": " << st.rootOffset << ",\n"
                 << "      \"rootCount\": " << st.rootCount << ",\n"
                 << "      \"clusterOffset\": " << st.clusterOffset << ",\n"
                 << "      \"clusterCount\": " << st.clusterCount << ",\n"
                 << "      \"horizonClusterIdx\": " << st.horizonClusterIdx << ",\n"
                 << "      \"horizonTriCount\": " << st.horizonTriCount << ",\n"
                 << "      \"boundsMin\": [" << st.boundsMin[0] << ", " << st.boundsMin[1] << ", " << st.boundsMin[2] << "],\n"
                 << "      \"boundsMax\": [" << st.boundsMax[0] << ", " << st.boundsMax[1] << ", " << st.boundsMax[2] << "],\n"
                 << "      \"canonCenter\": [" << st.canonCenter[0] << ", " << st.canonCenter[1] << ", " << st.canonCenter[2] << "],\n"
                 << "      \"canonRadius\": " << st.canonRadius << ",\n"
                 << "      \"maxRootError\": " << st.maxRootError << "\n"
                 << "    }" << (i + 1 < kitStats->size() ? "," : "") << "\n";
        }
        mout << "  ]\n}\n";
        if (!mout)
            throw std::runtime_error("Write error while writing: " + metaOutPath);
    }

    if (!quiet)
    {
        std::printf(
            "clod_bake OK -> %s\n"
            "  input:    %zu verts, %zu tris, %zu materials\n"
            "  clusters: %u total (%u roots), maxLod=%u\n"
            "  pages:    %u total (%u pinned, %llu B uncompressed pinned), %llu B total file\n",
            outPath.c_str(),
            totalInputVerts, totalInputTris, materials.size(),
            hdr.clusterCount, hdr.rootClusterCount, static_cast<unsigned>(hdr.maxLodLevel),
            hdr.pageCount, hdr.pinnedPageCount,
            static_cast<unsigned long long>(totalPinnedBytes),
            static_cast<unsigned long long>(dataOffset));
    }
}

static std::unordered_set<uint16_t> parseSkipBids(const std::string& csv)
{
    std::unordered_set<uint16_t> out;
    std::stringstream ss(csv);
    std::string tok;
    while (std::getline(ss, tok, ','))
    {
        if (tok.empty()) continue;
        unsigned long v = std::stoul(tok);
        if (v <= 65535ul)
            out.insert(static_cast<uint16_t>(v));
    }
    return out;
}

static void printUsage()
{
    std::fprintf(stderr,
        "Usage: clod_bake (--rclf <file> | --glb <file> | --rcga <file> | --rcga-export <file> | --rcga-export-v3 <file> | --foliage-pack <manifest.json> | --kit-pack <manifest.json>) -o <out.clod> [options]\n"
        "Options:\n"
        "  --skip-bids <csv>       Comma-separated RCGA building IDs to omit (RCGA mode only)\n"
        "  --meta-out <path>       Output pack metadata JSON (--foliage-pack or --kit-pack mode)\n"
        "  --partition-size <N>    Target cluster partition size (default: 16, range 4..32)\n"
        "  --quiet                 Suppress summary output\n");
}

} // namespace

int main(int argc, char** argv)
{
    try
    {
        std::string mode;
        std::string inPath;
        std::string outPath;
        std::string metaOutPath;
        std::string skipBidsCsv;
        size_t partitionSize = 16;
        bool quiet = false;

        for (int i = 1; i < argc; ++i)
        {
            std::string arg = argv[i];
            auto nextArg = [&](const char* name) -> std::string {
                if (i + 1 >= argc)
                    throw std::runtime_error(std::string("Missing value for ") + name);
                return argv[++i];
            };

            if (arg == "--rclf" || arg == "--glb" || arg == "--rcga" || arg == "--rcga-export" || arg == "--rcga-export-v3" || arg == "--foliage-pack" || arg == "--kit-pack")
            {
                if (!mode.empty())
                    throw std::runtime_error("Multiple input modes specified");
                mode = arg;
                inPath = nextArg(arg.c_str());
            }
            else if (arg == "-o" || arg == "--out")
            {
                outPath = nextArg(arg.c_str());
            }
            else if (arg == "--meta-out")
            {
                metaOutPath = nextArg("--meta-out");
            }
            else if (arg == "--skip-bids")
            {
                skipBidsCsv = nextArg("--skip-bids");
            }
            else if (arg == "--partition-size")
            {
                unsigned long p = std::stoul(nextArg("--partition-size"));
                partitionSize = std::clamp<size_t>(p, 4, 32);
            }
            else if (arg == "--quiet")
            {
                quiet = true;
            }
            else if (arg == "-h" || arg == "--help")
            {
                printUsage();
                return 0;
            }
            else
            {
                throw std::runtime_error("Unknown argument: " + arg);
            }
        }

        if (mode.empty() || inPath.empty() || outPath.empty())
        {
            printUsage();
            return 2;
        }

        std::vector<MaterialMesh> materials;
        std::vector<FoliageSpeciesStats> foliageStats;
        std::vector<KitArchetypeStats> kitStats;
        uint32_t flags = 0;
        uint32_t formatVersion = kClodVersion;
        uint8_t vertexStride = 16u;
        bool foliagePackMode = false;
        bool kitPackMode = false;

        if (mode == "--rclf")
        {
            loadRclf(inPath, materials, flags);
        }
        else if (mode == "--glb")
        {
            loadGlb(inPath, materials, flags);
        }
        else if (mode == "--rcga")
        {
            auto skipBids = parseSkipBids(skipBidsCsv);
            loadRcga(inPath, skipBids, materials, flags);
        }
        else if (mode == "--rcga-export")
        {
            loadRcgaExport(inPath, materials, flags);
            formatVersion = kClodVersion2;
            vertexStride = 24u;
        }
        else if (mode == "--rcga-export-v3")
        {
            loadRcgaExportV2(inPath, materials, flags);
            formatVersion = kClodVersion3;
            vertexStride = 24u;
        }
        else if (mode == "--foliage-pack")
        {
            loadFoliagePack(inPath, materials, flags, foliageStats);
            foliagePackMode = true;
        }
        else if (mode == "--kit-pack")
        {
            loadKitPack(inPath, materials, flags, kitStats);
            kitPackMode = true;
        }

        writeClod(outPath, materials, flags, formatVersion, vertexStride, partitionSize, quiet,
                  foliagePackMode, foliagePackMode ? &foliageStats : nullptr, metaOutPath,
                  kitPackMode, kitPackMode ? &kitStats : nullptr);
        return 0;
    }
    catch (const std::exception& ex)
    {
        std::fprintf(stderr, "clod_bake ERROR: %s\n", ex.what());
        return 1;
    }
}
