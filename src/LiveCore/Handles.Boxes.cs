using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace VsLive
{
    /// <summary>
    /// The boxes of the picked block's type: the ones a player bumps into and the ones the mouse picks. A face is dragged in
    /// sixteenths, and the editor writes the new box into the block's file, from where it reaches the running world.
    /// </summary>
    sealed partial class Handles
    {
        /// <summary>Hit and Pick are its places in the two lists of the block type, or -1. Edges are x1, y1, z1, x2, y2, z2.</summary>
        sealed record Boxed(int Hit, int Pick, double[] Edges);

        sealed class HeldFace
        {
            public Boxed Box;
            public int Type;        // of the block, which may be another one by the time the button comes up
            public int Face;        // the edge that moves
            public double Grip;
            public double[] Now;
        }

        const long Patience = 6000;   // ms to show a new box that the game does not have yet
        static readonly string[] faces = { "west", "down", "north", "east", "up", "south" };
        static readonly Vec4f hits = new(0.98f, 0.62f, 0.2f, 1), picks = new(0.45f, 0.8f, 1f, 1);

        static HeldFace face;
        static (int Block, Boxed Box, double[] Now, long Until)? sent;
        static (int Box, int Face) overFace = (-1, -1);

        static List<Boxed> Boxes(ICoreClientAPI capi)
        {
            if (tool != Tool.Box || block == null || !Shown(capi)) return new();
            var type = capi.World.BlockAccessor.GetBlock(block);
            if (type.Id == 0) return new();
            static double[] Edges(Cuboidf b) => new double[] { b.X1, b.Y1, b.Z1, b.X2, b.Y2, b.Z2 };
            var hit = (type.CollisionBoxes ?? Array.Empty<Cuboidf>()).Select(Edges).ToList();
            var pick = (type.SelectionBoxes ?? Array.Empty<Cuboidf>()).Select(Edges).ToList();
            var all = hit.Select((e, i) => new Boxed(i, i < pick.Count && Same(pick[i], e) ? i : -1, e)).ToList();
            all.AddRange(pick.Select((e, i) => new Boxed(-1, i, e)).Where(p => !all.Any(b => b.Pick == p.Pick)));
            if (sent is { } last && last.Block == type.Id && Environment.TickCount64 < last.Until)
                for (int i = 0; i < all.Count; i++)
                    if (all[i].Hit == last.Box.Hit && all[i].Pick == last.Box.Pick && Same(all[i].Edges, last.Box.Edges)) all[i] = all[i] with { Edges = last.Now };
            return all;
        }

        static bool Same(double[] a, double[] b) => a.Zip(b).All(p => Math.Abs(p.First - p.Second) < 0.001);

        static Vec3d MiddleOf(double[] e, int face)
        {
            var middle = new[] { (e[0] + e[3]) / 2, (e[1] + e[4]) / 2, (e[2] + e[5]) / 2 };
            middle[face % 3] = e[face];
            return block.ToVec3d().Add(middle[0], middle[1], middle[2]);
        }

        static (int Box, int Face) UnderFace(View view, List<Boxed> boxes, int x, int y)
        {
            double best = (Near + 4) * RuntimeEnv.GUIScale;
            var found = (-1, -1);
            for (int b = 0; b < boxes.Count; b++)
                for (int f = 0; f < 6; f++)
                    if (view.Place(MiddleOf(boxes[b].Edges, f)) is { } p && Math.Sqrt(Math.Pow(p.X - x, 2) + Math.Pow(p.Y - y, 2)) is var far && far < best) (best, found) = (far, (b, f));
            return found;
        }

        static bool PressFace(ICoreClientAPI capi, View view, int x, int y)
        {
            var boxes = Boxes(capi);
            var (b, f) = UnderFace(view, boxes, x, y);
            if (b < 0 || Grip(view, MiddleOf(boxes[b].Edges, f), f % 3, x, y) is not { } grip) return false;
            refused = null;
            face = new HeldFace { Box = boxes[b], Type = capi.World.BlockAccessor.GetBlock(block).Id, Face = f, Grip = grip, Now = (double[])boxes[b].Edges.Clone() };
            return true;
        }

        static bool MoveFace(ICoreClientAPI capi, View view, int x, int y)
        {
            if (face == null)
            {
                overFace = UnderFace(view, Boxes(capi), x, y);
                return false;
            }
            if (block == null || capi.World.BlockAccessor.GetBlock(block).Id != face.Type)
            {
                face = null;
                return true;
            }
            double was = face.Box.Edges[face.Face];
            if (Grip(view, MiddleOf(face.Box.Edges, face.Face), face.Face % 3, x, y) is not { } now) return true;
            if (Math.Abs(now - face.Grip) < Step / 2)   // a box thinner than a step stays as it is, too
            {
                face.Now[face.Face] = was;
                return true;
            }
            double to = Math.Round((was + now - face.Grip) / Step) * Step;
            double other = face.Box.Edges[(face.Face + 3) % 6];
            // Inside the cell, as the game looks no further for what is hit. Only upwards it does, for fences.
            face.Now[face.Face] = face.Face < 3 ? Math.Clamp(to, Math.Min(0, was), Math.Max(Math.Min(0, was), other - Step))
                : Math.Clamp(to, Math.Min(other + Step, Math.Max(face.Face == 4 ? 1.5 : 1, was)), Math.Max(face.Face == 4 ? 1.5 : 1, was));
            return true;
        }

        static bool LetGoOfFace(ICoreClientAPI capi)
        {
            if (face is not { } done) return false;
            face = null;
            var type = block == null ? null : capi.World.BlockAccessor.GetBlock(block);
            if (type == null || type.Id != done.Type || Same(done.Now, done.Box.Edges)) return true;
            sent = (type.Id, sent is { } last && last.Block == type.Id && Same(last.Now, done.Box.Edges) ? last.Box : done.Box, done.Now, Environment.TickCount64 + Patience);
            LiveCore.Log("BOX " + JsonSerializer.Serialize(new { code = type.Code.ToString(), hit = done.Box.Hit, pick = done.Box.Pick, was = done.Box.Edges, now = done.Now }));
            return true;
        }

        static void UndoFace(ICoreClientAPI capi)
        {
            sent = null;
            refused = null;
            if (block != null && capi.World.BlockAccessor.GetBlock(block) is { Id: not 0 } type) LiveCore.Log("BOX " + JsonSerializer.Serialize(new { code = type.Code.ToString(), undo = true }));
        }

        /// <summary>The editor could not write the box, so it is shown again as the game has it.</summary>
        internal static object BoxRefused(ICoreClientAPI capi, string why)
        {
            sent = null;
            refused = why;
            capi.TriggerIngameError(typeof(Handles), "vslive-box", why);
            return new { refused };
        }

        static object FacesOnScreen(ICoreClientAPI capi, View view) => new
        {
            held = face != null,
            refused,
            boxes = Boxes(capi).Select(b => new
            {
                hit = b.Hit, pick = b.Pick, edges = b.Edges,
                faces = Enumerable.Range(0, 6).ToDictionary(f => faces[f], f => view.Place(MiddleOf(b.Edges, f)) is { } p ? new { x = Math.Round(p.X), y = Math.Round(p.Y) } : null),
            }).ToArray(),
        };

        void DrawBoxes(ICoreClientAPI capi, View view)
        {
            var boxes = Boxes(capi);
            if (boxes.Count == 0) return;
            Prepare(capi);
            var at = block.ToVec3d();
            for (int b = 0; b < boxes.Count; b++)
            {
                bool held = face != null && face.Box.Hit == boxes[b].Hit && face.Box.Pick == boxes[b].Pick;
                var e = held ? face.Now : boxes[b].Edges;
                Around(capi, view, at, new Cuboidf((float)e[0], (float)e[1], (float)e[2], (float)e[3], (float)e[4], (float)e[5]), boxes[b].Hit < 0 ? picks : hits);
                for (int f = 0; f < 6; f++)
                    if (view.Place(MiddleOf(e, f)) is { } p)
                    {
                        bool lit = held ? face.Face == f : face == null && overFace == (b, f);
                        double size = (lit ? 13 : 9) * RuntimeEnv.GUIScale, edge = 2 * RuntimeEnv.GUIScale;
                        Shape(capi, bar, p.X - size / 2 - edge / 2, p.Y, 0, size + edge, size + edge, shadow);
                        Shape(capi, bar, p.X - size / 2, p.Y, 0, size, size, lit ? taken : colors[f % 3]);
                    }
            }
            capi.Render.CurrentActiveShader.Uniform("noTexture", 0f);
        }
    }
}
