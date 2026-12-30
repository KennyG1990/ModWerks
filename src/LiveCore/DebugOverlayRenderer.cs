using System;
using System.Collections;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace VsLive
{
    /// <summary>
    /// Renders optional live 3D physics bounds, velocity vectors, and mod-published wireframe segments
    /// (GIZMOS-1) via VS's native IRenderAPI.Zero overhead when disabled.
    /// </summary>
    sealed class DebugOverlayRenderer : IRenderer
    {
        const int MaxLinesPerFrame = 4096;
        static readonly object sync = new();
        static volatile bool enabled;
        static volatile bool showEntities = true;
        static volatile bool showModLines = true;
        static double maxDistance = 48.0;
        static volatile int lastLineCount;

        public double RenderOrder => 0.99;
        public int RenderRange => 256;

        internal static object StateSnapshot()
        {
            double dist;
            lock (sync) dist = maxDistance;
            return new
            {
                enabled,
                showEntities,
                showModLines,
                maxDistance = dist,
                lastLineCount
            };
        }

        internal static object Configure(ICoreClientAPI capi, bool? en, bool? entities, bool? modLines, double? dist)
        {
            lock (sync)
            {
                if (en.HasValue) enabled = en.Value;
                if (entities.HasValue) showEntities = entities.Value;
                if (modLines.HasValue) showModLines = modLines.Value;
                if (dist.HasValue) maxDistance = Math.Clamp(dist.Value, 1.0, 256.0);
            }
            if (capi?.ObjectCache != null)
            {
                if (enabled && showModLines)
                    capi.ObjectCache["vs.debug.want"] = true;
                else
                    capi.ObjectCache.Remove("vs.debug.want");
            }
            if (!enabled) lastLineCount = 0;
            return StateSnapshot();
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (!enabled)
            {
                lastLineCount = 0;
                return;
            }
            var capi = GameAccess.Client;
            var playerEntity = capi?.World?.Player?.Entity;
            if (capi?.World == null || playerEntity == null)
            {
                lastLineCount = 0;
                return;
            }
            if (capi.ObjectCache != null)
            {
                if (showModLines) capi.ObjectCache["vs.debug.want"] = true;
                else capi.ObjectCache.Remove("vs.debug.want");
            }

            double range;
            lock (sync) range = maxDistance;
            double rangeSq = range * range;

            var pPos = playerEntity.Pos.XYZ;
            var origin = new BlockPos((int)Math.Floor(pPos.X), (int)Math.Floor(pPos.Y), (int)Math.Floor(pPos.Z), playerEntity.Pos.Dimension);
            int drawn = 0;

            void Seg(double x1, double y1, double z1, double x2, double y2, double z2, int color)
            {
                if (drawn >= MaxLinesPerFrame) return;
                capi.Render.RenderLine(
                    origin,
                    (float)(x1 - origin.X), (float)(y1 - origin.Y), (float)(z1 - origin.Z),
                    (float)(x2 - origin.X), (float)(y2 - origin.Y), (float)(z2 - origin.Z),
                    color);
                drawn++;
            }

            void DrawBox(double minX, double minY, double minZ, double maxX, double maxY, double maxZ, int color)
            {
                Seg(minX, minY, minZ, maxX, minY, minZ, color);
                Seg(maxX, minY, minZ, maxX, minY, maxZ, color);
                Seg(maxX, minY, maxZ, minX, minY, maxZ, color);
                Seg(minX, minY, maxZ, minX, minY, minZ, color);

                Seg(minX, maxY, minZ, maxX, maxY, minZ, color);
                Seg(maxX, maxY, minZ, maxX, maxY, maxZ, color);
                Seg(maxX, maxY, maxZ, minX, maxY, maxZ, color);
                Seg(minX, maxY, maxZ, minX, maxY, minZ, color);

                Seg(minX, minY, minZ, minX, maxY, minZ, color);
                Seg(maxX, minY, minZ, maxX, maxY, minZ, color);
                Seg(maxX, minY, maxZ, maxX, maxY, maxZ, color);
                Seg(minX, minY, maxZ, minX, maxY, maxZ, color);
            }

            if (showEntities)
            {
                foreach (var ent in capi.World.LoadedEntities.Values)
                {
                    if (drawn >= MaxLinesPerFrame) break;
                    if (ent == null || ent.EntityId == playerEntity.EntityId) continue;
                    if (ent.Pos.SquareDistanceTo(pPos) > rangeSq) continue;
                    var box = ent.CollisionBox;
                    if (box == null) continue;
                    double ex = ent.Pos.X, ey = ent.Pos.Y, ez = ent.Pos.Z;
                    int color = ent is EntityPlayer ? unchecked((int)0xFF44FF88) : unchecked((int)0xFF44E8E0);
                    DrawBox(ex + box.X1, ey + box.Y1, ez + box.Z1, ex + box.X2, ey + box.Y2, ez + box.Z2, color);
                    double vx = ent.Pos.Motion.X, vy = ent.Pos.Motion.Y, vz = ent.Pos.Motion.Z;
                    if (vx * vx + vy * vy + vz * vz > 1e-6)
                    {
                        double cy = ey + (box.Y1 + box.Y2) * 0.5;
                        Seg(ex, cy, ez, ex + vx * 8.0, cy + vy * 8.0, ez + vz * 8.0, unchecked((int)0xFFFFD844));
                    }
                }
            }

            if (showModLines && capi.ObjectCache != null)
            {
                foreach (var key in new[] { "vslive.debug.lines", "atlasphysics.debug.lines" }   /* any mod may put its lines there; the second is Atlas Core's own name */)
                {
                    if (!capi.ObjectCache.TryGetValue(key, out var raw) || raw is not IEnumerable list) continue;
                    foreach (var item in list)
                    {
                        if (drawn >= MaxLinesPerFrame) break;
                        if (item is not double[] seg || seg.Length < 7) continue;
                        Seg(seg[0], seg[1], seg[2], seg[3], seg[4], seg[5], unchecked((int)(long)seg[6]));
                    }
                }
            }

            lastLineCount = drawn;
        }

        public void Dispose()
        {
            enabled = false;
            lastLineCount = 0;
        }
    }
}
