using System;
using System.Collections.Generic;
using UnityEngine;

namespace CustomMaps
{
    /// <summary>
    /// Raised lakes as the game's own water (Nuclear Option 0.35 and later).
    ///
    /// Game 0.35 added water of its own besides the sea: <c>WaterBlock</c>s, boxes that register with
    /// the scene's <c>WaterManager</c>. Everything the game asks about water through
    /// <c>WaterManager</c> (aircraft and parts in the water, vehicles and units going under, splashes,
    /// what sits on the water) checks the sea and then those boxes. So a raised lake becomes water to
    /// all of it by covering its footprint with boxes whose tops are the lake's surface.
    ///
    /// A footprint is laid on a grid; the cells whose centres are on the lake are joined into as few
    /// rectangles as a greedy pass finds, and each rectangle becomes one box reaching
    /// <see cref="Depth"/> metres down from the surface. The cell size grows until every lake of the
    /// map fits in <see cref="Budget"/> boxes, because each water query below the highest lake
    /// visits every box and the game numbers boxes in a byte (254 at most, its own included).
    ///
    /// The boxes are children of the map's instance, so they move with it when the floating origin
    /// shifts (which keeps the game's cached box matrices right) and go when the map goes.
    /// </summary>
    internal static class LakeWaterBlocks
    {
        /// <summary>Most boxes one map's lakes may use.</summary>
        public const int Budget = 120;

        /// <summary>How far below a lake's surface its boxes reach: below any dug bed.</summary>
        public const float Depth = 120f;

        /// <summary>The smallest grid cell, in metres.</summary>
        const float MinCell = 25f;

        /// <summary>Most cells along one side of a lake's grid.</summary>
        const int MaxCellsPerSide = 256;

        const string ContainerName = "NOCustomMaps lake water";

        /// <summary>One box: its corner, size and top, in the map's own coordinates.</summary>
        public struct Box
        {
            public int Lake;
            public float MinX, MinZ, SizeX, SizeZ, TopY;
        }

        /// <summary>
        /// Puts the boxes for a map's lakes under its instance, replacing any from an earlier
        /// apply. Returns how many it made.
        /// </summary>
        public static int Build(Transform mapRoot, LakeSurfaces lakes, out float cell)
        {
            cell = 0f;
            Transform old = mapRoot.Find(ContainerName);
            if (old != null) UnityEngine.Object.Destroy(old.gameObject);

            List<Box> boxes = Plan(lakes, out cell);
            if (boxes.Count == 0) return 0;

            if (SceneSingleton<WaterManager>.i == null)
            {
                // A custom map's scene has none; base maps carry theirs. Made here, it ends with the map.
                var manager = new GameObject("NOCustomMaps WaterManager");
                manager.transform.SetParent(mapRoot, false);
                manager.AddComponent<WaterManager>();
            }

            var container = new GameObject(ContainerName);
            container.transform.SetParent(mapRoot, false);
            container.SetActive(false);   // WaterBlock registers in OnEnable: place every box first
            for (int i = 0; i < boxes.Count; i++)
            {
                Box b = boxes[i];
                var go = new GameObject($"{lakes.Name(b.Lake) ?? "lake"} {i}");
                Transform t = go.transform;
                t.SetParent(container.transform, false);
                t.localPosition = new Vector3(b.MinX + b.SizeX * 0.5f, b.TopY - Depth * 0.5f, b.MinZ + b.SizeZ * 0.5f);
                t.localRotation = Quaternion.identity;
                t.localScale = new Vector3(b.SizeX, Depth, b.SizeZ);
                go.AddComponent<WaterBlock>();
            }

            container.SetActive(true);
            WaterManager.MarkBlockMoved();
            return boxes.Count;
        }

        /// <summary>The boxes for every lake, with the cell size that kept them within the budget.</summary>
        public static List<Box> Plan(LakeSurfaces lakes, out float cell)
        {
            cell = MinCell;
            List<Box> boxes = null;
            for (int attempt = 0; attempt < 16; attempt++)
            {
                boxes = new List<Box>();
                for (int lake = 0; lake < lakes.Count; lake++)
                {
                    int l = lake;
                    lakes.Bounds(l, out float minX, out float minZ, out float maxX, out float maxZ);
                    Rectangles(minX, minZ, maxX, maxZ, lakes.SurfaceY(l), cell, (x, z) => lakes.Contains(l, x, z), l, boxes);
                }

                if (boxes.Count <= Budget) return boxes;
                cell *= 1.5f;
            }

            return boxes;
        }

        /// <summary>
        /// One footprint as rectangles of grid cells whose centres <paramref name="contains"/> holds,
        /// joined greedily (each grows along x, then along z while the whole row is free). A footprint
        /// no cell centre lands on (a pond smaller than a cell) gets one box over its middle.
        /// </summary>
        public static void Rectangles(float minX, float minZ, float maxX, float maxZ, float topY, float cell,
                                      Func<float, float, bool> contains, int lake, List<Box> into)
        {
            float extent = Math.Max(maxX - minX, maxZ - minZ);
            float c = Math.Max(cell, extent / MaxCellsPerSide);
            int nx = Math.Max(1, (int)Math.Ceiling((maxX - minX) / c));
            int nz = Math.Max(1, (int)Math.Ceiling((maxZ - minZ) / c));

            var wet = new bool[nx * nz];
            int count = 0;
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                    if (contains(minX + (x + 0.5f) * c, minZ + (z + 0.5f) * c))
                    {
                        wet[z * nx + x] = true;
                        count++;
                    }

            if (count == 0)
            {
                float w = Math.Max(1f, (maxX - minX) * 0.5f), d = Math.Max(1f, (maxZ - minZ) * 0.5f);
                into.Add(new Box { Lake = lake, MinX = (minX + maxX - w) * 0.5f, MinZ = (minZ + maxZ - d) * 0.5f, SizeX = w, SizeZ = d, TopY = topY });
                return;
            }

            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    if (!wet[z * nx + x]) continue;

                    int x1 = x;
                    while (x1 + 1 < nx && wet[z * nx + x1 + 1]) x1++;

                    int z1 = z;
                    while (z1 + 1 < nz && RowWet(wet, nx, z1 + 1, x, x1)) z1++;

                    for (int zz = z; zz <= z1; zz++)
                        for (int xx = x; xx <= x1; xx++)
                            wet[zz * nx + xx] = false;

                    into.Add(new Box
                    {
                        Lake = lake,
                        MinX = minX + x * c,
                        MinZ = minZ + z * c,
                        SizeX = (x1 - x + 1) * c,
                        SizeZ = (z1 - z + 1) * c,
                        TopY = topY,
                    });
                }
        }

        static bool RowWet(bool[] wet, int nx, int z, int x0, int x1)
        {
            for (int x = x0; x <= x1; x++)
                if (!wet[z * nx + x]) return false;
            return true;
        }
    }
}
