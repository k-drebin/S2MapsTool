import contextlib
import os
import posixpath
import re
import logging
import traceback
from time import time, sleep, strftime, gmtime
import sys
import addon_utils
import bpy
import json

logging.basicConfig(
    level=logging.DEBUG,
    format='%(levelname)s - %(message)s',
)
logger = logging.getLogger(__name__)

# map_name1111 = 'de_overpass'
# models_filepath = rf"D:\Games_Decompiled\CS2\maps\{map_name1111}\{map_name1111}_models.json"
# scale = 2.3
# game_decompiled_folder = r'D:\Games_Decompiled\CS2'

models_filepath = sys.argv[5]
scale = float(sys.argv[6])
game_decompiled_folder = sys.argv[7]

models_filepath = os.path.normpath(models_filepath)
game_decompiled_folder = os.path.normpath(game_decompiled_folder)

map_name = os.path.basename(models_filepath).replace('_models.json', '.fbx')
map_dirpath = os.path.join(os.path.dirname(models_filepath), 'fbx')
base_dir = os.path.dirname(models_filepath)

os.makedirs(base_dir, exist_ok=True)
os.makedirs(map_dirpath, exist_ok=True)

txt_path = os.path.join(base_dir, 'blender_time.txt')
log_path = os.path.join(base_dir, 'blender_log.txt')
progress_path = os.path.join(base_dir, 'blender_progress.json')

_exported_paths: set = set()
_failed_paths: set = set()


def _mesh_data_saved(model_dict: dict) -> bool:
    mesh_data = model_dict.get('mesh_data')
    return isinstance(mesh_data, list) and len(mesh_data) > 0


def _should_skip_exported(model_dict: dict, label: str) -> bool:
    vmdl_path = model_dict.get('vmdl_c_path')
    if vmdl_path not in _exported_paths:
        return False

    if _mesh_data_saved(model_dict):
        logger.warning(f'{label} "{vmdl_path}" already exported, skipping')
        return True

    logger.warning(
        f'{label} "{vmdl_path}" was marked exported but models JSON has no '
        f'mesh_data; reprocessing to rebuild scene/material metadata'
    )
    _exported_paths.discard(vmdl_path)
    _write_progress()
    return False


def _persist_models_file(models_files: dict) -> None:
    tmp_path = models_filepath + '.tmp'
    try:
        with open(tmp_path, 'w', encoding='utf-8') as props_outmodel:
            json.dump(models_files, props_outmodel, indent=4)
        _replace_file(tmp_path, models_filepath)
    except Exception as e:
        logger.error(f'Failed to persist models JSON: {e}')


def _replace_file(tmp_path: str, final_path: str) -> None:
    for attempt in range(5):
        try:
            os.replace(tmp_path, final_path)
            return
        except PermissionError:
            if attempt == 4:
                raise
            sleep(0.2 * (attempt + 1))


def _write_progress(currently_processing: str = None) -> None:
    _tmp = progress_path + '.tmp'
    try:
        data = {'done': list(_exported_paths), 'failed': list(_failed_paths)}
        if currently_processing is not None:
            data['currently_processing'] = currently_processing
        with open(_tmp, 'w', encoding='utf-8') as _f:
            json.dump(data, _f)
        _replace_file(_tmp, progress_path)
    except Exception as e:
        logger.error(f'Failed to save progress: {e}')


def _load_progress() -> None:
    global _exported_paths, _failed_paths
    if not os.path.exists(progress_path):
        logger.info('No progress file found, starting fresh')
        return
    try:
        with open(progress_path, encoding='utf-8') as _f:
            data = json.load(_f)
        if isinstance(data, list):
            _exported_paths = set(data)
            logger.info(f'Progress loaded (legacy format): {len(_exported_paths)} done')
        else:
            _exported_paths = set(data.get('done', []))
            _failed_paths = set(data.get('failed', []))
            currently = data.get('currently_processing')
            if currently:
                logger.warning(f'Previous run crashed on: {currently} — will retry')
            logger.info(f'Progress loaded: {len(_exported_paths)} done, {len(_failed_paths)} failed')
    except Exception as e:
        logger.error(f'Failed to load progress file: {e}')


def _mark_processing(vmdl_path: str) -> None:
    _write_progress(currently_processing=vmdl_path)


def _save_progress(vmdl_path: str) -> None:
    _exported_paths.add(vmdl_path)
    _write_progress()


for path in (txt_path, log_path):
    try:
        if os.path.isfile(path):
            os.remove(path)
    except OSError as e:
        logger.error(f'Cannot remove {path}: {e}')

file_handler = None
try:
    file_handler = logging.FileHandler(log_path, mode='w', encoding='utf-8')
    file_handler.setLevel(logging.DEBUG)
    logger.addHandler(file_handler)
