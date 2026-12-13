/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j copyright (c) 2015-2019 Piotr Piastucki piotr@jtilia.org
DotRecast Copyright (c) 2023-2024 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using DotRecast.Core.Numerics;

namespace DotRecast.Detour
{
    internal class DtMeshData
    {
        public DtMeshHeader header; //< The tile header.

        /// Unbound: the id of the data instance this placed tile came from (0: none), which link
        /// ends are bound to.
        public int ownerData;

        public DtPoly[] polys; //< The tile polygons. [Size: dtMeshHeader::polyCount]
        public float[] verts; //< The tile vertices. [(x, y, z) * dtMeshHeader::vertCount] 
        public DtPolyDetail[] detailMeshes; //< The tile's detail sub-meshes. [Size: dtMeshHeader::detailMeshCount]

        /// The detail mesh's unique vertices. [(x, y, z) * dtMeshHeader::detailVertCount]
        public float[] detailVerts;

        /// The detail mesh's triangles. [(vertA, vertB, vertC, triFlags) * dtMeshHeader::detailTriCount].
        /// See dtDetailTriEdgeFlags and dtGetDetailTriEdgeFlags.
        public int[] detailTris;

        /// The tile bounding volume nodes. [Size: dtMeshHeader::bvNodeCount]
        /// (Will be null if bounding volumes are disabled.)
        public DtBVNode[] bvTree;

        public DtOffMeshConnection[] offMeshCons; //< The tile off-mesh connections. [Size: dtMeshHeader::offMeshConCount]

        /// Unbound: the surface (NavMesh data instance) the tile belongs to, null for none (the tile
        /// is then found and connected by its x, y alone), and its place in the surface's own grid.
        public DtSurface surface;
        public int surfaceX, surfaceY;

        /// Unbound: for a tile of a moved or turned surface, its vertices in the surface's frame
        /// (the polygons' vertices and detail vertices; null when the surface is not moved: they
        /// are its vertices) and the tile's bounds there, which the bounding volume tree is
        /// quantized in. Tile lookups, polygon queries, height lookup and the connections between
        /// tiles use the surface's frame.
        public float[] localVerts;
        public float[] localDetailVerts;
        public RcVec3f localBmin, localBmax;

        /// Unbound: the vertices in the frame of the tile's surface (the world when not moved).
        public float[] FrameVerts => localVerts ?? verts;
        public float[] FrameDetailVerts => localDetailVerts ?? detailVerts;
        public RcVec3f FrameBmin => localVerts != null ? localBmin : header.bmin;
        public RcVec3f FrameBmax => localVerts != null ? localBmax : header.bmax;
    }
}