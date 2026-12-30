"""Headless Blender 5.0 converter: converts OBJ, FBX, or BLEND meshes (including skeletal rigs and actions)
into native Vintage Story cuboid JSON shapes, palette PNG textures, and keyframe animations.

Run inside Blender:
  blender --background --factory-startup --python blender_to_vs.py -- <source> <assets_dir> --modid <id> --kind block|item|entity --name <name>
"""
import argparse
import json
import math
import os
import re
import sys
from collections import defaultdict
from pathlib import Path

import bpy
from mathutils import Matrix, Vector
from mathutils.bvhtree import BVHTree

C_MAT = Matrix(((1.0, 0.0, 0.0), (0.0, 0.0, 1.0), (0.0, -1.0, 0.0)))
C_INV = C_MAT.inverted()


def to_vs_vec(v: Vector) -> Vector:
    return Vector((v.x, v.z, -v.y))


def vs_to_bl_vec(v: Vector) -> Vector:
    return Vector((v.x, -v.z, v.y))


def sanitize_name(raw: str) -> str:
    clean = re.sub(r"[^A-Za-z0-9_-]", "_", (raw or "part").strip())
    return clean or "part"


def linear_to_srgb_byte(c: float) -> int:
    c = max(0.0, min(1.0, float(c)))
    srgb = c * 12.92 if c <= 0.0031308 else 1.055 * (c ** (1.0 / 2.4)) - 0.055
    return max(0, min(255, int(round(srgb * 255.0))))


def resolve_source_file(source: Path) -> tuple[Path, list[str]]:
    """The model to convert, and the names of others of its kind beside it. What a Mac adds to a ZIP is no model."""
    if source.is_file():
        return source, []
    for ext in (".fbx", ".obj", ".blend"):
        hits = sorted(p for p in source.rglob(f"*{ext}") if "__MACOSX" not in p.parts and not p.name.startswith("._"))
        if hits:
            return hits[0], [p.name for p in hits[1:]]
    raise RuntimeError("There is no .fbx, .obj or .blend file in it.")


def load_scene(src: Path) -> None:
    ext = src.suffix.lower()
    if ext == ".blend":
        bpy.ops.wm.open_mainfile(filepath=str(src))
        return
    bpy.ops.object.select_all(action="SELECT")
    bpy.ops.object.delete(use_global=False)
    if ext == ".obj":
        bpy.ops.wm.obj_import(filepath=str(src))
    elif ext == ".fbx":
        bpy.ops.import_scene.fbx(filepath=str(src))
    else:
        raise RuntimeError(f"Unsupported 3D source extension '{ext}' (expected .obj, .fbx, or .blend).")


def extract_material_sampler(mat):
    """Returns (image_pixels, width, height, fallback_rgba) for a Blender material."""
    fallback = (180, 180, 180, 255)
    if mat is None:
        return None, 0, 0, fallback
    if hasattr(mat, "diffuse_color"):
        dc = mat.diffuse_color
        fallback = (
            linear_to_srgb_byte(dc[0]),
            linear_to_srgb_byte(dc[1]),
            linear_to_srgb_byte(dc[2]),
            255,
        )
    if not mat.use_nodes or not mat.node_tree:
        return None, 0, 0, fallback

    nodes = mat.node_tree.nodes
    tex_image = None
    bsdf = next((n for n in nodes if n.type == "BSDF_PRINCIPLED"), None)
    if bsdf is not None:
        base_in = bsdf.inputs.get("Base Color")
        if base_in is not None:
            if base_in.is_linked:
                src_node = base_in.links[0].from_node
                if src_node.type == "TEX_IMAGE" and getattr(src_node, "image", None) is not None:
                    tex_image = src_node.image
            elif hasattr(base_in, "default_value"):
                dv = base_in.default_value
                fallback = (
                    linear_to_srgb_byte(dv[0]),
                    linear_to_srgb_byte(dv[1]),
                    linear_to_srgb_byte(dv[2]),
                    255,
                )
    if tex_image is None:
        for n in nodes:
            if n.type == "TEX_IMAGE" and getattr(n, "image", None) is not None:
                tex_image = n.image
                break
    if tex_image is None or tex_image.size[0] <= 0 or tex_image.size[1] <= 0:
        return None, 0, 0, fallback

    w, h = tex_image.size[0], tex_image.size[1]
    pixels = list(tex_image.pixels[:])
    return pixels, w, h, fallback


def sample_material_color(sampler, u: float, v: float) -> tuple[int, int, int, int]:
    pixels, w, h, fallback = sampler
    if not pixels or w <= 0 or h <= 0:
        return fallback
    uu = u % 1.0
    vv = v % 1.0
    px = max(0, min(w - 1, int(uu * (w - 1) + 0.5)))
    py = max(0, min(h - 1, int(vv * (h - 1) + 0.5)))
    idx = (py * w + px) * 4
    r = max(0, min(255, int(round(pixels[idx] * 255.0))))
    g = max(0, min(255, int(round(pixels[idx + 1] * 255.0))))
    b = max(0, min(255, int(round(pixels[idx + 2] * 255.0))))
    return (r, g, b, 255)


def barycentric(p: Vector, a: Vector, b: Vector, c: Vector) -> tuple[float, float, float]:
    v0 = b - a
    v1 = c - a
    v2 = p - a
    d00 = v0.dot(v0)
    d01 = v0.dot(v1)
    d11 = v1.dot(v1)
    d20 = v2.dot(v0)
    d21 = v2.dot(v1)
    denom = d00 * d11 - d01 * d01
    if abs(denom) < 1e-12:
        return (1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0)
    v = (d11 * d20 - d01 * d21) / denom
    w = (d00 * d21 - d01 * d20) / denom
    u = 1.0 - v - w
    u = max(0.0, min(1.0, u))
    v = max(0.0, min(1.0, v))
    w = max(0.0, min(1.0, w))
    total = u + v + w
    return (u / total, v / total, w / total) if total > 0 else (1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0)