except OSError as e:
    logger.warning(f'Could not create log file {log_path}: {e}')


def clean_scene():
    for data_objects in list(bpy.data.objects):
        bpy.data.objects.remove(data_objects)
    for data_actions in list(bpy.data.actions):
        bpy.data.actions.remove(data_actions)
    for data_armatures in list(bpy.data.armatures):
        bpy.data.armatures.remove(data_armatures)
    for data_meshes in list(bpy.data.meshes):
        bpy.data.meshes.remove(data_meshes)
    for data_materials in list(bpy.data.materials):
        bpy.data.materials.remove(data_materials)
    for data_collections in list(bpy.data.collections):
        bpy.data.collections.remove(data_collections)


def generate_new_name(vmdl_name, random_hex):
    main_regex = re.compile(r'^.*lr\d*_(.+)')
    agg_regex = re.compile(r'agg\d*_\d*')
    c_regex = re.compile(r'^[a-z]*\d*[a-z]*_')

    main_match = main_regex.search(vmdl_name)
    if main_match:
        rough_name = main_match.group(1)

        # Check for 'agg' or 'c' matches
        agg_match = agg_regex.search(rough_name)
        c_match = c_regex.search(rough_name)

        if agg_match:
            start_name = agg_match.group(0)
        elif c_match:
            start_name = c_match.group(0)
        else:
            start_name = vmdl_name

        lp_match = re.search(r'_lp\d*', vmdl_name)
        overlay_match = re.search(r'_overlay\d*', vmdl_name)
        if lp_match:
            final_name = start_name + lp_match.group(0)
        elif overlay_match:
            final_name = start_name + overlay_match.group(0)
        else:
            final_name = start_name

        for f in ['_nz', '_nz_nsh', '_nsh']:
            if vmdl_name.endswith(f):
                final_name = f'{final_name}{f}'
                break

        final_name = f'{final_name}_{random_hex}'
        final_name = re.sub(r'_+', '_', final_name)
        return final_name

    else:
        final_name = f'{vmdl_name}_{random_hex}'
        return final_name


def get_materials(objcts, material_list):
    if objcts.type != 'MESH':
        return []

    materials = objcts.data.materials

    mesh_material_list = [material.name for material in materials if material is not None]
    found_materials = [
        next((material for material in material_list if mesh == posixpath.basename(material)), None)
        for mesh in mesh_material_list
    ]
    if all(material is None for material in found_materials):
        found_materials = [
            next((material for material in material_list if posixpath.basename(material).startswith(mesh)), None)
            for mesh in mesh_material_list
        ]
    if all(material is None for material in found_materials):
        found_materials = []

    return found_materials


_BAKE_DUMMY_UV = 'S2_LIGHTMAP_DUMMY'
_UV_PRIORITY = ('TEXCOORD', _BAKE_DUMMY_UV, 'TEXCOORD_6', 'TEXCOORD_7', 'TEXCOORD_1')


def _reorder_uv_layers(ob: bpy.types.Object) -> None:
    """Put Unity UV1 aside for generated lightmap UVs, then keep Source data channels stable."""
    mesh = ob.data
    uv_layers = mesh.uv_layers
    if not uv_layers:
        return

    n = len(mesh.loops)
    snapshot = {}
    for uv in uv_layers:
        flat = [0.0] * (n * 2)
        uv.data.foreach_get('uv', flat)
        snapshot[uv.name] = flat

    original_order = list(snapshot.keys())
    priority = [name for name in _UV_PRIORITY if name in snapshot]
    rest = [name for name in original_order if name not in _UV_PRIORITY]
    final_order = priority + rest

    for name in original_order:
        uv = uv_layers.get(name)
        if uv:
            uv_layers.remove(uv)

    for name in final_order:
        uv = uv_layers.new(name=name)
        uv.data.foreach_set('uv', snapshot[name])


