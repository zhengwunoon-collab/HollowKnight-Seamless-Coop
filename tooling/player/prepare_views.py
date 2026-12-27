"""Index locally installed scenery for the read-only M22 camera.
The index stays on this computer. Never include derived data in a distribution.
"""
import sys
import gc
from tempfile import TemporaryDirectory
import argparse
import hashlib
import json
import re
from pathlib import Path
from functools import lru_cache
from struct import pack, unpack_from
import time

import ctypes as ffi
import UnityPy


def key(text):
    h = 2166136261
    for c in text:
        h = ((h ^ ord(c)) * 16777619) & 0xffffffff
    return h


def sheet(tex):
    stream = tex.m_StreamData
    match = re.fullmatch(r"sharedassets([0-9]+)\.assets\.resS", stream.path)
    if stream.path != "resources.assets.resS" and not match:
        return
    if tex.m_TextureFormat not in (4, 12, 25) or stream.size != tex.m_Width * tex.m_Height * (4 if tex.m_TextureFormat == 4 else 1):
        return
    return pack("<iiqiii", int(match[1]) if match else -1, tex.m_TextureFormat, stream.offset, stream.size,
                tex.m_Width, tex.m_Height)


def local_schema(data, generator):
    """Read the installed game's metadata without loading a scene or executing its assemblies."""
    assets = next(iter(UnityPy.load(str(data / "globalgamemanagers.assets")).files.values()))
    api = ffi.CDLL(str(generator.resolve(strict=True)))

    def bind(name, result, *args):
        method = getattr(api, "TypeTreeGenerator_" + name)
        method.restype, method.argtypes = result, args
        return method

    ptr, text, number = ffi.c_void_p, ffi.c_char_p, ffi.c_int
    context = bind("init", ptr, text, text)(assets.unity_version.encode(), b"AssetsTools")
    load = bind("loadDLL", number, ptr, text, number)
    for name in ("mscorlib", "netstandard", "UnityEngine", "UnityEngine.CoreModule", "TeamCherry.TK2D",
                 "Assembly-CSharp", "UnityEngine.AudioModule", "PlayMaker"):
        assembly = data / "Managed" / (name + ".dll")
        raw = assembly.read_bytes()
        load(context, raw, len(raw))
    result = text()
    generate = bind("generateTreeNodesJson", number, ptr, text, text, ffi.POINTER(text))
    generate(context, b"TeamCherry.TK2D.dll", b"tk2dSpriteCollectionData", ffi.byref(result))
    if not result.value:
        raise ValueError("Unable to read installed TK2D metadata")
    sprites = json.loads(result.value)
    result = text()
    generate(context, b"Assembly-CSharp.dll", b"SceneManager", ffi.byref(result))
    return sprites, json.loads(result.value) if result.value else None


def poses(data, dest, schema):
    # The local TypeTreeGenerator schema is derived from this installation's
    # TeamCherry.TK2D.dll. No managed game code runs in this reader.
    from UnityPy.helpers.Tpk import get_typetree_node
    from UnityPy.helpers.TypeTreeNode import TypeTreeNode
    from UnityPy.enums import ClassIDType

    global_assets = next(iter(UnityPy.load(str(data / "globalgamemanagers.assets")).files.values()))
    script, = [o.path_id for o in global_assets.objects.values() if o.type.name == "MonoScript"
               and o.read().m_ClassName == "tk2dSpriteCollectionData"]
    node = TypeTreeNode.from_list(schema)
    node.m_Children[:0] = get_typetree_node(ClassIDType.MonoBehaviour, global_assets.version).m_Children
    known = {}
    # Persistent entities (including the personal Shade) also use the base
    # resources archive. Apply the same ambiguity and stream checks to both.
    for file in [data / "resources.assets", *sorted(data.glob("sharedassets*.assets"))]:
        source = next(iter(UnityPy.load(str(file)).files.values()))
        for obj in source.objects.values():
            if obj.type.name != "MonoBehaviour":
                continue
            file_id, path_id = unpack_from("<iq", obj.get_raw_data(), 16)
            if not file_id or path_id != script or source.externals[file_id-1].path != "globalgamemanagers.assets":
                continue
            item = obj.read_typetree(nodes=node)
            name = item["spriteCollectionName"]
            textures = item["textures"]
            if len(textures) != 1 or textures[0]["m_FileID"] or not textures[0]["m_PathID"]:
                continue
            meta = sheet(source.objects[textures[0]["m_PathID"]].read())
            if not meta:
                continue
            frames = []
            for frame in item["spriteDefinitions"]:
                verts = list(zip(frame["positions"], frame["uvs"]))
                idx = frame["indices"]
                frames.append(pack("<ii", len(verts), len(idx)) +
                              b"".join(pack("<4f", v["x"], v["y"], u["x"], u["y"]) for v, u in verts) +
                              pack(f"<{len(idx)}H", *idx))
            token = key(name)
            if token in known:
                # A name with multiple art sources is ambiguous. Never guess.
                (dest / f"{token}.pose").unlink(missing_ok=True)
                continue
            known[token] = name
            (dest / f"{token}.pose").write_bytes(meta + pack("<i", len(frames)) + b"".join(frames))
    print("local collections", len(known), "unique pose sets", len(list(dest.glob("*.pose"))))