def collect_mesh_data(mesh_objs, arm_bone_names: set[str]):
    """Evaluates meshes in rest pose, producing triangles, BVHs, UVs, and vertex bone weights."""
    depsgraph = bpy.context.evaluated_depsgraph_get()
    entries = []
    all_vs_pts = []
    tri_total = 0

    for obj in mesh_objs:
        eval_obj = obj.evaluated_get(depsgraph)
        me = eval_obj.to_mesh()
        if not me or len(me.vertices) == 0:
            if me:
                eval_obj.to_mesh_clear()
            continue
        me.calc_loop_triangles()
        if len(me.loop_triangles) == 0:
            eval_obj.to_mesh_clear()
            continue

        mat_w = obj.matrix_world.copy()
        verts_w = [mat_w @ v.co for v in me.vertices]
        for vw in verts_w:
            all_vs_pts.append(to_vs_vec(vw))

        uv_data = me.uv_layers.active.data if me.uv_layers.active else None
        samplers = [extract_material_sampler(slot.material) for slot in obj.material_slots]
        if not samplers:
            samplers = [(None, 0, 0, (180, 180, 180, 255))]

        # Precompute per-vertex {bone_name: weight} restricted to real armature bones.
        group_names = {vg.index: vg.name for vg in obj.vertex_groups if vg.name in arm_bone_names}
        vert_weights = []
        if group_names:
            for v in me.vertices:
                bw = {}
                for g in v.groups:
                    bname = group_names.get(g.group)
                    if bname and g.weight > 0.0:
                        bw[bname] = bw.get(bname, 0.0) + g.weight
                vert_weights.append(bw)
        else:
            vert_weights = [{} for _ in me.vertices]

        bone_override = obj.parent_bone if (obj.parent_type == "BONE" and obj.parent_bone in arm_bone_names) else None

        tris = []
        bvh_polys = []
        for idx, lt in enumerate(me.loop_triangles):
            vi0, vi1, vi2 = lt.vertices[0], lt.vertices[1], lt.vertices[2]
            if uv_data is not None:
                uv0 = uv_data[lt.loops[0]].uv.copy()
                uv1 = uv_data[lt.loops[1]].uv.copy()
                uv2 = uv_data[lt.loops[2]].uv.copy()
            else:
                uv0 = uv1 = uv2 = Vector((0.5, 0.5))
            mi = lt.material_index if 0 <= lt.material_index < len(samplers) else 0
            tris.append((vi0, vi1, vi2, uv0, uv1, uv2, mi))
            bvh_polys.append((vi0, vi1, vi2))

        bvh = BVHTree.FromPolygons(verts_w, bvh_polys, all_triangles=True)
        tri_total += len(tris)
        entries.append({
            "verts_w": verts_w,
            "vert_weights": vert_weights,
            "bone_override": bone_override,
            "samplers": samplers,
            "tris": tris,
            "bvh": bvh,
        })
        eval_obj.to_mesh_clear()

    return entries, all_vs_pts, tri_total


def sample_hit_info(entry, tri_idx: int, hit_w: Vector, fallback_bone: str):
    vi0, vi1, vi2, uv0, uv1, uv2, mi = entry["tris"][tri_idx]
    verts_w = entry["verts_w"]
    w0, w1, w2 = barycentric(hit_w, verts_w[vi0], verts_w[vi1], verts_w[vi2])
    u = w0 * uv0[0] + w1 * uv1[0] + w2 * uv2[0]
    v = w0 * uv0[1] + w1 * uv1[1] + w2 * uv2[1]
    rgba = sample_material_color(entry["samplers"][mi], u, v)

    bone = entry["bone_override"]
    if bone is None:
        vw = entry["vert_weights"]
        combined = {}
        for vi, wt in ((vi0, w0), (vi1, w1), (vi2, w2)):
            for bname, bw in vw[vi].items():
                combined[bname] = combined.get(bname, 0.0) + bw * wt
        if combined:
            bone = max(combined.items(), key=lambda kv: kv[1])[0]
        else:
            bone = fallback_bone
    return bone, rgba


def voxelize_meshes(entries, bmin_vs: Vector, bmax_vs: Vector, scale: float, offset: Vector, resolution: int, fallback_bone: str):
    step = (max(bmax_vs[i] - bmin_vs[i] for i in range(3)) * scale) / max(6, min(24, resolution))
    g0 = bmin_vs * scale + offset
    nx = max(1, min(28, int(math.ceil((bmax_vs.x - bmin_vs.x) * scale / step))))
    ny = max(1, min(28, int(math.ceil((bmax_vs.y - bmin_vs.y) * scale / step))))
    nz = max(1, min(28, int(math.ceil((bmax_vs.z - bmin_vs.z) * scale / step))))

    candidates = set()
    # 1) Sample triangle surfaces densely into voxel grid cells so thin geometry is never skipped.
    for entry in entries:
        vw = entry["verts_w"]
        for vi0, vi1, vi2, *_ in entry["tris"]:
            a_vs = to_vs_vec(vw[vi0]) * scale + offset
            b_vs = to_vs_vec(vw[vi1]) * scale + offset
            c_vs = to_vs_vec(vw[vi2]) * scale + offset
            e_len = max((b_vs - a_vs).length, (c_vs - a_vs).length, (c_vs - b_vs).length)
            steps = max(1, min(16, int(math.ceil(e_len / (0.45 * step)))))
            for iu in range(steps + 1):
                for iv in range(steps + 1 - iu):
                    fu = iu / steps
                    fv = iv / steps
                    p = a_vs + (b_vs - a_vs) * fu + (c_vs - a_vs) * fv
                    ix = max(0, min(nx - 1, int(math.floor((p.x - g0.x) / step))))
                    iy = max(0, min(ny - 1, int(math.floor((p.y - g0.y) / step))))
                    iz = max(0, min(nz - 1, int(math.floor((p.z - g0.z) / step))))
                    candidates.add((ix, iy, iz))

    # 2) Expand 1-cell shell neighborhood with max_dist filter so boundaries remain crisp and contiguous.
    expanded = set(candidates)
    for ix, iy, iz in candidates:
        for dx, dy, dz in ((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)):
            qx, qy, qz = ix + dx, iy + dy, iz + dz
            if 0 <= qx < nx and 0 <= qy < ny and 0 <= qz < nz:
                expanded.add((qx, qy, qz))

    max_dist_bl = (0.72 * step) / scale
    voxels = {}
    for ix, iy, iz in expanded:
        center_vs = Vector((g0.x + (ix + 0.5) * step, g0.y + (iy + 0.5) * step, g0.z + (iz + 0.5) * step))
        center_bl = vs_to_bl_vec((center_vs - offset) / scale)
        best_entry = None
        best_loc = None
        best_idx = -1
        best_dist = max_dist_bl
        for entry in entries:
            loc, _, face_idx, dist = entry["bvh"].find_nearest(center_bl, max_dist_bl)
            if loc is not None and dist <= best_dist:
                best_dist = dist
                best_entry = entry
                best_loc = loc
                best_idx = face_idx
        if best_entry is not None:
            voxels[(ix, iy, iz)] = sample_hit_info(best_entry, best_idx, best_loc, fallback_bone)

    return voxels, g0, step, (nx, ny, nz)