def convert_vertex():
    logger.info('Converting UVs and vertex colors to combined vertex colors')
    for ob in bpy.data.objects:
        if ob.type != 'MESH' or not ob.data:
            continue

        if not ob.data or not hasattr(ob.data, 'uv_layers'):
            continue

        TEXCOORD_4_uv_values = []
        TEXCOORD_4_2_uv_values = []

        for uv in ob.data.uv_layers:
            if uv.name == 'TEXCOORD_4':
                TEXCOORD_4_uv_values = list(uv.uv)
            elif uv.name == 'TEXCOORD_4_2':
                TEXCOORD_4_2_uv_values = list(uv.uv)

        color_attr_values = []

        for ca in ob.data.color_attributes:
            if ca.name == 'COLOR':
                color_attr_values = [list(d.color) for d in ca.data]

        if not ob.data.uv_layers.get('TEXCOORD_1'):
            ob.data.uv_layers.new(name='TEXCOORD_1')
        if not ob.data.uv_layers.get(_BAKE_DUMMY_UV):
            dummy = ob.data.uv_layers.new(name=_BAKE_DUMMY_UV)
            base = ob.data.uv_layers.get('TEXCOORD')
            n = len(ob.data.loops)
            if base:
                flat = [0.0] * (n * 2)
                base.data.foreach_get('uv', flat)
                dummy.data.foreach_set('uv', flat)

        # add COLOR as UV (vertattr0 = r,g; vertattr1 = b,a)
        uv_vertattr0 = ob.data.uv_layers.new(name='TEXCOORD_6')
        uv_vertattr1 = ob.data.uv_layers.new(name='TEXCOORD_7')
        n = len(ob.data.loops)
        if color_attr_values:
            uv0_flat = [0.0] * (n * 2)
            uv1_flat = [0.0] * (n * 2)
            for i in range(min(n, len(color_attr_values))):
                r, g, b, a = color_attr_values[i]
                uv0_flat[i * 2] = r
                uv0_flat[i * 2 + 1] = 1 - g
                uv1_flat[i * 2] = b
                uv1_flat[i * 2 + 1] = a
        else:
            # white (1,1,1,1): R=1,G=1 → (1.0, 0.0); B=1,A=1 → (1.0, 1.0)
            uv0_flat = [1.0, 0.0] * n
            uv1_flat = [1.0, 1.0] * n
        uv_vertattr0.data.foreach_set('uv', uv0_flat)
        uv_vertattr1.data.foreach_set('uv', uv1_flat)

        if not TEXCOORD_4_uv_values or not TEXCOORD_4_2_uv_values:
            for name in ('COLOR', 'TINT', 'VERTEXPAINT'):
                attr = ob.data.color_attributes.get(name)
                if attr:
                    ob.data.color_attributes.remove(attr)
            colattr = ob.data.color_attributes.new(
                name='COLOR',
                type='BYTE_COLOR',
                domain='CORNER',
            )
            flat_colors = [0.0, 0.0, 0.0, 1.0] * n
            colattr.data.foreach_set('color', flat_colors)
            _reorder_uv_layers(ob)
            continue

        color_values = []
        for indx in range(len(TEXCOORD_4_uv_values)):
            vec_4 = TEXCOORD_4_uv_values[indx].vector
            vec_4_2 = TEXCOORD_4_2_uv_values[indx].vector
            r = vec_4[0]
            g = 1 - vec_4[1]
            b = 1 - vec_4_2[1]
            a = vec_4_2[0]
            color_values.append((r, g, b, a))

        # Unity's FBX importer reliably maps the attribute named COLOR to
        # mesh.colors/input.color. The original Source COLOR was already
        # packed into TEXCOORD_6/7 above for tint, so COLOR can now carry
        # the decoded TEXCOORD_4 blend paint.
        for name in ('COLOR', 'TINT', 'VERTEXPAINT'):
            attr = ob.data.color_attributes.get(name)
            if attr:
                ob.data.color_attributes.remove(attr)

        colattr = ob.data.color_attributes.new(
            name='COLOR',
            type='BYTE_COLOR',
            domain='CORNER',
        )

        flat_colors = [c for rgba in color_values for c in rgba]
        colattr.data.foreach_set('color', flat_colors)

        for name in ('TEXCOORD_4', 'TEXCOORD_4_2'):
            uv = ob.data.uv_layers.get(name)
            if uv:
                ob.data.uv_layers.remove(uv)

        for name in ('TINT', 'VERTEXPAINT'):
            attr = ob.data.color_attributes.get(name)
            if attr:
                ob.data.color_attributes.remove(attr)
        _reorder_uv_layers(ob)


def export_fbx(filepath, use_selection=False):
    bpy.ops.export_scene.fbx(
        filepath=filepath,
        use_selection=use_selection,
        bake_anim=False,
        mesh_smooth_type='FACE',
        bake_space_transform=True,
        add_leaf_bones=False,
        global_scale=scale / 100)


def export_fbx_animation(filepath):
    bpy.ops.export_scene.fbx(
        filepath=filepath,
        use_selection=True,
        bake_anim_use_nla_strips=False,
        bake_anim_use_all_actions=False,
        bake_space_transform=True,
        bake_anim_simplify_factor=0,
        object_types={'ARMATURE'},
        add_leaf_bones=False,
        global_scale=scale / 100)


def fix_bones_length(armature):
    if armature and armature.type == 'ARMATURE':
        bpy.context.view_layer.objects.active = armature
        bpy.ops.object.mode_set(mode='EDIT')
        for bone in armature.data.edit_bones:
            current_length = bone.length
            new_length = current_length / 50
            bone.length = new_length
            logger.info(f"Bone: {bone.name}, Old Length: {current_length}, New Length: {new_length}")
        bpy.ops.object.mode_set(mode='OBJECT')


