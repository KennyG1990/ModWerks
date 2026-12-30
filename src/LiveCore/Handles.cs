using System;
using System.Linq;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace VsLive
{
    /// <summary>
    /// The arrows and the ring on what is picked in Eject mode, to move and turn it with the mouse. They are drawn
    /// flat over the picture, so they keep their size and nothing hides them. The server moves the thing when the button is let
    /// go, so Escape during a drag has nothing to put back.
    /// </summary>
    sealed partial class Handles : IRenderer
    {
        internal enum Tool { Off, Move, Turn, Box }

        sealed class Drag
        {
            public int Axis;              // 0 to 2 for an arrow, 3 for the ring
            public Vec3d From;            // where the thing stood
            public Vec3d Middle;          // where its arrows met
            public float FromYaw;
            public double Grip;           // where on the arrow, or at which angle, it was taken
            public Vec3d To;
            public float ToYaw;
            public bool Moved => !To.Equals(From, 1e-4) || Math.Abs(ToYaw - FromYaw) > 1e-3;
        }

        const double Reach = 92, Near = 9;   // pixels: the length of an arrow, and how close a click has to be
        const double Step = 1 / 16.0, Farthest = 128;
        static readonly Vec3d[] axes = { new(1, 0, 0), new(0, 1, 0), new(0, 0, 1) };
        static readonly Vec4f[] colors = { new(0.95f, 0.32f, 0.25f, 1), new(0.42f, 0.86f, 0.35f, 1), new(0.32f, 0.62f, 1f, 1), new(0.98f, 0.78f, 0.3f, 1) };
        static readonly Vec4f taken = new(1f, 0.95f, 0.55f, 1), shadow = new(0.05f, 0.05f, 0.06f, 0.75f), blocked = new(0.95f, 0.2f, 0.15f, 1);

        // All of it belongs to the client's main thread.
        static Tool tool = Tool.Move;
        static long creature;
        static BlockPos block;
        static Drag drag;
        static string refused;   // why the last move was not made
        static int over = -1;

        readonly Matrixf matrix = new();
        MeshRef bar, tip;

        public double RenderOrder => 0.35;   // over the world and its names, under the game's windows; the game places creatures before that
        public int RenderRange => 256;

        internal static void Attach(ICoreClientAPI capi)
        {
            var handles = new Handles();
            capi.Event.RegisterRenderer(handles, EnumRenderStage.Before, "vs-live-handles");
            capi.Event.RegisterRenderer(handles, EnumRenderStage.Ortho, "vs-live-handles");
        }

        internal static string Chosen => tool.ToString().ToLowerInvariant();

        internal static void Choose(string name)
        {
            if (!Enum.TryParse<Tool>(name, true, out var next)) throw new ApiError(400, $"handles is off, move, turn or box, got '{name}'");
            Cancel();
            if (tool == next) return;
            tool = next;
            LiveCore.Log("handles: " + Chosen);
        }

        internal static void Pick(long entity) => Pick(entity, null);
        internal static void Pick(BlockPos at) => Pick(0, at?.Copy());

        static void Pick(long entity, BlockPos at)
        {
            if (creature == entity && Equals(block, at)) return;   // the editor picks again what was clicked, and an arrow may be held by then
            Cancel();
            (creature, block, over, overFace) = (entity, at, -1, (-1, -1));
        }

        static bool Shown(ICoreClientAPI capi) => tool != Tool.Off && ViewportControl.Current == ViewportControl.Mode.Eject && !capi.HideGuis;

        /// <summary>What the arrows are on: where it stands, how high its middle is, and the box around it. Null when it is gone.</summary>
        static (Vec3d At, Vec3d Middle, Cuboidf Box, float Yaw)? Picked(ICoreClientAPI capi)
        {
            if (!Shown(capi)) return null;
            if (creature != 0 && tool != Tool.Box)
            {
                if (!capi.World.LoadedEntities.TryGetValue(creature, out var entity) || entity is EntityPlayer) return null;
                var at = drag?.From ?? entity.Pos.XYZ;
                return (at, at.AddCopy(0, entity.SelectionBox.Y2 / 2, 0), entity.SelectionBox, drag?.FromYaw ?? entity.Pos.Yaw);
            }
            if (block == null || tool != Tool.Move || capi.World.BlockAccessor.GetBlock(block).Id == 0) return null;
            var corner = block.ToVec3d();
            return (corner, corner.AddCopy(0.5, 0.5, 0.5), Block.DefaultCollisionBox, 0);
        }

        // ------------------------------------------------------------ the mouse

        /// <summary>The left button goes down. True when it took an arrow, so that nothing is picked behind it.</summary>
        internal static bool Press(ICoreClientAPI capi, int x, int y)
        {
            if (View.Of(capi) is not { } view) return false;
            if (tool == Tool.Box) return PressFace(capi, view, x, y);
            if (Picked(capi) is not { } picked) return false;
            int axis = Under(view, picked.Middle, x, y);
            if (axis < 0 || Grip(view, picked.Middle, axis, x, y) is not { } grip) return false;
            refused = null;
            drag = new Drag { Axis = axis, From = picked.At, Middle = picked.Middle, FromYaw = picked.Yaw, Grip = grip, To = picked.At, ToYaw = picked.Yaw };
            return true;
        }

        /// <summary>The mouse moves. True while an arrow is held.</summary>
        internal static bool Move(ICoreClientAPI capi, int x, int y, bool finely)
        {
            if (View.Of(capi) is not { } view) return false;
            if (tool == Tool.Box) return MoveFace(capi, view, x, y);
            if (drag == null)
            {
                over = Picked(capi) is { } picked ? Under(view, picked.Middle, x, y) : -1;
                return false;
            }
            if (Grip(view, drag.Middle, drag.Axis, x, y) is not { } now) return true;   // along the line of sight there is no telling how far
            double by = now - drag.Grip;
            if (drag.Axis == 3)
            {
                if (finely) by = Math.Round(by / (Math.PI / 12)) * (Math.PI / 12);
                drag.ToYaw = drag.FromYaw + (float)by;
                return true;
            }
            if (creature == 0) by = Math.Round(by);
            else if (finely) by = Math.Round(by / Step) * Step;
            drag.To = drag.From + axes[drag.Axis] * by;
            return true;
        }

        /// <summary>The left button comes up. True when it held an arrow.</summary>
        internal static bool LetGo(ICoreClientAPI capi)
        {
            if (tool == Tool.Box) return LetGoOfFace(capi);
            if (drag is not { } done) return false;
            drag = null;
            if (done.Moved) _ = Finish(done, creature, block);
            return true;
        }

        internal static bool Cancel()
        {
            if (face != null)
            {
                face = null;
                return true;
            }
            if (drag is not { } was) return false;
            drag = null;
            if (creature != 0) PutBack(GameAccess.Client, creature, was);
            return true;
        }

        /// <summary>A key in Eject mode. True when it was meant for the arrows, and those have none while nothing is picked.</summary>
        internal static bool Key(ICoreClientAPI capi, KeyEvent key)
        {
            if ((creature == 0 && block == null) || !Shown(capi)) return false;
            if (key.KeyCode == (int)GlKeys.Escape) return Cancel();
            if (key.CtrlPressed && key.KeyCode == (int)GlKeys.Z)
            {
                if (Cancel()) return true;
                if (tool == Tool.Box) UndoFace(capi);
                else _ = Undo();
                return true;
            }
            if (key.CtrlPressed || key.AltPressed || key.ShiftPressed) return false;
            if (key.KeyCode == (int)GlKeys.Number1) Choose("move");
            else if (key.KeyCode == (int)GlKeys.Number2) Choose("turn");
            else if (key.KeyCode == (int)GlKeys.Number3) Choose("box");
            else return false;
            return true;
        }

        static async Task Finish(Drag done, long id, BlockPos from)
        {
            try
            {
                if (from != null)
                {
                    var to = done.To.AsBlockPos;
                    await await GameAccess.OnServer(api => PlacedMoves.Block(api, from, to));
                    await AgentApi.SelectPlaced(to);
                }
                else await GameAccess.OnServer(api => PlacedMoves.Creature(api, id, done.To, done.ToYaw));
            }
            catch (Exception e)
            {
                await Refused(e, capi => { if (id != 0) PutBack(capi, id, done); });
            }
        }

        static async Task Undo()
        {
            try
            {
                if ((await await GameAccess.OnServer(PlacedMoves.Undo)).At is { } back) await AgentApi.SelectPlaced(back);
            }
            catch (Exception e) { await Refused(e); }
        }

        static async Task Refused(Exception e, Action<ICoreClientAPI> also = null)
        {
            if (e is not ApiError) Failures.Add("moving what was picked", e);
            try
            {
                await GameAccess.OnClient(capi =>
                {
                    also?.Invoke(capi);
                    refused = e.Message;
                    capi.TriggerIngameError(typeof(Handles), "vslive-move", e.Message);
                    return 0;
                });
            }
            catch (Exception gone) when (gone is ApiError or InvalidOperationException or TimeoutException) { }   // the world was left meanwhile
        }

        static void PutBack(ICoreClientAPI capi, long id, Drag was)
        {
            if (capi?.World?.LoadedEntities.TryGetValue(id, out var entity) != true) return;
            entity.Pos.SetPos(was.From);
            entity.Pos.Yaw = was.FromYaw;
        }

        // ------------------------------------------------------------ where things are on the screen

        /// <summary>The camera of the last picture that was drawn.</summary>
        sealed record View(double[] Projection, double[] Camera, int Width, int Height, System.Func<int, int, (Vec3d From, Vec3d Along)> Ray)
        {
            internal static View Of(ICoreClientAPI capi) =>
                ViewportControl.Camera(capi) is var (projection, camera, width, height) && projection != null
                    ? new View(projection, camera, width, height, (x, y) => ViewportControl.Ray(capi, x, y)) : null;

            /// <summary>Pixels from the top left, and how far in front of the camera. Null for what is behind it.</summary>
            internal (double X, double Y, double Far)? Place(Vec3d at)
            {
                var c = Mat4d.MulWithVec4(Camera, new[] { at.X, at.Y, at.Z, 1.0 });
                var s = Mat4d.MulWithVec4(Projection, c);
                if (s[3] < 0.05) return null;
                return ((s[0] / s[3] + 1) / 2 * Width, (1 - s[1] / s[3]) / 2 * Height, s[3]);
            }

            /// <summary>How long something at that place is in blocks when it is that long in pixels.</summary>
            internal double Blocks(Vec3d at, double pixels) => Place(at) is { } p ? pixels * RuntimeEnv.GUIScale * 2 * p.Far / (Projection[5] * Height) : 0;
        }

        static readonly int ringPoints = 48;

        static Vec3d OnRing(Vec3d middle, double radius, int i)
        {
            double angle = i * 2 * Math.PI / ringPoints;
            return middle.AddCopy(Math.Sin(angle) * radius, 0, Math.Cos(angle) * radius);
        }

        static int Under(View view, Vec3d middle, int x, int y)
        {
            double best = Near * RuntimeEnv.GUIScale;
            int found = -1;
            void Try(int axis, Vec3d a, Vec3d b)
            {
                if (view.Place(a) is not { } p || view.Place(b) is not { } q) return;
                double dx = q.X - p.X, dy = q.Y - p.Y, long2 = dx * dx + dy * dy;
                double t = long2 < 1e-6 ? 0 : Math.Clamp(((x - p.X) * dx + (y - p.Y) * dy) / long2, 0, 1);
                double far = Math.Sqrt(Math.Pow(p.X + t * dx - x, 2) + Math.Pow(p.Y + t * dy - y, 2));
                if (far < best) (best, found) = (far, axis);
            }
            double reach = view.Blocks(middle, Reach);
            if (tool == Tool.Turn)
                for (int i = 0; i < ringPoints; i++) Try(3, OnRing(middle, reach, i), OnRing(middle, reach, i + 1));
            else
                for (int a = 0; a < 3; a++)   // not from the very middle, where all three meet
                    Try(a, middle + axes[a] * (reach * 0.15), middle + axes[a] * (reach * 1.1));
            return found;
        }

        /// <summary>Where the mouse is along an arrow, in blocks from the middle, or around the ring. Null when it looks right along it.</summary>
        static double? Grip(View view, Vec3d middle, int axis, int x, int y)
        {
            var (from, along) = view.Ray(x, y);
            var apart = middle - from;
            if (axis == 3)
            {
                if (Math.Abs(along.Y) < 0.03) return null;
                double t = apart.Y / along.Y;
                if (t <= 0) return null;
                var hit = from + along * t;
                return Math.Atan2(hit.X - middle.X, hit.Z - middle.Z);
            }
            double b = axes[axis].Dot(along), below = 1 - b * b;
            if (below < 1e-3) return null;
            double at = (b * along.Dot(apart) - axes[axis].Dot(apart)) / below;
            // Beyond the point where the arrow's line vanishes, the nearest place on it lies behind the camera.
            return Math.Abs(at) > Farthest || along.Dot(apart) + b * at <= 0 ? null : at;
        }

        /// <summary>Where to take hold with the mouse, in pixels, for whoever works without looking. Null while nothing is shown.</summary>
        internal static object OnScreen(ICoreClientAPI capi)
        {
            if (View.Of(capi) is not { } view) return null;
            if (tool == Tool.Box) return Boxes(capi).Count == 0 ? null : FacesOnScreen(capi, view);
            if (Picked(capi) is not { } picked) return null;
            double reach = view.Blocks(picked.Middle, Reach);
            object At(Vec3d place) => view.Place(place) is { } p ? new { x = Math.Round(p.X), y = Math.Round(p.Y) } : null;
            object End(int axis) => At(picked.Middle + axes[axis] * reach);
            var held = drag == null ? null : new { x = drag.To.X, y = drag.To.Y, z = drag.To.Z, yaw = Math.Round(drag.ToYaw * GameMath.RAD2DEG, 1) };   // where it would stand now
            return tool == Tool.Move
                ? new { middle = At(picked.Middle), x = End(0), y = End(1), z = End(2), held, refused }
                : new { middle = At(picked.Middle), south = At(OnRing(picked.Middle, reach, 0)), east = At(OnRing(picked.Middle, reach, ringPoints / 4)), held, refused };
        }

        // ------------------------------------------------------------ the picture

        public void OnRenderFrame(float dt, EnumRenderStage stage)
        {
            if ((creature == 0 && block == null) || GameAccess.Client is not { } capi) return;
            if (stage == EnumRenderStage.Before)
            {
                // The creature is seen where it is held. Only this picture shows it there until the button is let go.
                if (drag != null && creature != 0 && capi.World.LoadedEntities.TryGetValue(creature, out var held))
                {
                    held.Pos.SetPos(drag.To);
                    held.Pos.Yaw = drag.ToYaw;
                }
                return;
            }
            if (View.Of(capi) is not { } view) return;
            if (tool == Tool.Box)
            {
                DrawBoxes(capi, view);
                return;
            }
            if (Picked(capi) is not { } picked) return;
            Prepare(capi);
            var by = drag == null ? new Vec3d() : drag.To - drag.From;
            var middle = picked.Middle + by;
            bool free = drag == null || block == null || !drag.Moved || PlacedMoves.IsFree(capi.World.BlockAccessor.GetBlock(drag.To.AsBlockPos));
            Around(capi, view, picked.At + by, picked.Box, free ? taken : blocked);

            double reach = view.Blocks(middle, Reach);
            int lit = drag?.Axis ?? over;
            if (tool == Tool.Turn)
            {
                for (int i = 0; i < ringPoints; i++) Line(capi, view, OnRing(middle, reach, i), OnRing(middle, reach, i + 1), lit == 3 ? 5 : 3, lit == 3 ? taken : colors[3], 0);
                double turn = drag?.ToYaw ?? picked.Yaw;
                Line(capi, view, middle, middle.AddCopy(Math.Sin(turn) * reach, 0, Math.Cos(turn) * reach), 3, taken, 0);
            }
            else   // the farthest first, so that the nearest lies on top
                foreach (int a in Enumerable.Range(0, 3).OrderByDescending(a => view.Place(middle + axes[a] * reach)?.Far ?? 0))
                    Line(capi, view, middle, middle + axes[a] * reach, lit == a ? 6 : 4, lit == a ? taken : colors[a], 18);
            capi.Render.CurrentActiveShader.Uniform("noTexture", 0f);
        }

        void Around(ICoreClientAPI capi, View view, Vec3d at, Cuboidf box, Vec4f color)
        {
            Vec3d Corner(int i) => at.AddCopy((i & 1) == 0 ? box.X1 : box.X2, (i & 2) == 0 ? box.Y1 : box.Y2, (i & 4) == 0 ? box.Z1 : box.Z2);
            for (int i = 0; i < 8; i++)
                foreach (int bit in new[] { 1, 2, 4 })
                    if ((i & bit) == 0) Line(capi, view, Corner(i), Corner(i | bit), 1.5, color, 0);
        }

        void Line(ICoreClientAPI capi, View view, Vec3d a, Vec3d b, double wide, Vec4f color, double head)
        {
            if (view.Place(a) is not { } p || view.Place(b) is not { } q) return;
            double dx = q.X - p.X, dy = q.Y - p.Y, length = Math.Sqrt(dx * dx + dy * dy), scale = RuntimeEnv.GUIScale;
            if (length < 0.5) return;
            double angle = Math.Atan2(dy, dx);
            wide *= scale;
            head = Math.Min(head * scale, length);
            if (wide > 2 * scale) Shape(capi, bar, p.X, p.Y, angle, length, wide + 2 * scale, shadow);
            Shape(capi, bar, p.X, p.Y, angle, length - head / 2, wide, color);
            if (head > 0) Shape(capi, tip, q.X - dx / length * head, q.Y - dy / length * head, angle, head * 1.25, head * 0.95, color);
        }

        void Shape(ICoreClientAPI capi, MeshRef mesh, double x, double y, double angle, double length, double wide, Vec4f color)
        {
            var shader = capi.Render.CurrentActiveShader;
            shader.Uniform("rgbaIn", color);
            matrix.Set(capi.Render.CurrentModelviewMatrix).Translate((float)x, (float)y, 20f).RotateZ((float)angle).Scale((float)length, (float)wide, 1f);
            shader.UniformMatrix("modelViewMatrix", matrix.Values);
            capi.Render.RenderMesh(mesh);
        }

        void Prepare(ICoreClientAPI capi)
        {
            bar ??= capi.Render.UploadMesh(Flat((0, -0.5f), (1, -0.5f), (1, 0.5f), (0, 0.5f)));
            tip ??= capi.Render.UploadMesh(Flat((0, -0.5f), (1, 0), (0, 0.5f)));
            var shader = capi.Render.CurrentActiveShader;
            shader.Uniform("extraGlow", 0);
            shader.Uniform("applyColor", 0);
            shader.Uniform("noTexture", 1f);
            shader.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
            capi.Render.GlToggleBlend(true);
        }

        static MeshData Flat(params (float X, float Y)[] corners)
        {
            var mesh = new MeshData(4, 6, withNormals: false, withUv: true, withRgba: true, withFlags: false);
            foreach (var (x, y) in corners) mesh.AddVertex(x, y, 0, x, y, ColorUtil.WhiteArgb);
            for (int i = 2; i < corners.Length; i++) mesh.AddIndices(new[] { 0, i - 1, i });
            return mesh;
        }

        public void Dispose()
        {
            bar?.Dispose();
            tip?.Dispose();
            (bar, tip) = (null, null);
        }
    }
}