def greedy_merge(voxels: dict, g0: Vector, step: float, dims: tuple[int, int, int]):
    """Merges contiguous same-bone/same-quantized-color voxels into crisp 3D boxes."""
    nx, ny, nz = dims
    result = []
    for quant in (18, 32, 56, 85):
        keyed = {}
        for pos, (bone, rgba) in voxels.items():
            qr = min(255, (rgba[0] // quant) * quant + quant // 2)
            qg = min(255, (rgba[1] // quant) * quant + quant // 2)
            qb = min(255, (rgba[2] // quant) * quant + quant // 2)
            keyed[pos] = (bone, (qr, qg, qb, 255), rgba)

        visited = set()
        boxes = []
        for iz in range(nz):
            for iy in range(ny):
                for ix in range(nx):
                    p = (ix, iy, iz)
                    if p in visited or p not in keyed:
                        continue
                    bone, qrgba, _ = keyed[p]

                    def match(x, y, z):
                        pt = (x, y, z)
                        if pt in visited or pt not in keyed:
                            return False
                        return keyed[pt][0] == bone and keyed[pt][1] == qrgba

                    ex = ix + 1
                    while ex < nx and match(ex, iy, iz):
                        ex += 1

                    ey = iy + 1
                    while ey < ny and all(match(x, ey, iz) for x in range(ix, ex)):
                        ey += 1

                    ez = iz + 1
                    while ez < nz and all(match(x, y, ez) for y in range(iy, ey) for x in range(ix, ex)):
                        ez += 1

                    sum_r = sum_g = sum_b = cnt = 0
                    for z in range(iz, ez):
                        for y in range(iy, ey):
                            for x in range(ix, ex):
                                visited.add((x, y, z))
                                r0, g0c, b0, _ = keyed[(x, y, z)][2]
                                sum_r += r0
                                sum_g += g0c
                                sum_b += b0
                                cnt += 1
                    avg_rgba = (sum_r // cnt, sum_g // cnt, sum_b // cnt, 255)
                    cmin = Vector((g0.x + ix * step, g0.y + iy * step, g0.z + iz * step))
                    cmax = Vector((g0.x + ex * step, g0.y + ey * step, g0.z + ez * step))
                    boxes.append((bone, cmin, cmax, avg_rgba))
        result = boxes
        if len(boxes) <= 260:
            break
    return result


def build_palette_texture(boxes, tex_path: Path, min_size: int):
    unique_colors = []
    color_idx = {}
    for _, _, _, rgba in boxes:
        if rgba not in color_idx:
            color_idx[rgba] = len(unique_colors)
            unique_colors.append(rgba)
    if not unique_colors:
        unique_colors.append((180, 180, 180, 255))
        color_idx[unique_colors[0]] = 0

    cell = 4
    cols_needed = max(1, int(math.ceil(math.sqrt(len(unique_colors)))))
    tex_dim = max(16, min(512, min_size))
    while (tex_dim // cell) * (tex_dim // cell) < len(unique_colors) and tex_dim < 512:
        tex_dim *= 2
    cols = tex_dim // cell

    buf = [0.0] * (tex_dim * tex_dim * 4)
    uv_map = {}
    for idx, rgba in enumerate(unique_colors):
        col = idx % cols
        row_top = idx // cols
        px0 = col * cell
        py0_top = row_top * cell
        rf, gf, bf, af = rgba[0] / 255.0, rgba[1] / 255.0, rgba[2] / 255.0, rgba[3] / 255.0
        for dy in range(cell):
            y_bl = tex_dim - 1 - (py0_top + dy)
            for dx in range(cell):
                base = (y_bl * tex_dim + px0 + dx) * 4
                buf[base] = rf
                buf[base + 1] = gf
                buf[base + 2] = bf
                buf[base + 3] = af
        uv_map[rgba] = [px0 + 1, py0_top + 1, px0 + cell - 1, py0_top + cell - 1]

    tex_path.parent.mkdir(parents=True, exist_ok=True)
    img = bpy.data.images.new(name=f"vslive_palette_{tex_path.stem}", width=tex_dim, height=tex_dim, alpha=True)
    img.pixels.foreach_set(buf)
    img.filepath_raw = str(tex_path)
    img.file_format = "PNG"
    img.save()
    return tex_dim, tex_dim, uv_map


def make_cuboid_element(idx: int, cmin: Vector, cmax: Vector, parent_vs: Vector, tex_key: str, uv: list[int]):
    return {
        "name": f"Cube{idx}",
        "from": [round(cmin[i] - parent_vs[i], 3) for i in range(3)],
        "to": [round(cmax[i] - parent_vs[i], 3) for i in range(3)],
        "faces": {
            face: {"texture": f"#{tex_key}", "uv": uv}
            for face in ("north", "east", "south", "west", "up", "down")
        },
    }


def moves_bones(act, arm) -> bool:
    """Whether an action is about bones of this skeleton. A file can hold those of a camera or of another skeleton, too."""
    curves = list(getattr(act, "fcurves", None) or ())
    for layer in getattr(act, "layers", None) or ():
        curves += [curve for strip in layer.strips for bag in strip.channelbags for curve in bag.fcurves]
    names = {name for curve in curves for name in re.findall(r'pose\.bones\["(.+?)"\]', curve.data_path)}
    return any(bone.name in names for bone in arm.data.bones)


OTHER_MOVES = {"idle", "stand", "standing", "breath", "breathing", "attack", "bite", "hurt", "hit", "die", "dying", "death", "dead", "sit", "sitting", "sleep", "sleeping",
               "eat", "eating", "graze", "grazing", "drink", "jump", "fly", "flying", "swim", "swimming", "pose", "roar", "howl", "look", "turn", "dance"}


def words(name: str) -> set[str]:
    """The words of a movement's name, also of "GoatWalking_01" and "creature|Take 001"."""
    found = {w.lower() for w in re.findall(r"[A-Z]?[a-z]+|[A-Z]+", name)}
    return found | ({"walk"} if found & {"walking", "walks", "walkcycle"} else set()) | ({"run"} if found & {"running", "runs", "runcycle"} else set())


def name_the_walk(animations) -> None:
    """The walk of a file with one movement that has no telling name, as "mixamo.com", and no way forwards in any walk: the
    game moves the creature itself, so one that also moves in its shape slides, and jumps back at every step."""
    if len(animations) == 1 and animations[0]["code"] != "walk" and not words(animations[0]["name"]) & OTHER_MOVES:
        animations[0]["name"] = animations[0]["code"] = "walk"
    for walk in (a for a in animations if re.fullmatch(r"(walk|run)(_\d+)?", a["code"])):
        frames = walk["keyframes"]
        first, last = frames[0]["elements"], frames[-1]["elements"]
        for bone in first.keys() & last.keys():
            for way in ("offsetX", "offsetZ"):
                drift = last[bone].get(way, 0) - first[bone].get(way, 0)
                if drift:
                    for k in frames:
                        k["elements"][bone][way] = round(k["elements"][bone].get(way, 0) - drift * k["frame"] / max(1, frames[-1]["frame"]), 3)


def extract_animations(arm, scale: float, name_map: dict[str, str]):
    actions = sorted((act for act in bpy.data.actions if moves_bones(act, arm)), key=lambda act: "walk" not in words(act.name))
    if not actions:
        return []

    arm.data.pose_position = "POSE"
    arm_mat3 = arm.matrix_world.to_3x3()
    arm_rot = arm_mat3.normalized()
    arm_rot_inv = arm_rot.inverted()
    rest_mats = {b.name: b.matrix_local.copy() for b in arm.data.bones}
    if arm.animation_data is None:
        arm.animation_data_create()

    animations = []
    used_codes = set()
    scene = bpy.context.scene
    view_layer = bpy.context.view_layer

    for act in actions:
        f0, f1 = int(round(act.frame_range[0])), int(round(act.frame_range[1]))
        if f1 <= f0:
            continue
        arm.animation_data.action = act
        if hasattr(act, "slots") and len(act.slots) > 0:
            try:
                preferred = next((s for s in act.slots if getattr(s, "id_type", None) == "OBJECT" and s.name == arm.name), None)
                if preferred is None:
                    preferred = next((s for s in act.slots if getattr(s, "id_type", None) == "OBJECT"), act.slots[0])
                arm.animation_data.action_slot = preferred
            except Exception:
                pass

        # The game's own names for what a creature does by itself. A file with a walk and a run keeps the run beside it.
        raw_lower, said = act.name.lower(), words(act.name)
        if "walk" in said or "walk" in raw_lower or "run" in said and "walk" not in used_codes:
            code = "walk"
        elif "run" in said:
            code = "run"
        elif "idle" in raw_lower:
            code = "idle"
        elif said & {"hurt", "hit"}:
            code = "hurt"
        elif said & {"die", "dying", "death"}:
            code = "die"
        else:
            code = re.sub(r"[^a-z0-9_]+", "_", raw_lower).strip("_") or "anim"
        base_code = code
        suffix = 2
        while code in used_codes:
            code = f"{base_code}_{suffix}"
            suffix += 1
        used_codes.add(code)

        span = f1 - f0 + 1
        qty = max(8, min(48, span))
        sample_count = min(10, qty)
        raw_frames = sorted({int(round(f0 + (f1 - f0) * k / max(1, sample_count - 1))) for k in range(sample_count)})

        sampled_frames = []
        bones_with_rot = set()
        bones_with_off = set()
        for rf in raw_frames:
            scene.frame_set(rf)
            view_layer.update()
            vs_frame = int(round((rf - f0) * (qty - 1) / max(1, f1 - f0)))
            frame_rot = {}
            frame_off = {}
            for bone in arm.data.bones:
                pb = arm.pose.bones.get(bone.name)
                if pb is None:
                    continue
                t_b = pb.matrix @ rest_mats[bone.name].inverted()
                if bone.parent is not None:
                    p_pb = arm.pose.bones.get(bone.parent.name)
                    t_p = (p_pb.matrix @ rest_mats[bone.parent.name].inverted()) if p_pb else Matrix.Identity(4)
                    d_arm = t_p.inverted() @ t_b
                else:
                    d_arm = t_b

                # Rotate matrix delta into VS space; VS Mat4f.RotateByXYZ matches Blender 'ZYX' Euler order.
                d_vs = C_MAT @ (arm_rot @ d_arm.to_3x3() @ arm_rot_inv) @ C_INV
                euler = d_vs.to_euler("ZYX")
                rx, ry, rz = (math.degrees(euler.x), math.degrees(euler.y), math.degrees(euler.z))
                b_out = name_map[bone.name]
                if abs(rx) > 0.25 or abs(ry) > 0.25 or abs(rz) > 0.25:
                    bones_with_rot.add(b_out)
                    frame_rot[b_out] = (round(rx, 2), round(ry, 2), round(rz, 2))
                # Hips go up and down in a walk, and in most files they hang on a root bone that stands still.
                head = rest_mats[bone.name].translation
                off_vs = (C_MAT @ (arm_mat3 @ (d_arm @ head - head))) * scale
                if off_vs.length > 0.05:
                    bones_with_off.add(b_out)
                    frame_off[b_out] = (round(off_vs.x, 3), round(off_vs.y, 3), round(off_vs.z, 3))
            sampled_frames.append((vs_frame, frame_rot, frame_off))

        active_bones = sorted(bones_with_rot | bones_with_off)
        keyframes = []
        for vs_frame, frame_rot, frame_off in sampled_frames:
            elements = {}
            for b_out in active_bones:
                entry = {}
                if b_out in bones_with_rot:
                    rx, ry, rz = frame_rot.get(b_out, (0.0, 0.0, 0.0))
                    entry["rotationX"] = rx
                    entry["rotationY"] = ry
                    entry["rotationZ"] = rz
                if b_out in bones_with_off:
                    ox, oy, oz = frame_off.get(b_out, (0.0, 0.0, 0.0))
                    entry["offsetX"] = ox
                    entry["offsetY"] = oy
                    entry["offsetZ"] = oz
                elements[b_out] = entry
            keyframes.append({"frame": vs_frame, "elements": elements})

        if all(k["elements"] == keyframes[0]["elements"] for k in keyframes):
            continue                               # a pose, not a movement
        on_end = "Hold" if code == "die" else ("Stop" if code == "hurt" else "Repeat")
        animations.append({
            "name": code,
            "code": code,
            "version": 1,
            "quantityframes": qty,
            "onActivityStopped": "EaseOut",
            "onAnimationEnd": on_end,
            "keyframes": keyframes,
        })
    name_the_walk(animations)
    return animations


# A creature's own walk. It is made from the shape alone, from the little cubes the model is cut into. Bones that a
# program made for a body it did not understand lie anywhere, and every movement built on them bends the body.

def mirrored_share(cells, axis: int) -> float:
    """How much of the shape is the same when it is mirrored across its middle on this axis."""
    middle = 2 * sum(p[axis] for p in cells) / len(cells)
    best = 0.0
    for twice in {math.floor(middle), math.ceil(middle)}:
        same = sum(tuple(twice - v if i == axis else v for i, v in enumerate(p)) in cells for p in cells)
        best = max(best, same / len(cells))
    return best


def which_way(cells) -> int:
    """By how many quarters a creature is turned to look to -X, as the game's own do. Its left and right are alike, so the
    shape tells along which line it looks. Where on it the head is, no shape tells: a cow that grazes has it below its back.
    There it goes by habit: a model by Tripo looks to +X in Blender, and one from most other programs to -Y."""
    long = [max(p[i] for p in cells) - min(p[i] for p in cells) + 1 for i in range(3)]
    x, z = mirrored_share(cells, 0), mirrored_share(cells, 2)
    if abs(x - z) < 0.03:                          # alike in both. A car and a snake look along their longer side, a person across it
        return 2 if (long[0] > long[2]) == (long[1] < max(long[0], long[2])) else 3
    return 2 if z > x else 3


def turn_scene(quarter: int) -> None:
    """Turns everything around the upright axis, by quarters, seen from above against the clock."""
    holder = bpy.data.objects.new("vs-live-front", None)
    bpy.context.scene.collection.objects.link(holder)
    for o in [o for o in bpy.context.scene.objects if o.parent is None and o is not holder]:
        o.parent = holder
    holder.rotation_euler = (0, 0, quarter * math.pi / 2)
    bpy.context.view_layer.update()


def skeleton_fits(arm, low, high) -> bool:
    """Whether the joints reach along the body. Rigs that a program made can sit in one small spot inside a large body.
    Only where bones begin is counted: a file does not say where the last ones end, so Blender makes that up."""
    if len(arm.data.bones) < 6:
        return True
    joints = [to_vs_vec(arm.matrix_world @ bone.head_local) for bone in arm.data.bones]
    axis = max(range(3), key=lambda i: high[i] - low[i])
    return max(p[axis] for p in joints) - min(p[axis] for p in joints) >= 0.45 * (high[axis] - low[axis])


def find_legs(cells):
    """[set of cells], one for each leg, left and right in turn: what stands on the ground, upwards until it grows together
    with the rest."""
    high = max(p[1] for p in cells) + 1
    layer = defaultdict(set)
    for x, y, z in cells:
        layer[y].add((x, z))

    def pieces(flat):
        left, found = set(flat), []
        while left:
            todo, piece = [left.pop()], set()
            while todo:
                x, z = todo.pop()
                piece.add((x, z))
                for q in [(x + dx, z + dz) for dx in (-1, 0, 1) for dz in (-1, 0, 1)]:
                    if q in left:
                        left.remove(q)
                        todo.append(q)
            found.append(piece)
        return sorted(found, key=len, reverse=True)

    long = max(p[0] for p in cells) - min(p[0] for p in cells) + 1
    broad = max(p[2] for p in cells) - min(p[2] for p in cells) + 1
    middle = sum(p[2] for p in cells) / len(cells)
    mean = lambda piece, i: sum(p[i] for p in piece) / len(piece)      # noqa: E731

    def pairs(apart):
        """Feet come in twos, one left and one right of the middle. What stands alone is a tail."""
        left = [p for p in apart if mean(p, 1) > middle]
        right, both = [p for p in apart if mean(p, 1) <= middle], []
        for foot in left:
            other = min(right, key=lambda p: abs(mean(p, 0) - mean(foot, 0)), default=None)
            if other and abs(mean(other, 0) - mean(foot, 0)) <= 0.25 * long and 0.3 < len(other) / len(foot) < 3.4:
                right.remove(other)
                both += [foot, other]
        return both

    def halves(piece):
        """Two slim legs side by side can grow together in cubes this large. Such a piece is as wide as the body and short."""
        wide = max(p[1] for p in piece) - min(p[1] for p in piece) + 1
        deep = max(p[0] for p in piece) - min(p[0] for p in piece) + 1
        under = abs(mean(piece, 1) - middle) <= 0.1 * broad + 0.5
        if not (wide >= 0.6 * broad and deep <= 0.35 * long or under and wide >= 1.3 * deep):      # or a person's, with arms beside them
            return [piece]
        return [h for h in ({p for p in piece if p[1] > middle + 0.4}, {p for p in piece if p[1] < middle - 0.4}) if h]

    # The layer near the ground where most feet stand apart: soles are not all at one height.
    best = []
    for y in range(max(1, round(0.2 * high))):
        ground = sorted(pieces(layer[y])[:9], key=lambda p: mean(p, 0))
        feet = max(pairs(ground), pairs([half for p in ground for half in halves(p)]), key=len)
        if len(feet) > len(best):
            best, start = feet, y
    if not best:
        return []
    legs = [{(x, start, z) for x, z in foot} for foot in best]
    for leg, foot in zip(legs, best):
        for y in range(start - 1, -1, -1):        # down to the sole
            leg |= {(x, y, z) for x, z in layer[y] if any((x + dx, z + dz) in foot for dx in (-1, 0, 1) for dz in (-1, 0, 1))}
    fronts, going = [set(foot) for foot in best], [True] * len(best)
    for y in range(start + 1, round(0.55 * high)):
        whole = pieces(layer[y])
        for i, foot in enumerate(best):
            if not going[i]:
                continue
            piece = next((p for p in whole if p & fronts[i]), None)
            other = i ^ 1                          # the feet come in pairs
            if piece and piece & fronts[other] and not any(j not in (i, other) and piece & fronts[j] for j in range(len(best))) and len(piece) <= 1.4 * (len(foot) + len(best[other])):
                side = 1 if mean(foot, 1) > middle else -1             # two legs that touch, and no body yet
                piece = {p for p in piece if side * (p[1] - middle) > 0.4} or None
            shared = piece is None or any(j != i and piece & fronts[j] for j in range(len(best)))
            if shared or len(piece) > 1.8 * len(foot) + 2:
                going[i] = False
                continue
            legs[i] |= {(x, y, z) for x, z in piece}
            fronts[i] = piece
    # A round body hides its legs. Such a leg takes a piece of the body along, or nobody would see it step.
    least = round(0.18 * high)
    for leg, foot in zip(legs, best):
        if max(p[1] for p in leg) + 1 < least:
            leg |= {(x, y, z) for x, z in foot for y in range(start, least) if (x, y, z) in cells}
    return legs


def own_parts(voxels, grid, fine, fine_grid):
    """Names every cube by the part it belongs to: (cubes, {part: its pivot}, {leg: the points of its underside, from its pivot}).

    The legs are looked for in cubes of the finest size, or the size a person chose would decide whether there are any."""
    legs = find_legs(set(fine))
    (f0, f_step), (g0, step) = fine_grid, grid
    low, high = ([f0[i] + f_step * (pick(p[i] for p in fine) + more) for i in range(3)] for pick, more in ((min, 0), (max, 1)))
    middle = [f0[i] + f_step * (sum(p[i] for p in fine) / len(fine) + 0.5) for i in range(3)]
    parts, names, soles, rows = {}, {}, {}, {}
    ahead = sorted(range(len(legs) // 2), key=lambda k: sum(p[0] for leg in legs[2 * k:2 * k + 2] for p in leg) / sum(map(len, legs[2 * k:2 * k + 2])))
    for i, leg in enumerate(legs):
        at = [f0[k] + f_step * (sum(p[k] for p in leg) / len(leg) + 0.5) for k in (0, 2)]
        row = ahead.index(i // 2)
        name = ("" if len(legs) == 2 else "Front" if row == 0 else "Back" if row == len(ahead) - 1 else f"Middle{row if len(ahead) > 3 else ''}") + ("Left" if at[1] > middle[2] else "Right") + "Leg"
        rows[name] = row
        parts[name] = (at[0], f0[1] + f_step * (max(p[1] for p in leg) + 1), at[1])
        names.update({p: name for p in leg})
    cubes, shares = {}, defaultdict(dict)

    def fine_ones(p, i):
        start, end = (math.floor((g0[i] + v * step - f0[i]) / f_step + 0.5) for v in (p[i], p[i] + 1))
        return range(start, max(end, start + 1))

    for p, (_, rgba) in voxels.items():
        # The part that fills most of this cube.
        votes = defaultdict(int)
        for q in ((x, y, z) for x in fine_ones(p, 0) for y in fine_ones(p, 1) for z in fine_ones(p, 2)):
            if q in fine:
                votes[names.get(q, "Body")] += 1
        for name, count in votes.items():
            shares[name][p] = count
        cubes[p] = (max(votes, key=votes.get) if votes else "Body", rgba)
    for name in parts:
        if all(part != name for part, _ in cubes.values()):       # a slim leg fills no cube of this size: it gets those it is in
            for p in shares[name]:
                cubes[p] = (name, cubes[p][1])
    if any(all(part != name for part, _ in cubes.values()) for name in parts):   # two legs in one cube: they stay with the body
        parts, cubes = {}, {p: ("Body", rgba) for p, (_, rgba) in cubes.items()}
    for name in parts:
        mine = [p for p, (part, _) in cubes.items() if part == name]
        soles[name] = {(g0[0] + (p[0] + side) * step - parts[name][0], g0[1] + p[1] * step - parts[name][1]) for p in mine for side in (0, 1)}
    parts["Body"] = (middle[0], min((p[1] for p in parts.values()), default=low[1] + 0.25 * (high[1] - low[1])), middle[2])
    return cubes, parts, soles, rows, [high[i] - low[i] for i in range(3)]


def own_motion(parts, soles, rows, size):
    """A walk and an idle for these parts. The creature looks to -X, so its legs swing around Z.

    Legs swing in turn. The hips go up and down so that the lowest foot is on the ground in every moment, and a body on two
    legs rolls over the one it stands on: the rounder, the more."""
    legs = {name: at for name, at in parts.items() if name != "Body"}
    phase = {name: math.pi * (rows[name] + ("Left" in name)) for name in legs}
    two = len(legs) <= 2
    swing = 30.0 if legs and max(at[1] for at in legs.values()) < 0.25 * size[1] else 24.0
    roll = min(6.0, 2 + 4 * size[2] / size[1]) if two else 1.5

    def moved(x=0.0, y=0.0, z=0.0, up=None):
        turn = {"rotationX": round(x, 2), "rotationY": round(y, 2), "rotationZ": round(z, 2)}
        return turn if up is None else {**turn, "offsetX": 0.0, "offsetY": round(up, 3), "offsetZ": 0.0}

    def walking(t):
        elements, lowest = {}, []
        for name, at in legs.items():
            angle, up = -swing * math.sin(t + phase[name]), 0.3 * at[1] * max(0.0, math.cos(t + phase[name]))   # ahead is a negative turn
            elements[name] = moved(z=angle, up=up)
            turn = math.radians(angle)
            lowest.append(at[1] + up + min(y * math.cos(turn) + x * math.sin(turn) for x, y in soles[name]))
        elements["Hips"] = moved(up=-min(lowest))
        elements["Body"] = moved(x=roll * math.sin(t + math.pi / 2), y=3 * math.sin(t) if two else 0)
        return elements

    def resting(t):
        return {"Body": moved(x=0.8 * math.sin(t), up=0.01 * size[1] * (math.cos(t) - 1))}

    def frames(length, steps, pose):
        return [{"frame": round(i * (length - 1) / steps), "elements": pose(2 * math.pi * i / steps)} for i in range(steps + 1)]

    common = {"version": 1, "onActivityStopped": "EaseOut", "onAnimationEnd": "Repeat"}
    made = [{"name": "idle", "code": "idle", **common, "quantityframes": 90, "keyframes": frames(90, 4, resting)}]
    if legs:
        made.insert(0, {"name": "walk", "code": "walk", **common, "quantityframes": 32, "keyframes": frames(32, 8, walking)})
    return made


def main():
    argv = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Convert 3D model inside Blender 5.0 to native VS cuboid JSON + palette PNG.")
    ap.add_argument("source", type=Path)
    ap.add_argument("assets", type=Path)
    ap.add_argument("--modid", required=True)
    ap.add_argument("--kind", choices=["block", "item", "entity"], required=True)
    ap.add_argument("--name", required=True)
    ap.add_argument("--size", type=float, default=1.0)
    ap.add_argument("--texture", type=int, default=128)
    ap.add_argument("--resolution", type=int, default=14)
    ap.add_argument("--floor", action="store_true")
    ap.add_argument("--motion", choices=["file", "own"], default=None, help="a creature's movement: the file's, or one made for its body")
    ap.add_argument("--turn", choices=["auto", "0", "90", "180", "270"], default="auto", help="turned by this much, seen from above against the clock; auto: a creature looks where it walks")
    ap.add_argument("--summary", type=Path, default=None)
    a = ap.parse_args(argv)

    src_file, a.others = resolve_source_file(a.source.resolve())
    load_scene(src_file)
    a.turned = None
    convert(a, src_file)


def convert(a, src_file: Path) -> None:
    mesh_objs = [o for o in bpy.context.scene.objects if o.type == "MESH"]
    if not mesh_objs:
        raise RuntimeError(f"There is no body (mesh) in {src_file.name}.")

    arm_objs = [o for o in bpy.context.scene.objects if o.type == "ARMATURE" and len(o.data.bones) > 0]
    carried = lambda arm: sum(len(m.data.vertices) for m in mesh_objs if m.parent is arm or any(mod.type == "ARMATURE" and mod.object is arm for mod in m.modifiers))   # noqa: E731
    arm = max(arm_objs, key=lambda o: (carried(o), len(o.data.bones)), default=None)
    arm_bone_names = {b.name for b in arm.data.bones} if arm else set()
    root_bones = [b for b in arm.data.bones if b.parent is None] if arm else []
    fallback_bone = root_bones[0].name if root_bones else "Origin"

    if arm is not None:
        arm.data.pose_position = "REST"
        bpy.context.view_layer.update()

    entries, all_vs_pts, tri_total = collect_mesh_data(mesh_objs, arm_bone_names)
    if not entries or not all_vs_pts:
        raise RuntimeError(f"The body in {src_file.name} has no surface.")

    bmin_vs = Vector((min(p.x for p in all_vs_pts), min(p.y for p in all_vs_pts), min(p.z for p in all_vs_pts)))
    bmax_vs = Vector((max(p.x for p in all_vs_pts), max(p.y for p in all_vs_pts), max(p.z for p in all_vs_pts)))
    extent = max(bmax_vs.x - bmin_vs.x, bmax_vs.y - bmin_vs.y, bmax_vs.z - bmin_vs.z)
    if extent < 1e-6:
        raise RuntimeError(f"The body in {src_file.name} has no size: all its points lie in one place.")

    scale = (a.size * 16.0) / extent
    cx = 0.5 * (bmin_vs.x + bmax_vs.x)
    cy = 0.5 * (bmin_vs.y + bmax_vs.y)
    cz = 0.5 * (bmin_vs.z + bmax_vs.z)
    use_floor = a.floor or a.kind == "entity"
    offset = Vector((8.0 - cx * scale, -bmin_vs.y * scale if use_floor else 8.0 - cy * scale, 8.0 - cz * scale))

    voxels, g0, step, dims = voxelize_meshes(entries, bmin_vs, bmax_vs, scale, offset, a.resolution, fallback_bone)
    fine = None
    if voxels and a.kind == "entity":
        fine, fine0, fine_step, _ = voxelize_meshes(entries, bmin_vs, bmax_vs, scale, offset, 24, fallback_bone)
    if a.turned is None:
        a.turned = which_way(set(fine)) if a.turn == "auto" and fine else 0 if a.turn == "auto" else int(a.turn) // 90
        if a.turned:
            turn_scene(a.turned)
            return convert(a, src_file)
    if not voxels:
        raise RuntimeError(f"Voxelization produced 0 cuboids for {src_file}")

    name_map = {}
    used_bone_names = {"Origin"}
    for bone in arm.data.bones if arm is not None else ():
        s_name = sanitize_name(bone.name)
        cand = s_name
        suffix = 2
        while cand in used_bone_names:
            cand = f"{s_name}_{suffix}"
            suffix += 1
        used_bone_names.add(cand)
        name_map[bone.name] = cand
    animations = extract_animations(arm, scale, name_map) if arm is not None else []
    in_file = [anim["code"] for anim in animations]
    carries = len({bone for bone, _ in voxels.values()}) > 1          # a skeleton that no part of the body hangs on moves nothing
    fits = arm is None or skeleton_fits(arm, bmin_vs, bmax_vs) and (carries or len(arm.data.bones) < 6)
    own = a.kind == "entity" and (a.motion == "own" or a.motion is None and not ("walk" in in_file and fits))
    if own:
        voxels, parts, soles, rows, own_size = own_parts(voxels, (g0, step), fine, (fine0, fine_step))
    boxes = greedy_merge(voxels, g0, step, dims)
    tex_path = a.assets / "textures" / a.kind / f"{a.name}.png"
    tex_w, tex_h, uv_map = build_palette_texture(boxes, tex_path, a.texture)

    boxes_by_bone = defaultdict(list)
    for idx, (bname, cmin, cmax, rgba) in enumerate(boxes):
        boxes_by_bone[bname].append((idx, cmin, cmax, rgba))

    origin_vs = Vector((8.0, 0.0, 8.0))
    origin_children = []

    if own:
        place = {name: Vector(at) for name, at in parts.items()}
        hips = Vector((place["Body"].x, place["Body"].y, place["Body"].z))

        def part(name, at, parent, children):
            rel = [round(at[i] - parent[i], 3) for i in range(3)]
            return {"name": name, "from": rel, "to": rel, "rotationOrigin": rel, "faces": {}, "children": children}

        origin_children.append(part("Hips", hips, origin_vs, [
            part(name, at, hips, [make_cuboid_element(i, lo, hi, at, a.name, uv_map[rgba]) for i, lo, hi, rgba in boxes_by_bone.get(name, ())])
            for name, at in sorted(place.items())]))
    elif arm is not None:
        def build_bone_elem(bone, parent_origin_vs: Vector):
            head_vs = to_vs_vec(arm.matrix_world @ bone.head_local) * scale + offset
            rel = [round(head_vs[i] - parent_origin_vs[i], 3) for i in range(3)]
            children = []
            for c_idx, cmin, cmax, rgba in boxes_by_bone.get(bone.name, ()):
                children.append(make_cuboid_element(c_idx, cmin, cmax, head_vs, a.name, uv_map[rgba]))
            for child_bone in bone.children:
                children.append(build_bone_elem(child_bone, head_vs))
            return {
                "name": name_map[bone.name],
                "from": rel,
                "to": rel,
                "rotationOrigin": rel,
                "faces": {},
                "children": children,
            }

        for rb in root_bones:
            origin_children.append(build_bone_elem(rb, origin_vs))
        for c_idx, cmin, cmax, rgba in boxes_by_bone.get("Origin", ()):
            origin_children.append(make_cuboid_element(c_idx, cmin, cmax, origin_vs, a.name, uv_map[rgba]))
    else:
        for idx, (_, cmin, cmax, rgba) in enumerate(boxes):
            origin_children.append(make_cuboid_element(idx, cmin, cmax, origin_vs, a.name, uv_map[rgba]))

    center_ap = [{"code": "Center", "posX": "0.0", "posY": "0.0", "posZ": "0.0", "rotationX": "0.0", "rotationY": "0.0", "rotationZ": "0.0"}]
    origin_elem = {
        "name": "Origin",
        "from": [8.0, 0.0, 8.0],
        "to": [8.0, 0.0, 8.0],
        "rotationOrigin": [8.0, 0.0, 8.0],
        "faces": {},
        "children": origin_children,
    }
    if a.kind == "entity":
        if (own or arm is not None) and origin_children:
            origin_children[0]["attachmentpoints"] = center_ap
        else:
            origin_elem["attachmentpoints"] = [{"code": "Center", "posX": "0.0", "posY": str(round(0.5 * a.size * 16.0, 2)), "posZ": "0.0", "rotationX": "0.0", "rotationY": "0.0", "rotationZ": "0.0"}]

    if own:
        animations = own_motion(parts, soles, rows, own_size)
    shape_doc = {
        "editor": {"collapsedPaths": "", "allAngles": True, "entityTextureMode": False},
        "textureWidth": tex_w,
        "textureHeight": tex_h,
        "textureSizes": {a.name: [tex_w, tex_h]},
        "textures": {a.name: f"{a.modid}:{a.kind}/{a.name}"},
        "elements": [origin_elem],
    }
    if animations:
        shape_doc["animations"] = animations

    shape_path = a.assets / "shapes" / a.kind / f"{a.name}.json"
    shape_path.parent.mkdir(parents=True, exist_ok=True)
    shape_path.write_text(json.dumps(shape_doc, indent="\t") + "\n", encoding="utf-8", newline="\n")

    summary = {
        "ok": True,
        "format": "native",
        "kind": a.kind,
        "name": a.name,
        "shapePath": str(shape_path.resolve()),
        "texturePath": str(tex_path.resolve()),
        "stubPath": None,
        "cuboidCount": len(boxes),
        "boneCount": len(arm_bone_names),
        "animations": [anim["code"] for anim in animations],
        "motion": "own" if own else "file" if animations else None,
        "skeletonFits": fits,
        "inFile": in_file,
        "source": src_file.name,
        "others": a.others,
        "legs": len(parts) - 1 if own else None,
        "turned": a.turned * 90,
        "triangleCount": tri_total,
    }
    if a.summary is not None:
        a.summary.parent.mkdir(parents=True, exist_ok=True)
        a.summary.write_text(json.dumps(summary), encoding="utf-8")
    print("MODELS1_BLENDER_OK", json.dumps(summary))


if __name__ == "__main__":
    main()