def natural_sort_key(s):
    return [int(text) if text.isdigit() else text for text in re.split('([0-9]+)', s)]


def join_objects(object_list):
    valid_meshes = [obj for obj in object_list if obj is not None and obj.name in bpy.data.objects]
    valid_meshes.sort(key=lambda obj: natural_sort_key(obj.name))
    if valid_meshes:
        bpy.context.view_layer.objects.active = valid_meshes[0]
        for obj in valid_meshes:
            obj.select_set(True)
        bpy.ops.object.join()
        return valid_meshes[0]
    return None


def create_mesh_dict(drawcall_index: int, name: str, entity_tint_color: list, vwnod_tint_color: list, mesh_dictionary: dict, obj: bpy.types.Object):
    def add_data(key):
        data = mesh_dictionary['parsed_data'][drawcall_index].get(key, None)
        if data:
            mesh_data[key] = data

    mesh_data = {
        'drawcall_index': drawcall_index, 'name': name,
        'material': get_materials(obj, mesh_dictionary.get('model_materials', []))
    }

    if entity_tint_color:
        mesh_data['entity_tint_color'] = entity_tint_color
    if vwnod_tint_color:
        mesh_data['vwnod_tint_color'] = vwnod_tint_color

    if drawcall_index >= len(mesh_dictionary['parsed_data']):
        return mesh_data

    add_data('vwnod_transform')
    add_data('entity_transform')
    add_data('entity_data')
    add_data('vwnod_skin')
    add_data('entity_skin')
    add_data('object_type_flags')
    add_data('overlay_render_order')
    add_data('layer_name')

    return mesh_data


def _to_hashable(val):
    """Рекурсивно конвертирует list -> tuple для использования в set/dict."""
    if isinstance(val, list):
        return tuple(_to_hashable(v) for v in val)
    return val


def process_meshes(mesh_dictionary: dict, object_list: list, object_name: str, instanced: bool = False, prop: bool = False, vmesh: bool = False):
    mesh_dictionary['mesh_data'] = []

    if not prop:
        object_list.sort(key=lambda ob: natural_sort_key(ob.name))

    if instanced:
        for n, obj in enumerate(object_list):
            drawcall_index = str(n) if prop else str(obj.name)
            if '.' in drawcall_index:
                drawcall_index = drawcall_index.split('.')[0]
            logger.info(f'Current drawcall: {drawcall_index}')
            new_name = f'{object_name}_{drawcall_index}'
            obj.name = new_name
            obj.data.name = new_name

            try:
                dc_idx = int(drawcall_index)
            except ValueError:  # FIX: ловим невалидный drawcall_index
                logger.warning(f'Non-numeric drawcall_index "{drawcall_index}", skipping')
                continue

            try:
                mesh_dictionary['parsed_data'][dc_idx]
            except IndexError:
                if vmesh:
                    mesh_dictionary['mesh_data'].append(create_mesh_dict(dc_idx, new_name,
                                                                         [], [[1.0, 1.0, 1.0, 1.0]],
                                                                         mesh_dictionary, obj))
                else:
                    return None
            else:
                mesh_dictionary['mesh_data'].append(create_mesh_dict(dc_idx, new_name,
                                                                     mesh_dictionary['parsed_data'][dc_idx].get('entity_tint_color', []),
                                                                     mesh_dictionary['parsed_data'][dc_idx].get('vwnod_tint_color', []),
                                                                     mesh_dictionary, obj))

    else:
        # join all meshes with the same tint color
        existing_drawcalls = {obj.name for obj in object_list}  # FIX: O(1) lookup

        color_list = []
        for mesh in mesh_dictionary['parsed_data']:
            if str(mesh.get('drawcall_index', 0)) in existing_drawcalls:
                color_list.append(mesh.get("vwnod_tint_color", [1.0, 1.0, 1.0, 1.0]))

        if not color_list:
            logger.warning(f'No matching drawcalls found for {object_name}, skipping tint join')
            return

        all_colors_are_the_same = all(c == color_list[0] for c in color_list)

        logger.info(f'Colors are the same: {all_colors_are_the_same}')

        if all_colors_are_the_same:
            bpy.ops.object.select_all(action='DESELECT')

            if len(object_list) > 1:
                logger.info(f'Joined {len(object_list)} meshes')
                object_list = join_objects(object_list)
            else:
                object_list = object_list[0]

            if object_list is None:  # FIX: проверка после join_objects
                logger.warning(f'join_objects returned None for {object_name}, skipping')
                return

            drawcall_index = str(object_list.name)
            new_name = f'{object_name}_{drawcall_index}'
            object_list.name = new_name
            object_list.data.name = new_name

            mesh_dictionary['mesh_data'].append(create_mesh_dict(int(drawcall_index), new_name,
                                                                 [], color_list[0],
                                                                 mesh_dictionary, object_list))

        else:
            seen = set()
            used_colors = []
            for c in color_list:
                key = _to_hashable(c)
                if key not in seen:
                    seen.add(key)
                    used_colors.append(c)
            logger.info(f'Using {len(used_colors)} colors')

            for n, color in enumerate(used_colors):
                bpy.ops.object.select_all(action='DESELECT')
                logger.info(f'Current color: {color}')
                same_tinted_meshes = [object_list[i] for i, c in enumerate(color_list) if c == color]
                logger.info(f'Drawcalls indexes for same tinted meshes: {[f.name for f in same_tinted_meshes]}')

                if len(same_tinted_meshes) > 1:
                    logger.warning(f'Joined {len(same_tinted_meshes)} meshes')
                    same_tinted_meshes = join_objects(same_tinted_meshes)
                else:
                    same_tinted_meshes = same_tinted_meshes[0]

                if same_tinted_meshes is None:  # FIX: проверка после join_objects
                    logger.warning(f'join_objects returned None for color {color}, skipping')
                    continue

                new_name = f'{object_name}_{n}'
                same_tinted_meshes.name = new_name
                same_tinted_meshes.data.name = new_name

                mesh_dictionary['mesh_data'].append(create_mesh_dict(n, new_name,
                                                                     [], color, mesh_dictionary,
                                                                     same_tinted_meshes))