def extract(data, dest, rooms, schema=None):
    @lru_cache(None)
    def asset(name):
        return next(iter(UnityPy.load(str(data / name)).files.values()))

    def deref(owner, ptr):
        if ptr.file_id:
            owner = asset(Path(owner.externals[ptr.file_id - 1].path).name)
        return owner, owner.objects[ptr.path_id].read()

    @lru_cache(None)
    def atlas(source, file_id, path_id):
        if file_id:
            source = asset(Path(source.externals[file_id - 1].path).name)
        entries = source.objects[path_id].read().m_RenderDataMap
        return source, {str(key): rd for key, rd in entries}

    @lru_cache(None)
    def geometry(source, sprite_id):
        sprite = source.objects[sprite_id].read()
        ptr = sprite.m_SpriteAtlas
        if ptr and ptr.path_id:
            owner, entries = atlas(source, ptr.file_id, ptr.path_id)
            render = entries[str(sprite.m_RenderDataKey)]
        else:
            owner, render = source, sprite.m_RD
            if not render.texture.path_id:
                return
        _, tex = deref(owner, render.texture)
        span = sheet(tex)
        rotation = (render.settingsRaw >> 2) & 15
        if not span or rotation > 3:
            return
        mesh = sprite.m_RD
        v = mesh.m_VertexData
        if (v.m_Channels[0].offset or v.m_Channels[0].format or
                v.m_Channels[0].dimension != 3 or any(c.dimension and c.stream == 0 for c in v.m_Channels[1:])):
            return
        uv = render.uvTransform
        verts = []
        buf = bytes(v.m_DataSize)
        for i in range(v.m_VertexCount):
            x, y = unpack_from("<ff", buf, 12 * i)
            # Atlas packing rotates/flips texture coordinates independently
            # of the renderer flip on the authored geometry.
            u, w = x * uv.x + uv.y, y * uv.z + uv.w
            rect = render.textureRect
            if rotation & 1:
                u = 2 * rect.x + rect.width - u
            if rotation & 2:
                w = 2 * rect.y + rect.height - w
            verts.append((x, y, u / tex.m_Width, w / tex.m_Height))
        idx = bytes(mesh.m_IndexBuffer)
        if len(idx) % 6 or not verts:
            return
        return span, verts, idx

    @lru_cache(None)
    def decoration(scene, script_file, script_id):
        if script_file:
            scene = asset(Path(scene.externals[script_file - 1].path).name)
        return script_id and scene.objects[script_id].read().m_ClassName in {
            "GrassCut", "GrassBehaviour", "GrassSpriteBehaviour", "TownGrass", "NonBouncer",
            "DustyPlatform", "PlayMakerCollisionEnter2D", "Breakable", "SetZRandom",
            "ParticleSystemCollisionLagFix", "PlayFromRandomFrameMecanim", "SetMaterialPropertyBlocks"
        }

    def backdrop(go, source):
        for part in go.m_Component:
            if part.component.type.name == "MonoBehaviour":
                script = part.component.deref().read_typetree(check_read=False, wrap=True).m_Script
                if not decoration(source, script.file_id, script.path_id):
                    return False
        return True

    build = next(o.read() for o in asset("globalgamemanagers").objects.values() if o.type.name == "BuildSettings")
    levels = {Path(path).stem: "level" + str(i) for i, path in enumerate(build.scenes)}
    dest.mkdir(parents=True, exist_ok=True)
    size = (data / "resources.assets.resS").stat().st_size
    manager = None
    if schema:
        sprites, scene_fields = schema
        poses(data, dest, sprites)
        if scene_fields:
            from UnityPy.helpers.Tpk import get_typetree_node
            from UnityPy.helpers.TypeTreeNode import TypeTreeNode
            from UnityPy.enums import ClassIDType
            manager = TypeTreeNode.from_list(scene_fields)
            manager.m_Children[:0] = get_typetree_node(ClassIDType.MonoBehaviour, asset("globalgamemanagers.assets").version).m_Children

    def knight_light(scene):
        # Local render data only. The native lamp colour varies by room.
        if manager:
            for obj in scene.objects.values():
                if obj.type.name != "GameObject":
                    continue
                go = obj.read()
                if go.m_Name != "_SceneManager":
                    continue
                for part in go.m_Component:
                    component = part.component
                    if component.type.name != "MonoBehaviour":
                        continue
                    script = component.deref().read_typetree(check_read=False, wrap=True).m_Script
                    if script.path_id and deref(scene, script)[1].m_ClassName == "SceneManager":
                        values = component.deref().read_typetree(nodes=manager, check_read=False)
                        color = values.get("heroLightColor")
                        if color:
                            return pack("<4f", *(color[c] for c in "rgba"))
                break
        return b""
    ordinary = {"Fungus", "Deepnest", "Crossroads", "City", "Mines", "Abyss", "Waterways",
                "Resting Grounds", "Cliffs", "Hive"}
    if not rooms:
        rooms = [Path(path).stem for path in build.scenes if Path(path).parts[-2] in ordinary
                 and re.fullmatch(r"[A-Za-z0-9_]+", Path(path).stem) and not path.endswith("_boss.unity")]
    for room_id, name in enumerate(rooms):
        if room_id % 8 == 0:
            decoration.cache_clear()
            geometry.cache_clear()
            atlas.cache_clear()
            asset.cache_clear()
            gc.collect()
        start = time.perf_counter()
        level = levels[name]
        scene = asset(level)
        pieces = []
        textures = {}
        for obj in scene.objects.values():
            if obj.type.name != "SpriteRenderer":
                continue
            renderer = obj.read()
            ref = renderer.m_Sprite
            if not renderer.m_Enabled or not ref.path_id:
                continue
            transforms = []
            go = renderer.m_GameObject.read()
            motion = pack("<Iff", 0, 0, 0)
            while go.m_IsActive:
                parts = {part.component.type.name for part in go.m_Component}
                # Only the authored sprite is baked, never an Animator, FSM,
                # collision shape or the platform's dust/impact behaviour.
                if "Rigidbody2D" not in parts and "MonoBehaviour" in parts and not backdrop(go, scene):
                    break
                tr = go.m_Component[0].component.read()
                pos, rot, scale = tr.m_LocalPosition, tr.m_LocalRotation, tr.m_LocalScale
                if "Rigidbody2D" in parts and not tr.m_Father.path_id:
                    motion = pack("<Iff", key(go.m_Name), pos.x, pos.y)
                transforms.append(pack("<10f", pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w, scale.x, scale.y, scale.z))
                if not tr.m_Father.path_id:
                    break
                go = tr.m_Father.read().m_GameObject.read()
            if not transforms or tr.m_Father.path_id:
                continue
            src = asset(Path(scene.externals[ref.file_id - 1].path).name) if ref.file_id else scene
            draw = geometry(src, ref.path_id)
            if not draw:
                continue
            c = renderer.m_Color
            tint = c.r, c.g, c.b, c.a
            flip_x, flip_y = renderer.m_FlipX, renderer.m_FlipY
            tex, verts, idx = draw
            tid = textures.setdefault(tex, len(textures))
            pieces.append(motion + pack("<ii4fi", tid, renderer.m_SortingOrder, *tint, len(transforms)) +
                          b"".join(reversed(transforms)) + pack("<ii", len(verts), len(idx) // 2) +
                          b"".join(pack("<4f", -x if flip_x else x, -y if flip_y else y, u, v)
                                   for x, y, u, v in verts) + idx)
        if not pieces or len(textures) > 64 or len(pieces) > 4096:
            continue
        path = dest / (name + ".view")
        with path.open("wb") as out:
            out.write(pack("<4sqii", b"M22B", size, len(textures), len(pieces)))
            for tex in textures:
                out.write(tex)
            out.writelines(pieces)
            out.write(knight_light(scene))
        print(name, level, len(pieces), len(textures), path.stat().st_size, round(time.perf_counter() - start, 3),
              hashlib.sha256((data / level).read_bytes()).hexdigest())


if __name__ == "__main__":
    args = argparse.ArgumentParser()
    args.add_argument("data", type=Path)
    args.add_argument("rooms", nargs="*")
    args.add_argument("--generator", type=Path, default=Path(__file__).resolve().parent / "TypeTreeGeneratorAPI.dll", help="Trusted TypeTreeGeneratorAPI library")
    args.add_argument("--output", type=Path)
    args.add_argument("--cache", type=Path, help="New local presentation cache, outside game data")
    options = args.parse_args()
    data = options.data.resolve(strict=True)
    if options.output:
        # Keep the directory and data together for transactional Setup rollback.
        # Never install Python, the reader, native assemblies or texture blobs.
        with TemporaryDirectory(dir=options.output.parent) as scratch:
            dest = Path(scratch)
            extract(data, dest, [], local_schema(data, options.generator))
            if not any(dest.glob('*.view')):
                args.error('No spectator rooms found')
            files = sorted(dest.iterdir())
            with options.output.open("xb") as out:
                out.write(pack("<4sI", b"M222", len(files)))
                for src in files:
                    name = src.name.encode("ascii")
                    out.write(pack("<B", len(name)) + name + pack("<i", src.stat().st_size))
                    out.write(src.read_bytes())
        sys.exit(0)
    dest = options.cache.resolve()
    if dest.exists() or dest.is_relative_to(data):
        args.error("select a new cache outside the game data")
    extract(data, dest, options.rooms, local_schema(data, options.generator))