def remove_LODs(mesh_dictionary: dict, object_list: list):
    grouped_meshes = {}
    drawcall_indexes_to_remove = []

    for aggregate_mesh in mesh_dictionary.get('parsed_data', []):
        lod_setup_index = aggregate_mesh.get("lod_setup_index", -1)
        if lod_setup_index == -1:
            continue
        if lod_setup_index not in grouped_meshes:
            grouped_meshes[lod_setup_index] = []
        grouped_meshes[lod_setup_index].append(aggregate_mesh)

    drawcall_indexes_to_keep = []

    for lod_setup_index, meshes in grouped_meshes.items():
        min_mesh = min(meshes, key=lambda mesh: mesh.get("lod_group_mask", 0))
        drawcall_indexes_to_keep.append(min_mesh.get("drawcall_index"))

        drawcall_indexes_to_remove.extend(
            mesh["drawcall_index"] for mesh in meshes if mesh.get("drawcall_index") != min_mesh.get("drawcall_index")
        )

    objects_to_remove = [obj for dc in drawcall_indexes_to_remove for obj in object_list if obj.name == str(dc)]
    meshes_to_remove = [obj.data for obj in objects_to_remove]

    logger.info(f'Found {len(objects_to_remove)} LODs to remove\n')

    for i, obj in enumerate(objects_to_remove):
        logger.warning(f'[{i + 1}/{len(objects_to_remove)}] Removing LOD for drawcall index "{obj.name}"')
        bpy.data.objects.remove(obj, do_unlink=True)

    for mesh in meshes_to_remove:
        if mesh and mesh.users == 0:
            bpy.data.meshes.remove(mesh)

    print('')
    return list(bpy.data.objects)


def remove_LODs_for_props(objcts):
    lod_exists = any('_LOD0' in o.name for o in objcts)
    if lod_exists:
        objects_to_remove = [o for o in objcts if '_LOD0' not in o.name]

        for o in objects_to_remove:
            logger.warning(f'Removing LOD mesh {o.name}')
            ob_data = o.data
            bpy.data.objects.remove(o, do_unlink=True)
            if ob_data and ob_data.users == 0:
                bpy.data.meshes.remove(ob_data)

        return list(bpy.data.objects)
    else:
        return objcts


def import_export_world_models(error_meshes_to_skip, dictionary, part_name, models_files, sky=False):
    clean_scene()
    total = len(dictionary)
    for i, model_dict in enumerate(dictionary):
        print('\n')
        vmdl_c_path = model_dict.get('vmdl_c_path')
        if vmdl_c_path is None:
            continue

        if _should_skip_exported(model_dict, 'Model'):
            continue

        if vmdl_c_path in _failed_paths:
            logger.warning(f'Model "{vmdl_c_path}" previously crashed, skipping')
            continue

        print(f'BLENDER_PROGRESS:{os.path.basename(vmdl_c_path)}', flush=True)

        model_material_list = model_dict.get('model_materials')
        if model_material_list is None:
            logger.warning(f'Cant find material for model "{vmdl_c_path}", skipping')
            continue

        _mark_processing(model_dict.get('vmdl_c_path'))
        vmdl_c_path = os.path.normpath(os.path.join(game_decompiled_folder, vmdl_c_path))

        logger.info(f'\n{"-" * 50}\nWorking with model "{vmdl_c_path}" ({i + 1}/{total})')
        folder_path = os.path.dirname(vmdl_c_path)

        is_vmesh = 'is_vmesh' in model_dict

        try:
            bpy.ops.sourceio.vmdl(discover_resources=False, scale=1, files=[{'name': vmdl_c_path}], custom_directory=folder_path)
        except Exception as e:
            logger.error(f'Import failed for "{vmdl_c_path}": {type(e).__name__}: {e}')
            error_meshes_to_skip.append((part_name, i))
            clean_scene()
            continue

        # Remove existing armatures
        for data_armatures in list(bpy.data.armatures):
            bpy.data.armatures.remove(data_armatures)

        new_imported_objects = list(bpy.data.objects)
        logger.info(f'Number of imported objects: {len(new_imported_objects)}')

        if not new_imported_objects:
            clean_scene()
            continue

        if is_vmesh:
            new_imported_objects = remove_LODs_for_props(new_imported_objects)
            new_imported_objects.sort(key=lambda ob: natural_sort_key(ob.name))
            for s in range(len(new_imported_objects)):
                new_imported_objects[s].name = str(s)
            new_imported_objects = list(bpy.data.objects)

        else:
            lod_pattern = re.compile(r'(_LOD\d+)$')
            for obj in bpy.data.objects:
                if obj.type != 'MESH':
                    continue
                new_name = lod_pattern.sub('', obj.name)
                if new_name != obj.name:
                    obj.name = new_name
                if obj.data:
                    new_data_name = lod_pattern.sub('', obj.data.name)
                    if new_data_name != obj.data.name:
                        obj.data.name = new_data_name

        mesh_name = os.path.basename(vmdl_c_path).replace('.vmdl_c', '')
        mesh_name = generate_new_name(mesh_name, model_dict.get('hex'))
        mesh_name = f'sky__{mesh_name}' if sky is True else mesh_name

        logger.info(f'Mesh name: {mesh_name}')

        aggregate_object = model_dict.get('num_aggregate_meshes') is not None

        if is_vmesh:
            process_meshes(model_dict, new_imported_objects, mesh_name, instanced=True, vmesh=True)

        else:
            if aggregate_object:
                have_lods = model_dict.get('num_lods', 0) > 0
                logger.info(f'Have LODs: {have_lods}')

                if have_lods:
                    new_imported_objects = remove_LODs(model_dict, new_imported_objects)

                instanced_mesh = model_dict.get('entity_instances', 0) > 0 or model_dict.get('vwnod_instances', 0) > 0
                if instanced_mesh:
                    process_meshes(model_dict, new_imported_objects, mesh_name, instanced=True)

                else:
                    process_meshes(model_dict, new_imported_objects, mesh_name, instanced=False)

            else:
                process_meshes(model_dict, new_imported_objects, mesh_name, instanced=False)

        convert_vertex()

        # export
        for ob in bpy.data.objects:
            bpy.ops.object.select_all(action='DESELECT')
            bpy.context.view_layer.objects.active = ob
            ob.select_set(True)
            fbx_name = ob.name
            logger.info(f'Exporting FBX: {fbx_name}')

            fbx_out = f'{os.path.join(map_dirpath, fbx_name)}.fbx'
            os.makedirs(os.path.dirname(fbx_out), exist_ok=True)
            try:
                export_fbx(fbx_out, use_selection=True)
            except Exception as e:
                logger.error(f'FBX export failed for "{fbx_out}": {type(e).__name__}: {e}')

        _save_progress(model_dict.get('vmdl_c_path'))
        _persist_models_file(models_files)

        clean_scene()


def import_export_props(dictionary, models_files):
    clean_scene()
    total = len(dictionary)
    for i, prop_model_dict in enumerate(dictionary):
        print('\n')
        m_name = prop_model_dict.get("vmdl_c_path")
        if m_name is None:
            logger.warning(f'Skipping prop with missing vmdl_c_path (hex: {prop_model_dict.get("hex", "?")})')
            continue
        if _should_skip_exported(prop_model_dict, 'Prop'):
            continue
        if m_name in _failed_paths:
            logger.warning(f'Prop "{m_name}" previously crashed, skipping')
            continue
        print(f'BLENDER_PROGRESS:{os.path.basename(m_name)}', flush=True)
        _mark_processing(prop_model_dict.get('vmdl_c_path'))
        m_name = os.path.normpath(os.path.join(game_decompiled_folder, m_name))

        prop_name = os.path.basename(m_name.replace('.vmdl_c', ''))
        prop_path = m_name.replace('.vmdl_c', '.fbx')
        folder_path = os.path.dirname(prop_path)
        os.makedirs(folder_path, exist_ok=True)

        if 'mesh_data' not in prop_model_dict:
            prop_model_dict['mesh_data'] = []

        if 'parsed_data' not in prop_model_dict:
            continue
        logger.info(f'\n{"-" * 50}\nWorking with prop "{prop_path}" ({i + 1}/{total})')
        logger.info(f'Current hex: {prop_model_dict.get("hex")}')

        gltf_path = prop_model_dict.get('gltf_path')
        is_gltf = gltf_path is not None and os.path.exists(gltf_path)

        if is_gltf:
            bpy.ops.import_scene.gltf(filepath=gltf_path, import_shading='SMOOTH')

            icosphere_object = next((o for o in bpy.data.objects if 'Icosphere' in o.name), None)
            if icosphere_object is not None:
                meshes_to_remove = icosphere_object.data
                bpy.data.objects.remove(icosphere_object, do_unlink=True)
                if meshes_to_remove and meshes_to_remove.users == 0:
                    bpy.data.meshes.remove(meshes_to_remove)
            for obj in bpy.data.objects:
                fix_bones_length(obj)

        else:
            try:
                bpy.ops.sourceio.vmdl(discover_resources=False, scale=1, files=[{'name': m_name}], custom_directory=folder_path)
            except Exception as e:
                logger.error(f'Import failed for prop "{m_name}": {type(e).__name__}: {e}')
                clean_scene()
                continue
            for data_armatures in list(bpy.data.armatures):
                bpy.data.armatures.remove(data_armatures)

        new_imported_objects = remove_LODs_for_props(list(bpy.data.objects))
        prop_objects = [o for o in new_imported_objects if o.type == 'MESH']

        if len(prop_objects) > 1:
            vertex_groups_meshes = [o for o in prop_objects if o.vertex_groups]
            non_vertex_groups_meshes = [o for o in prop_objects if not o.vertex_groups]

            if vertex_groups_meshes and non_vertex_groups_meshes:
                for obj in non_vertex_groups_meshes:
                    logger.info(f'Removing not linked to an armature mesh {obj.name}')
                    bpy.data.objects.remove(obj, do_unlink=True)

                new_imported_objects = list(bpy.data.objects)

            if vertex_groups_meshes:
                joined = join_objects(vertex_groups_meshes)
                if joined is not None:
                    joined.name = prop_name
                    joined.data.name = prop_name
                    new_imported_objects = [joined]
                else:
                    new_imported_objects = list(bpy.data.objects)

        convert_vertex()

        if is_gltf:
            armature = None
            anim_fbx_folder = os.path.join(folder_path, f'{prop_name}_animations')
            os.makedirs(anim_fbx_folder, exist_ok=True)

            parsed_data = prop_model_dict.get('parsed_data', [])
            entity_data = parsed_data[0].get('entity_data', []) if parsed_data else []
            anims = [p.get('animname') for p in entity_data if p.get('animname')]

            logger.info('Exporting animations')
            for obj in bpy.context.scene.objects:
                if 'Icosphere' in obj.name:
                    continue

                if obj.type == 'ARMATURE':
                    armature = obj
                    obj.name = 'root'
                    obj.scale = (1.0, 1.0, 1.0)
                    obj.rotation_mode = 'QUATERNION'
                    obj.rotation_quaternion = (0.5, -0.5, 0.0, 0.0)

                    if obj.animation_data and obj.animation_data.nla_tracks:
                        bpy.ops.object.select_all(action='DESELECT')
                        obj.select_set(True)
                        bpy.context.view_layer.objects.active = obj

                        for track in obj.animation_data.nla_tracks:
                            if track.name not in anims:
                                continue
                            print(f"Track Name: {track.name}")

                            if not track.strips:
                                logger.warning(f'Track "{track.name}" has no strips, skipping')
                                continue

                            action = bpy.data.actions.new(name=track.name)
                            bpy.context.scene.frame_start = int(track.strips[0].frame_start)
                            frame_end = 5 if int(track.strips[0].frame_end) <= 2 else int(track.strips[0].frame_end)
                            bpy.context.scene.frame_end = frame_end

                            for strip in track.strips:
                                print(f"  Strip Name: {strip.name}, Start: {strip.frame_start}, End: {strip.frame_end}")

                                if strip.action:
                                    print(f"    Found action: {strip.action.name}")

                                    for fcurve in strip.action.fcurves:
                                        new_fcurve = action.fcurves.new(data_path=fcurve.data_path, index=fcurve.array_index)

                                        for point in fcurve.keyframe_points:
                                            new_keyframe = new_fcurve.keyframe_points.insert(frame=point.co[0], value=point.co[1])
                                            new_keyframe.interpolation = point.interpolation
                                            new_keyframe.handle_left_type = point.handle_left_type
                                            new_keyframe.handle_right_type = point.handle_right_type

                            obj.animation_data.action = action

                            print(f'Exporting {track.name}.fbx')

                            if len(action.name.split('\\')) > 1:
                                anim_name = f'{prop_name}_' + track.name.split('\\')[0]
                            else:
                                anim_name = track.name

                            anim_path = os.path.join(anim_fbx_folder, f'{anim_name}.fbx')

                            if 'fbx_anim_list' not in prop_model_dict:
                                prop_model_dict['fbx_anim_list'] = []

                            if anim_path not in prop_model_dict['fbx_anim_list']:
                                prop_model_dict['fbx_anim_list'].append(anim_path)

                            export_fbx_animation(anim_path)
                            bpy.data.actions.remove(action)

            if armature is not None:
                for obj in bpy.context.scene.objects:
                    if 'Icosphere' in obj.name:
                        continue

                    if obj.type == 'MESH':
                        bpy.ops.object.select_all(action='DESELECT')
                        armature.select_set(True)
                        obj.select_set(True)
                        logger.info(f'Exporting FBX: {prop_path}')
                        try:
                            export_fbx(prop_path)
                        except Exception as e:
                            logger.error(f'FBX export (gltf mesh) failed for "{prop_path}": {type(e).__name__}: {e}')

        else:
            for ob in bpy.data.objects:
                bpy.ops.object.select_all(action='DESELECT')
                bpy.context.view_layer.objects.active = ob
                ob.select_set(True)
                try:
                    export_fbx(prop_path, use_selection=False)
                except Exception as e:
                    logger.error(f'FBX export failed for "{prop_path}": {type(e).__name__}: {e}')

        if len(new_imported_objects) > 1 and not is_gltf:
            joined = join_objects(new_imported_objects)
            if joined is not None:
                joined.name = prop_name
                joined.data.name = prop_name
                new_imported_objects = [joined]
            else:
                new_imported_objects = list(bpy.data.objects)

        prop_objects = [o for o in new_imported_objects if o.type == 'MESH']
        process_meshes(prop_model_dict, prop_objects, prop_name, instanced=True, prop=True)
        prop_model_dict['fbx_path'] = prop_path
        _save_progress(prop_model_dict.get('vmdl_c_path'))
        _persist_models_file(models_files)
        clean_scene()


def run():
    _load_progress()
    if _exported_paths or _failed_paths:
        logger.info(f'Resuming: {len(_exported_paths)} done, {len(_failed_paths)} failed (will skip)')

    with open(models_filepath, encoding='utf-8') as json_file:
        models_files = json.load(json_file)

    total = len((models_files.get('map_models', []) + models_files.get('skybox_models', [])
                 + models_files.get('map_props_models', []) + models_files.get('skybox_props_models', [])))
    logger.info(f'Total VMDL files: {total}')
    sleep(2)

    clean_scene()

    error_meshes_to_skip = []

    start_time = time()

    logger.info(f'\n\n{"=" * 30} WORLD MODELS {"=" * 30}')
    import_export_world_models(error_meshes_to_skip, models_files.get('map_models', []), 'map_models', models_files)
    logger.info(f'\n\n{"=" * 30} SKYBOX MODELS {"=" * 30}')
    import_export_world_models(error_meshes_to_skip, models_files.get('skybox_models', []), 'skybox_models', models_files, sky=True)
    logger.info(f'\n\n{"=" * 30} PROPS {"=" * 30}')
    import_export_props(models_files.get('map_props_models', []) + models_files.get('skybox_props_models', []), models_files)

    error_meshes_to_skip.sort(key=lambda x: x[1], reverse=True)
    for part_name, dict_indx in error_meshes_to_skip:
        if part_name in models_files:
            if 0 <= dict_indx < len(models_files[part_name]):
                models_files[part_name].pop(dict_indx)

    _persist_models_file(models_files)

    with contextlib.suppress(OSError):
        os.remove(progress_path)

    end_time = strftime("%Hh %Mm %Ss", gmtime(time() - start_time))
    logger.info(f'\nMap total time: {end_time}')
    logger.info(f'\nF I N I S H E D')
    print('\nF I N I S H E D')

    with open(txt_path, 'w', encoding='utf-8') as f:
        f.write(end_time)

    sleep(2)
    print('\n')


try:
    run()
except Exception as err:
    tb = traceback.extract_tb(err.__traceback__)
    last = tb[-1] if tb else None

    if last:
        logger.error(f"Unhandled error at {last.lineno} → {last.line} | {err}")
    else:
        logger.error(f"Unhandled error: {err}")

finally:
    if file_handler is not None:
        file_handler.close()
        logger.removeHandler(file_handler)
    logging.root.handlers.clear()
    logging._handlerList.clear()
